using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Forms = System.Windows.Forms.Application;

namespace FlowLedger.Web;

internal static class DashboardWindow
{
    public static void Run(Uri dashboardUri, WaitHandle activate, bool showOnStart, CancellationToken shutdownToken)
    {
        if (shutdownToken.IsCancellationRequested) { return; }

        Forms.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Forms.EnableVisualStyles();
        Forms.SetCompatibleTextRenderingDefault(false);

        using var context = new ApplicationContext();
        using var window = new DashboardForm(dashboardUri);
        using var menu = new ContextMenuStrip();
        using var tray = new NotifyIcon
        {
            Icon = window.Icon,
            Text = "流量簿 · NetScope",
            ContextMenuStrip = menu,
            Visible = true,
        };

        var exiting = false;
        void Exit()
        {
            if (exiting) { return; }
            exiting = true;
            tray.Visible = false;
            window.Close();
            context.ExitThread();
        }

        window.FormClosing += (_, e) =>
        {
            if (!exiting && e.CloseReason is not (CloseReason.WindowsShutDown or CloseReason.ApplicationExitCall))
            {
                e.Cancel = true;
                window.Hide();
            }
        };
        window.FormClosed += (_, _) => context.ExitThread();

        menu.Items.Add("打开流量簿", null, (_, _) => window.ShowDashboard());
        menu.Items.Add("在浏览器中打开", null, (_, _) => window.OpenInBrowser(dashboardUri));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出流量簿", null, (_, _) => Exit());
        tray.DoubleClick += (_, _) => window.ShowDashboard();

        // The message-loop timer stays active when the dashboard window is hidden.
        using var signalTimer = new System.Windows.Forms.Timer { Interval = 200 };
        signalTimer.Tick += (_, _) =>
        {
            if (shutdownToken.IsCancellationRequested) { Exit(); }
            else if (activate.WaitOne(0)) { window.ShowDashboard(); }
        };
        signalTimer.Start();
        try
        {
            if (showOnStart && !shutdownToken.IsCancellationRequested) { window.ShowDashboard(); }
            Forms.Run(context);
        }
        finally
        {
            tray.Visible = false;
            signalTimer.Stop();
        }
    }

    private static void Post(Form window, Action action)
    {
        try { window.BeginInvoke(action); }
        catch (InvalidOperationException) { /* The window is exiting. */ }
    }

    private sealed class DashboardForm : Form
    {
        private static readonly Uri RuntimeDownload = new("https://developer.microsoft.com/microsoft-edge/webview2/#download");
        private static readonly Color Surface = Color.FromArgb(244, 247, 249);

        private readonly Uri dashboardUri;
        private readonly TableLayoutPanel status;
        private readonly Label statusText;
        private readonly Font statusFont;
        private readonly Button retry;
        private readonly Button downloadRuntime;
        private readonly Button browser;
        private WebView2? view;
        private bool initializing;

        public DashboardForm(Uri dashboardUri)
        {
            this.dashboardUri = dashboardUri;
            Text = "流量簿 · NetScope";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Surface;
            var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            MinimumSize = new Size(Math.Min(560, workArea.Width), Math.Min(460, workArea.Height));
            Size = new Size(Math.Min(1300, workArea.Width - 20), Math.Min(900, workArea.Height - 24));

            status = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                BackColor = Surface,
                Padding = new Padding(24),
                RowCount = 2,
                ColumnCount = 1,
            };
            status.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            statusFont = new Font("Segoe UI", 11F);
            statusText = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(26, 49, 66),
                Font = statusFont,
            };

