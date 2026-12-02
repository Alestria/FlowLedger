const $ = (id) => document.getElementById(id);

function fmtBytes(n) {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let v = Number(n), i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  const text = i === 0 ? Math.round(v).toString() : v.toFixed(i >= 3 ? 2 : 1);
  return text + " " + units[i];
}

function fmtSpeed(bytesPerSec) {
  if (bytesPerSec == null) return "—";
  return fmtBytes(bytesPerSec) + "/s";
}

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (ch) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
  }[ch]));
}

const APP_ALIASES = {
  msedge: "Microsoft Edge", msedgewebview2: "嵌入式 Web 内核", chrome: "Google Chrome",
  firefox: "Firefox", explorer: "Windows 资源管理器", wechatappex: "微信（小程序）",
  weixin: "微信", wechat: "微信", qq: "QQ", dingtalk: "钉钉", feishu: "飞书",
  code: "VS Code", steam: "Steam", telegram: "Telegram", discord: "Discord",
  onedrive: "OneDrive", baidu_netdisk: "百度网盘", cloudmusic: "网易云音乐",
};

function displayName(name) {
  const n = String(name || "").toLowerCase().replace(/\.exe$/, "");
  return APP_ALIASES[n] || name;
}

let lastData = null;

function renderStatus(d) {
  const chip = $("state-chip").querySelector(".dot");
  const text = $("state-text");
  if (d.state === "Available") {
    chip.className = "dot ok";
    text.textContent = "已连接 · " + (d.version || "mihomo");
  } else {
    chip.className = "dot bad";
    text.textContent = d.state === "AccessDenied" ? "密钥被拒绝" : "未连接（点⚙设置）";
  }
  $("core-version").textContent = d.version ? "core · " + d.version : "mihomo";
  $("capture-state").textContent = "应用采集 ETW: " + (d.captureState || "—") + (d.captureState !== "Running" ? "（以管理员运行可启用）" : "");
}

function renderMetrics(d) {
  $("speed-down").textContent = fmtSpeed(d.speedDown);
  $("speed-up").textContent = fmtSpeed(d.speedUp);
  $("active-count").textContent = d.active ?? "—";
  $("session-total").textContent = fmtBytes((d.sessionDown || 0) + (d.sessionUp || 0));
}

function renderBars(containerId, rows) {
  const el = $(containerId);
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map((r) => r.down + r.up), 1);
  el.innerHTML = rows.map((r) => {
    const total = r.down + r.up;
    const pct = Math.max(2, (total / max) * 100);
    const downShare = total > 0 ? (r.down / total) * 100 : 0;
    return `<div class="bar-row">
      <div class="bar-name" title="${esc(r.host || r.route || r.app)}">${esc(r.host || r.route || r.app)}</div>
      <div class="bar-track">
        <div class="bar-fill" style="width:${pct}%">
          <div class="bar-down" style="width:${downShare}%"></div>
          <div class="bar-up"></div>
        </div>
      </div>
      <div class="bar-value num-down">${fmtBytes(r.down)}</div>
      <div class="bar-value num-up">${fmtBytes(r.up)}</div>
      <div class="bar-value">${r.count != null ? r.count + " 次" : ""}</div>
    </div>`;
  }).join("");
}

function renderConnections(d) {
  const body = $("conn-body");
  const rows = d.connections || [];
  if (!rows.length) { body.innerHTML = '<tr><td colspan="6" class="empty">暂无活动连接数据</td></tr>'; return; }
  body.innerHTML = rows.map((r) => `<tr>
    <td title="${esc(r.id)}">${esc(r.host)}</td>
    <td title="${esc(r.app)}">${esc(displayName(r.app))}</td>
    <td><span class="route-chip route-${esc(r.route)}">${esc(r.route)}</span></td>
    <td class="rule-cell" title="${esc(r.rule)}">${esc(r.rule || "—")}</td>
    <td>${esc(r.network)}</td>
    <td class="num">${fmtBytes(r.down)}</td>
    <td class="num">${fmtBytes(r.up)}</td>
  </tr>`).join("");
}

function drawChart(d) {
  const canvas = $("speed-chart");
  const ratio = window.devicePixelRatio || 1;
  const w = canvas.clientWidth, h = 120;
  canvas.width = w * ratio; canvas.height = h * ratio;
  const ctx = canvas.getContext("2d");
  ctx.scale(ratio, ratio);
  ctx.clearRect(0, 0, w, h);

  const samples = d.speedSamples || [];
  const grad = ctx.createLinearGradient(0, 0, 0, h);
  grad.addColorStop(0, "rgba(108, 140, 255, 0.35)");
  grad.addColorStop(1, "rgba(108, 140, 255, 0)");

  const maxV = Math.max(...samples, 1);
  const step = samples.length > 1 ? w / (samples.length - 1) : w;
  const pts = samples.map((v, i) => [i * step, h - 8 - (v / maxV) * (h - 22)]);

  if (pts.length > 1) {
    ctx.beginPath();
    ctx.moveTo(pts[0][0], pts[0][1]);
    for (const [x, y] of pts) ctx.lineTo(x, y);
    ctx.strokeStyle = "#6c8cff"; ctx.lineWidth = 1.8; ctx.stroke();
    ctx.lineTo(pts[pts.length - 1][0], h); ctx.lineTo(pts[0][0], h); ctx.closePath();
    ctx.fillStyle = grad; ctx.fill();
  }

  ctx.fillStyle = "#8b93a7"; ctx.font = "10px Segoe UI";
  ctx.fillText(fmtSpeed(maxV), 4, 12);
  ctx.fillText("0", 4, h - 2);
}

