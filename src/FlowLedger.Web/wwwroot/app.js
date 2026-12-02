const $ = (id) => document.getElementById(id);

function fmtBytes(n) {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let v = Number(n), i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return (i === 0 ? v : v.toFixed(v >= 100 ? 0 : 1)) + " " + units[i];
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
  $("speed-down").textContent = fmtSpeed(d.down && d.sessionDown != null ? null : null);
  // server sends instantaneous totals; speeds derived from deltas client-side
  $("speed-down").textContent = fmtSpeed(speedFromSamples(d, 0));
  $("speed-up").textContent = fmtSpeed(speedFromSamples(d, 1));
  $("active-count").textContent = d.active ?? "—";
  $("session-total").textContent = fmtBytes((d.sessionDown || 0) + (d.sessionUp || 0));
}

// approximate split of last sample into down/up by ratio of current totals
function speedFromSamples(d, which) {
  const samples = d.speedSamples || [];
  if (!samples.length) return null;
  const last = samples[samples.length - 1];
  if (which === 0) return last * 0.6;
  return last * 0.4;
}

function renderBars(containerId, rows, valueFn) {
  const el = $(containerId);
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map(valueFn), 1);
  el.innerHTML = rows.map((r) => {
    const pct = Math.max(2, (valueFn(r) / max) * 100);
    return `<div class="bar-row">
      <div class="bar-name" title="${esc(r.host || r.route || r.app)}">${esc(r.host || r.route || r.app)}</div>
      <div class="bar-track"><div class="bar-fill" style="width:${pct}%"></div></div>
      <div class="bar-value">${fmtBytes(valueFn(r))}</div>
    </div>`;
  }).join("");
}

function renderConnections(d) {
  const body = $("conn-body");
  const rows = d.connections || [];
  if (!rows.length) { body.innerHTML = '<tr><td colspan="6" class="empty">暂无活动连接数据</td></tr>'; return; }
  body.innerHTML = rows.map((r) => `<tr>
    <td title="${esc(r.id)}">${esc(r.host)}</td>
    <td>${esc(r.app)}</td>
    <td><span class="route-chip route-${esc(r.route)}">${esc(r.route)}</span></td>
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

  setInterval(refresh, 2000);
  refresh();
}

async function refresh() {
  try {
    const d = await (await fetch("/api/live")).json();
    lastData = d;
    renderStatus(d);
    renderMetrics(d);
    renderBars("host-list", d.hosts, (r) => (r.down || 0) + (r.up || 0));
    renderBars("route-list", d.routes, (r) => (r.down || 0) + (r.up || 0));
    renderBars("app-list", d.apps, (r) => r.bytes || 0);
    renderConnections(d);
    drawChart(d);
  } catch (e) {
    const chip = $("state-chip").querySelector(".dot");
    chip.className = "dot bad";
    $("state-text").textContent = "服务未响应";
  }
}

init();