            var actions = new FlowLayoutPanel
            {
                AutoSize = true,
                Anchor = AnchorStyles.None,
                FlowDirection = FlowDirection.LeftToRight,
            };
            retry = CreateButton("重新加载");
            browser = CreateButton("在浏览器中打开");
            downloadRuntime = CreateButton("获取 WebView2 Runtime");
            retry.Click += async (_, _) => await LoadDashboardAsync();
            browser.Click += (_, _) => OpenInBrowser(dashboardUri);
            downloadRuntime.Click += (_, _) => OpenInBrowser(RuntimeDownload);
            actions.Controls.AddRange([retry, browser, downloadRuntime]);
            status.Controls.Add(statusText, 0, 0);
            status.Controls.Add(actions, 0, 1);
            Controls.Add(status);
            SetStatus("正在打开流量簿…");
            Shown += async (_, _) => await LoadDashboardAsync();
        }

        public void ShowDashboard()
        {
            if (IsDisposed || Disposing) { return; }
            if (!Visible) { Show(); }
            if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
            Activate();
        }

        public void OpenInBrowser(Uri uri)
        {
            try { using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show("无法打开系统浏览器。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) { statusFont.Dispose(); }
        }

        private static Button CreateButton(string text) => new()
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(8, 3, 8, 3),
        };

        private async Task LoadDashboardAsync()
        {
            if (initializing || IsDisposed || Disposing) { return; }
            initializing = true;
            SetStatus("正在打开流量簿…");
            try
            {
                if (view is null)
                {
                    var control = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Surface };
                    view = control;
                    Controls.Add(control);
                    status.BringToFront();
                    var profile = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetScope", "DashboardProfile");
                    Directory.CreateDirectory(profile);
                    var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                    if (IsDisposed || Disposing) { return; }
                    await control.EnsureCoreWebView2Async(environment);
                    if (IsDisposed || Disposing) { return; }
                    Configure(control, environment);
                }
                view.CoreWebView2.Navigate(dashboardUri.AbsoluteUri);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                OnInitializationError("这台电脑需要 WebView2 Runtime 才能显示桌面窗口。", showRuntimeLink: true);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or IOException
                or UnauthorizedAccessException or DllNotFoundException or BadImageFormatException)
            {
                Debug.WriteLine($"WebView2 initialization failed: {error.GetType().Name} (0x{error.HResult:X8})");
                OnInitializationError("桌面窗口加载失败。你可以重新加载，或在浏览器中继续查看。");
            }
            finally { initializing = false; }
        }

        private void Configure(WebView2 control, CoreWebView2Environment environment)
        {
            var web = control.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsBuiltInErrorPageEnabled = false;

            web.NavigationStarting += (_, e) => e.Cancel = !IsDashboardOrigin(e.Uri);
            web.FrameNavigationStarting += (_, e) => e.Cancel = !IsDashboardOrigin(e.Uri);
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, e) => e.Cancel = !IsDashboardResource(e.DownloadOperation.Uri);
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (_, e) =>
            {
                if (!IsDashboardResource(e.Request.Uri))
                {
                    e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
                }
            };

            web.NavigationCompleted += (_, e) =>
            {
                if (!ReferenceEquals(view, control) || IsDisposed || Disposing) { return; }
                if (e.IsSuccess) { status.Visible = false; }
                else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    SetStatus("暂时无法连接到本机仪表盘。", showActions: true);
                }
            };
            web.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                {
                    // Dispose the failed control after WebView2 returns from its event handler.
                    Post(this, () =>
                    {
                        if (ReferenceEquals(view, control)) { OnInitializationError("桌面界面已关闭。请重新加载。"); }
                    });
                }
            };
        }

        private bool IsDashboardOrigin(string uri) =>
            Uri.TryCreate(uri, UriKind.Absolute, out var target) &&
            target.Scheme == dashboardUri.Scheme && target.Port == dashboardUri.Port &&
            StringComparer.OrdinalIgnoreCase.Equals(target.IdnHost, dashboardUri.IdnHost) &&
            target.UserInfo.Length == 0;

        private bool IsDashboardResource(string uri) =>
            IsDashboardOrigin(uri) || (uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) && IsDashboardOrigin(uri["blob:".Length..]));

        private void OnInitializationError(string text, bool showRuntimeLink = false)
        {
            if (IsDisposed || Disposing) { return; }
            if (view is { } control)
            {
                view = null;
                Controls.Remove(control);
                control.Dispose();
            }
            SetStatus(text, showActions: true, showRuntimeLink);
        }

        private void SetStatus(string text, bool showActions = false, bool showRuntimeLink = false)
        {
            statusText.Text = text;
            retry.Visible = showActions;
            browser.Visible = showActions;
            downloadRuntime.Visible = showRuntimeLink;
            status.Visible = true;
            status.BringToFront();
        }
    }
}