async function loadSettings() {
  try {
    const stored = JSON.parse(localStorage.getItem("flowledger-config") || "null");
    if (stored) {
      $("cfg-controller").value = stored.controller || "http://127.0.0.1:9097";
      $("cfg-secret").value = stored.secret || "";
      $("cfg-port").value = stored.port || 7897;
      return;
    }
  } catch {}
  $("cfg-controller").value = "http://127.0.0.1:9097";
  $("cfg-port").value = 7897;
}

let historyStream = "proxy-hosts";

async function loadHistory() {
  try {
    const r = await (await fetch(`/api/history/report?stream=${encodeURIComponent(historyStream)}&days=7`)).json();
    drawHistoryChart(r);
    renderHistoryTop(r);
  } catch {}
}

function drawHistoryChart(report) {
  const canvas = $("history-chart");
  const ratio = window.devicePixelRatio || 1;
  const w = canvas.clientWidth, h = 140;
  canvas.width = w * ratio; canvas.height = h * ratio;
  const ctx = canvas.getContext("2d");
  ctx.scale(ratio, ratio);
  ctx.clearRect(0, 0, w, h);
  const days = report.days || [];
  if (!days.length) {
    ctx.fillStyle = "#8b93a7"; ctx.font = "12px Segoe UI";
    ctx.fillText("近 7 天暂无数据 · 仪表盘持续运行后自动累积", 8, 20);
    return;
  }
  const maxV = Math.max(...days.map((x) => x.down + x.up), 1);
  const gap = 8, bw = Math.max(10, (w - gap * (days.length + 1)) / days.length);
  days.forEach((d, i) => {
    const total = d.down + d.up;
    const bh = Math.max(2, (total / maxV) * (h - 34));
    const x = gap + i * (bw + gap);
    const downH = total > 0 ? bh * (d.down / total) : 0;
    ctx.fillStyle = "#4f9cf9";
    ctx.fillRect(x, h - 20 - downH, bw, downH);
    ctx.fillStyle = "#4fd6be";
    ctx.fillRect(x, h - 20 - bh, bw, bh - downH);
    ctx.fillStyle = "#8b93a7"; ctx.font = "10px Segoe UI"; ctx.textAlign = "center";
    ctx.fillText(d.date, x + bw / 2, h - 6);
    ctx.fillText(fmtBytes(total), x + bw / 2, h - 24 - bh);
    ctx.textAlign = "left";
  });
}

function renderHistoryTop(report) {
  const el = $("history-top");
  const rows = report.top || [];
  if (!rows.length) { el.innerHTML = '<div class="empty">暂无历史数据（持续运行即自动累积）</div>'; return; }
  const max = Math.max(...rows.map((r) => r.down + r.up), 1);
  el.innerHTML = rows.map((r) => {
    const total = r.down + r.up;
    const pct = Math.max(2, (total / max) * 100);
    const downShare = total > 0 ? (r.down / total) * 100 : 0;
    return `<div class="bar-row">
      <div class="bar-name" title="${esc(r.label)}">${esc(r.label)}</div>
      <div class="bar-track">
        <div class="bar-fill" style="width:${pct}%">
          <div class="bar-down" style="width:${downShare}%"></div>
          <div class="bar-up"></div>
        </div>
      </div>
      <div class="bar-value num-down">${fmtBytes(r.down)}</div>
      <div class="bar-value num-up">${fmtBytes(r.up)}</div>
      <div class="bar-value"></div>
    </div>`;
  }).join("");
}

async function init() {
  await loadSettings();
  // Push saved config to server on boot.
  const stored = JSON.parse(localStorage.getItem("flowledger-config") || "null");
  if (stored) await fetch("/api/config", { method: "POST", body: JSON.stringify(stored) });

  $("settings-btn").onclick = () => $("modal").classList.remove("hidden");
  $("cfg-cancel").onclick = () => $("modal").classList.add("hidden");
  $("cfg-save").onclick = async () => {
    const config = {
      controller: $("cfg-controller").value.trim(),
      secret: $("cfg-secret").value,
      port: Number($("cfg-port").value) || 7897,
    };
    localStorage.setItem("flowledger-config", JSON.stringify(config));
    await fetch("/api/config", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(config) });
    $("modal").classList.add("hidden");
  };

  document.querySelectorAll("#history-tabs .tab").forEach((btn) => {
    btn.onclick = () => {
      document.querySelectorAll("#history-tabs .tab").forEach((b) => b.classList.remove("active"));
      btn.classList.add("active");
      historyStream = btn.dataset.stream;
      loadHistory();
    };
  });
  loadHistory();
  setInterval(loadHistory, 60000);

  setInterval(refresh, 2000);
  refresh();
}

async function refresh() {
  try {
    const d = await (await fetch("/api/live")).json();
    lastData = d;
    renderStatus(d);
    renderMetrics(d);
    renderBars("host-list", d.hosts);
    renderBars("rule-list", (d.rules || []).map((r) => ({ host: r.label, down: r.down, up: r.up, count: r.count })));
    renderBars("route-list", d.routes);
    renderBars("app-list", (d.apps || []).map((a) => ({ host: displayName(a.app), down: a.bytes, up: 0 })));
    renderConnections(d);
    drawChart(d);
  } catch (e) {
    const chip = $("state-chip").querySelector(".dot");
    chip.className = "dot bad";
    $("state-text").textContent = "服务未响应";
  }
}

init();
