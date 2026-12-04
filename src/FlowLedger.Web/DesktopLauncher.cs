using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows.Forms;

namespace FlowLedger.Web;

internal static class DesktopLauncher
{
    public static async Task RunAsync(Uri dashboardUri)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\FlowLedger.Dashboard.{identity.User!.Value}", out var ownsWindow);
        if (!ownsWindow)
        {
            activate.Set();
            return;
        }

        var session = Guid.NewGuid();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, DesktopWorker.ReadyName(session));
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, DesktopWorker.StopName(session));
        try
        {
            using var worker = StartWorker(session);
            var workerExited = worker.WaitForExitAsync();
            try
            {
                if (!await WaitForWorkerAsync(ready, workerExited))
                {
                    ShowError("采集服务启动失败。请检查旧版流量簿是否仍在运行，然后重试。");
                    return;
                }

                using var shutdown = new CancellationTokenSource();
                var dashboard = RunWindowAsync(dashboardUri, activate, shutdown.Token);
                if (await Task.WhenAny(dashboard, workerExited) == workerExited)
                {
                    await shutdown.CancelAsync();
                    await dashboard;
                    ShowError("采集服务已停止，请重新打开流量簿。");
                    return;
                }
                await dashboard;
            }
            finally
            {
                stop.Set();
                try { await workerExited.WaitAsync(TimeSpan.FromSeconds(8)); }
                catch (TimeoutException) { /* The collector also stops when the desktop process exits. */ }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Trace.TraceError("FlowLedger desktop startup failed: {0}", ex);
            ShowError("无法打开流量簿。请确认本机已安装 Microsoft Edge WebView2 Runtime 后重试。");
        }
    }

    private static Process StartWorker(Guid session)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing launch executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        start.ArgumentList.Add("--headless");
        start.ArgumentList.Add("--elevated");
        start.ArgumentList.Add($"--desktop-session={session:N}:{Environment.ProcessId}");
        try { return Process.Start(start) ?? throw new InvalidOperationException("Collector launch failed."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Continue with the existing unelevated capture capabilities if the user declines UAC.
            start.Verb = "open";
            return Process.Start(start) ?? throw new InvalidOperationException("Collector launch failed.");
        }
    }

    private static async Task<bool> WaitForWorkerAsync(WaitHandle ready, Task workerExited)
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(ready, (_, timedOut) => started.TrySetResult(!timedOut),
            null, TimeSpan.FromSeconds(25), executeOnlyOnce: true);
        try
        {
            return await Task.WhenAny(started.Task, workerExited) == started.Task &&
                await started.Task && !workerExited.IsCompleted;
        }
        finally { registration.Unregister(null); }
    }

    private static Task RunWindowAsync(Uri address, WaitHandle activate, CancellationToken stopping)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                DashboardWindow.Run(address, activate, showOnStart: true, stopping);
                closed.TrySetResult();
            }
            catch (Exception ex) { closed.TrySetException(ex); }
        }) { Name = "FlowLedger dashboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return closed.Task;
    }

    private static void ShowError(string message) =>
        MessageBox.Show(message, "流量簿", MessageBoxButtons.OK, MessageBoxIcon.Error);
}

internal sealed class DesktopWorker(Process parent, EventWaitHandle ready, EventWaitHandle stop) : IDisposable
{
    private RegisteredWaitHandle? stopRegistration;

    public static string ReadyName(Guid session) => $@"Local\FlowLedger.Ready.{session:N}";

    public static string StopName(Guid session) => $@"Local\FlowLedger.Stop.{session:N}";

    public static DesktopWorker Connect(string value)
    {
        var identity = value.Split(':', 2);
        if (identity.Length != 2 || !Guid.TryParseExact(identity[0], "N", out var session) ||
            !int.TryParse(identity[1], out var parentId) || parentId <= 0)
        {
            throw new ArgumentException("Invalid desktop session.", nameof(value));
        }

        var parent = Process.GetProcessById(parentId);
        EventWaitHandle? ready = null;
        try
        {
            ready = EventWaitHandle.OpenExisting(ReadyName(session));
            return new DesktopWorker(parent, ready, EventWaitHandle.OpenExisting(StopName(session)));
        }
        catch
        {
            ready?.Dispose();
            parent.Dispose();
            throw;
        }
    }

    public void OnStarted(IHostApplicationLifetime lifetime)
    {
        stopRegistration = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => lifetime.StopApplication(),
            null, Timeout.Infinite, executeOnlyOnce: true);
        _ = WatchParentAsync(lifetime);
        ready.Set();
    }

    private async Task WatchParentAsync(IHostApplicationLifetime lifetime)
    {
        try
        {
            await parent.WaitForExitAsync(lifetime.ApplicationStopping);
            lifetime.StopApplication();
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        stopRegistration?.Unregister(null);
        ready.Dispose();
        stop.Dispose();
        parent.Dispose();
    }
}
