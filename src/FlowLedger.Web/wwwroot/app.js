const $ = (id) => document.getElementById(id);

const PALETTE = ["#7c5cff", "#38bdf8", "#34d399", "#f59e0b", "#f472b6", "#a78bfa", "#22d3ee", "#fb7185"];

const ICONS = {
  flow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M4 17l4-6 4 3 5-8 3 4"/></svg>',
  db: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><ellipse cx="12" cy="5" rx="8" ry="2.5"/><path d="M4 5v14c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5V5"/><path d="M4 12c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5"/></svg>',
  globe: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.5 2.7 3.8 5.8 3.8 9S14.5 18.3 12 21c-2.5-2.7-3.8-5.8-3.8-9S9.5 5.7 12 3z"/></svg>',
  apps: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><rect x="3" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="3" y="13.5" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="13.5" width="7.5" height="7.5" rx="1.5"/></svg>',
  pulse: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M2 12h4l3-8 4 16 3-8h6"/></svg>',
  shield: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M12 2l8 3v6c0 5-3.4 8.6-8 11-4.6-2.4-8-6-8-11V5l8-3z"/><path d="M9 12l2 2 4-4"/></svg>',
};

document.querySelectorAll(".metric-icon").forEach((el) => {
  el.innerHTML = ICONS[el.dataset.icon] || "";
});

function fmtBytes(n) {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let v = Number(n), i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  const text = i === 0 ? Math.round(v).toString() : v.toFixed(i >= 3 ? 2 : 1);
  return text + " " + units[i];
}

function fmtSpeed(n) {
  if (n == null) return "—";
  return fmtBytes(n) + "/s";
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

function setupCanvas(canvas, height) {
  const ratio = window.devicePixelRatio || 1;
  const w = canvas.clientWidth;
  canvas.width = w * ratio; canvas.height = height * ratio;
  canvas.style.height = height + "px";
  const ctx = canvas.getContext("2d");
  ctx.scale(ratio, ratio);
  ctx.clearRect(0, 0, w, height);
  return { ctx, w, h: height };
}

/* ---------- overview ---------- */

let overviewRange = "today";
let overviewBucket = 0; // 0 = auto per range
// Live tail: bytes observed since the last full overview fetch, appended as a
// moving final bucket so the trend line visibly grows between overview loads.
const tail = { down: 0, up: 0, minutes: 0 };

function renderOverviewCards(d, live) {
  $("today-conns").textContent = d.today.conns ?? "—";
  $("today-traffic").textContent = fmtBytes(d.today.traffic ?? 0);
  $("today-domains").textContent = d.today.domains ?? "—";
  $("today-apps").textContent = d.today.apps ?? "—";
  $("active-count").textContent = live?.active ?? "—";
  $("conn-results").textContent = `${live?.connsMatched ?? 0} / ${live?.connsBlocked ?? 0} / ${live?.connsFailed ?? 0}`;
}

function drawTrendCore(rows, opts) {
  const canvas = $("trend-chart");
  if (!canvas) return;
  const { ctx, w, h } = setupCanvas(canvas, opts.height || 260);
  const padL = 54, padR = 14, padT = 14, padB = 26;
  const plotW = w - padL - padR, plotH = h - padT - padB;
  if (!rows.length) {
    ctx.fillStyle = "#8b93a7"; ctx.font = "12px Segoe UI";
    ctx.fillText("所选范围内暂无数据", padL, h / 2);
    return;
  }

  const maxV = Math.max(...rows.map((r) => r.down + r.up), 1);
  ctx.strokeStyle = "rgba(255,255,255,0.05)"; ctx.lineWidth = 1;
  ctx.fillStyle = "#7e879e"; ctx.font = "10px Segoe UI"; ctx.textAlign = "left";
  for (let i = 0; i <= 4; i++) {
    const y = padT + (plotH / 4) * i;
    ctx.beginPath(); ctx.moveTo(padL, y); ctx.lineTo(w - padR, y); ctx.stroke();
    ctx.fillText(fmtBytes(maxV * (1 - i / 4)), 4, y + 3);
  }

  const x = (i) => padL + (plotW * i) / Math.max(rows.length - 1, 1);
  const y = (v) => padT + plotH - (v / maxV) * plotH;

  const series = [
    { key: "down", color: "#4f9cf9" },
    { key: "up", color: "#34d399" },
  ];
  for (const s of series) {
    const pts = rows.map((r, i) => [x(i), y(r[s.key])]);
    if (pts.length < 2) continue;
    ctx.beginPath();
    ctx.moveTo(pts[0][0], pts[0][1]);
    for (let i = 1; i < pts.length; i++) {
      const [x0, y0] = pts[i - 1], [x1, y1] = pts[i];
      const mx = (x0 + x1) / 2;
      ctx.bezierCurveTo(mx, y0, mx, y1, x1, y1);
    }
    ctx.strokeStyle = s.color; ctx.lineWidth = 2; ctx.stroke();
    ctx.lineTo(pts[pts.length - 1][0], padT + plotH);
    ctx.lineTo(pts[0][0], padT + plotH); ctx.closePath();
    const grad = ctx.createLinearGradient(0, padT, 0, padT + plotH);
    grad.addColorStop(0, s.color + "55"); grad.addColorStop(1, s.color + "00");
    ctx.fillStyle = grad; ctx.fill();
  }

  ctx.fillStyle = "#7e879e"; ctx.textAlign = "center";
  const labelEvery = Math.min(6, Math.max(1, rows.length));
  rows.forEach((r, i) => {
    if (i % labelEvery === 0 || i === rows.length - 1) { ctx.fillText(r.label, x(i), h - 8); }
  });
  ctx.textAlign = "left";
}

let lastSpeedDown = 0, lastSpeedUp = 0, lastTailTime = 0;

function drawTrend(d) {
  const rows = (d.trend || []).slice();
  if (tail.down + tail.up > 0 && rows.length > 0) {
    rows[rows.length - 1] = { label: "现在", down: rows[rows.length - 1].down + tail.down, up: rows[rows.length - 1].up + tail.up };
  } else if (tail.down + tail.up > 0) {
    rows.push({ label: "现在", down: tail.down, up: tail.up });
  }
  drawTrendCore(rows, { height: 260 });
}

function renderTrend(d, live) {
  if (live && lastSpeedDown && lastSpeedUp) {
    // Accumulate observed bytes into the live tail using real elapsed time.
    const now = Date.now() / 1000;
    const elapsed = lastTailTime > 0 ? Math.min(now - lastTailTime, 10) : 2;
    lastTailTime = now;
    tail.down += Math.max(0, live.speedDown) * elapsed;
    tail.up += Math.max(0, live.speedUp) * elapsed;
  }
  lastSpeedDown = live ? live.speedDown : lastSpeedDown;
  lastSpeedUp = live ? live.speedUp : lastSpeedUp;
  drawTrend(d);
}

function renderRatio(d) {
  const canvas = $("ratio-chart");
  const { ctx, w } = setupCanvas(canvas, 200);
  const ratio = d.ratio || [];
  const colors = { PROXY: "#7c5cff", DIRECT: "#34d399", UNKNOWN: "#64748b" };
  const names = { PROXY: "代理", DIRECT: "直连", UNKNOWN: "未知" };
  const data = ratio.map((r) => ({ name: names[r.route] || r.route, bytes: r.bytes, color: colors[r.route] || "#64748b" }));
  const total = data.reduce((s, r) => s + r.bytes, 0);

  const cx = w / 2, cy = 96, radius = 66, thickness = 22;
  if (total <= 0) {
    ctx.strokeStyle = "rgba(255,255,255,0.07)"; ctx.lineWidth = thickness;
    ctx.beginPath(); ctx.arc(cx, cy, radius, 0, Math.PI * 2); ctx.stroke();
    ctx.fillStyle = "#8b93a7"; ctx.font = "12px Segoe UI"; ctx.textAlign = "center";
    ctx.fillText("暂无数据", cx, cy + 4);
  } else {
    let angle = -Math.PI / 2;
    for (const seg of data) {
      const sweep = (seg.bytes / total) * Math.PI * 2;
      ctx.strokeStyle = seg.color; ctx.lineWidth = thickness; ctx.lineCap = "butt";
      ctx.beginPath(); ctx.arc(cx, cy, radius, angle, angle + Math.max(sweep, 0.01)); ctx.stroke();
      angle += sweep;
    }
    const proxy = data.find((x) => x.name === "代理");
    const proxyPct = proxy ? Math.round((proxy.bytes / total) * 100) : 0;
    ctx.fillStyle = "#e6e9f0"; ctx.font = "600 20px Segoe UI"; ctx.textAlign = "center";
    ctx.fillText(proxyPct + "%", cx, cy + 2);
    ctx.fillStyle = "#8b93a7"; ctx.font = "10px Segoe UI";
    ctx.fillText("代理占比", cx, cy + 20);
  }

  $("ratio-legend").innerHTML = data.map((seg) =>
    `<span class="legend-item"><span class="legend-dot" style="background:${seg.color}"></span>${seg.name} · ${fmtBytes(seg.bytes)}</span>`
  ).join("");
}

function renderRank(containerId, rows, kind) {
  const el = $(containerId);
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map((r) => r.down + r.up), 1);
  const color = kind === "app" ? PALETTE.slice().reverse() : PALETTE;
  el.innerHTML = rows.map((r, i) => {
    const total = r.down + r.up;
    const pct = Math.max(2, (total / max) * 100);
    const label = kind === "app" ? displayName(r.name) : r.name;
    return `<div class="bar-row">
      <div class="bar-name clickable" data-kind="${kind}" data-key="${esc(r.name)}" title="${esc(r.name)}">${esc(label)}</div>
      <div class="bar-track"><div class="bar-fill rank" style="width:${pct}%;background:${color[i % color.length]}"></div></div>
      <div class="bar-value">${fmtBytes(total)}</div>
    </div>`;
  }).join("");
  el.querySelectorAll(".clickable").forEach((node) => {
    node.onclick = () => openDrill(node.dataset.kind, node.dataset.key);
  });
}

const RANGE_MINUTES = { today: 1440, 15: 15, 60: 60, 360: 360 };

async function loadOverview() {
  try {
    const minutes = RANGE_MINUTES[overviewRange] || 1440;
    const params = new URLSearchParams({ minutes });
    if (overviewBucket > 0) { params.set("bucket", overviewBucket); }
    const d = await (await fetch(`/api/overview?${params}`)).json();
    lastOverview = d;
    tail.down = 0; tail.up = 0; // fresh full snapshot; tail restarts
    renderOverviewCards(d, lastData);
    renderTrend(d, lastData);
    renderRatio(d);
    renderRank("domain-rank", d.domains, "domain");
    renderRank("app-rank", d.apps, "app");
    const bucketLabel = d.bucketSeconds ? ` · 粒度 ${d.bucketSeconds >= 3600 ? `${d.bucketSeconds / 3600} 小时` : d.bucketSeconds >= 60 ? `${d.bucketSeconds / 60} 分钟` : `${d.bucketSeconds} 秒`}` : "";
    const hints = { today: "今日", 15: "近 15 分钟", 60: "近 1 小时", 360: "近 6 小时" };
    $("trend-range-hint").textContent = (hints[overviewRange] || "今日") + bucketLabel;
  } catch {}
}

/* ---------- live ---------- */

let lastData = null;
let lastOverview = null;
let lastHistory = null;
let currentView = "overview";

/* ---------- data quality ---------- */

const QUALITY_LABELS = {
  Healthy: "正常",
  Degraded: "降级",
  Unavailable: "不可用",
};

function switchView(view) {
  currentView = view;
  document.querySelectorAll(".view-tab").forEach((btn) => {
    btn.classList.toggle("active", btn.dataset.view === view);
  });
  $("overview-view").classList.toggle("hidden", view !== "overview");
  $("quality-view").classList.toggle("hidden", view !== "quality");
  document.title = view === "quality" ? "NetScope · 数据质量" : "FlowLedger · 流量总览";
  if (view === "quality") {
    loadQuality();
  } else if (lastOverview) {
    requestAnimationFrame(() => { drawTrend(lastOverview); drawRatio(lastOverview); });
  }
}

async function loadQuality() {
  try {
    const response = await fetch("/api/quality", { cache: "no-store" });
    if (!response.ok) { throw new Error(`HTTP ${response.status}`); }
    const report = await response.json();
    renderQuality(report);
  } catch (error) {
    $("quality-updated").textContent = "读取失败";
    $("quality-summary").textContent = "无法读取数据质量快照";
    $("quality-layers").innerHTML = "";
    $("quality-notices").innerHTML = `<div class="quality-notice">数据质量 API 暂不可用：${esc(error.message)}</div>`;
  }
}

function renderQuality(report) {
  const updated = new Date(report.capturedAt);
  $("quality-updated").textContent = `更新于 ${updated.toLocaleTimeString()} · 每 5 秒刷新`;
  const status = QUALITY_LABELS[report.overall] || report.overall;
  const healthyCount = (report.layers || []).filter((layer) => layer.status === "Healthy").length;
  $("quality-summary").innerHTML = `
    <span class="quality-status ${esc(report.overall.toLowerCase())}">${esc(status)}</span>
    ${esc(report.summary)}
    <small>${esc(healthyCount)} 个数据层完全正常；异常层仍可能提供部分有效数据，但不应被解释为完整覆盖。</small>`;
  $("quality-layers").innerHTML = (report.layers || []).map((layer) => `
    <section class="card quality-layer">
      <div class="quality-layer-head">
        <div>
          <div class="quality-layer-title">${esc(layer.title)}</div>
          <div class="quality-layer-summary">${esc(layer.summary)}</div>
        </div>
        <span class="quality-status ${esc(layer.status.toLowerCase())}">${esc(QUALITY_LABELS[layer.status] || layer.status)}</span>
      </div>
      <div class="quality-metrics">
        ${(layer.metrics || []).map((metric) => `
          <div class="quality-metric">
            <span>${esc(metric.label)}</span>
            <b class="${metric.isGood === true ? "good" : metric.isGood === false ? "bad" : ""}">${esc(metric.value)}</b>
          </div>`).join("")}
      </div>
    </section>`).join("");
  $("quality-notices").innerHTML = (report.notices || []).map((notice) =>
    `<div class="quality-notice">${esc(notice)}</div>`
  ).join("");
}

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
  $("capture-state").textContent = "应用采集 ETW: " + (d.captureState || "—") + (d.captureState !== "Running" ? "（以管理员运行可启用）" : "");
}

function renderLive(d) {
  $("speed-down").textContent = fmtSpeed(d.speedDown);
  $("speed-up").textContent = fmtSpeed(d.speedUp);
  $("live-down").textContent = "↓ " + fmtSpeed(d.speedDown);
  $("live-up").textContent = "↑ " + fmtSpeed(d.speedUp);
  $("conn-results").textContent = `${d.connsMatched ?? 0} / ${d.connsBlocked ?? 0} / ${d.connsFailed ?? 0}`;
}

function renderBars(containerId, rows, drillKind) {
  const el = $(containerId);
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map((r) => r.down + r.up), 1);
  el.innerHTML = rows.map((r, i) => {
    const total = r.down + r.up;
    const pct = Math.max(2, (total / max) * 100);
    const downShare = total > 0 ? (r.down / total) * 100 : 0;
    const key = r.host || r.route || r.app;
    const label = drillKind === "app" ? displayName(key) : key;
    const paths = Array.isArray(r.paths) ? r.paths.filter(Boolean) : [];
    const pathLabel = paths.length === 1 ? paths[0] : paths.length > 1 ? `多个路径（${paths.length}）` : "";
    const title = [drillKind ? "点击查看下钻分析" : "", paths.join("\n")].filter(Boolean).join("\n");
    const click = drillKind
      ? ` class="clickable bar-name" data-kind="${drillKind}" data-key="${esc(key)}" title="${esc(title)}"`
      : ` class="bar-name" title="${esc(title)}"`;
    return `<div class="bar-row">
      <div${click}>${esc(label)}${pathLabel ? `<span class="bar-sub">${esc(pathLabel)}</span>` : ""}</div>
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
  el.querySelectorAll(".clickable").forEach((node) => {
    node.onclick = () => openDrill(node.dataset.kind, node.dataset.key);
  });
}

function renderConnections(d) {
  const body = $("conn-body");
  const rows = d.connections || [];
  if (!rows.length) { body.innerHTML = '<tr><td colspan="7" class="empty">暂无活动连接数据</td></tr>'; return; }
  body.innerHTML = rows.map((r) => `<tr>
    <td class="clickable" data-cell="host" data-key="${esc(r.host)}">${esc(r.host)}</td>
    <td class="clickable" data-cell="app" data-key="${esc(r.app)}" title="${esc(r.app)}">${esc(displayName(r.app))}</td>
    <td><span class="route-chip route-${esc(r.route)}">${esc(r.route)}</span></td>
    <td class="rule-cell" title="${esc(r.rule)}">${esc(r.rule || "—")}</td>
    <td>${esc(r.network)}</td>
    <td class="num">${fmtBytes(r.down)}</td>
    <td class="num">${fmtBytes(r.up)}</td>
  </tr>`).join("");
  body.querySelectorAll(".clickable").forEach((node) => {
    node.onclick = () => openDrill(node.dataset.cell === "app" ? "app" : "domain", node.dataset.key);
  });
}

/* ---------- history ---------- */

let historyStream = "proxy-hosts";

async function loadHistory() {
  try {
    const report = await (await fetch(`/api/history/report?stream=${encodeURIComponent(historyStream)}&days=7`)).json();
    lastHistory = report;
    drawHistoryChart(report);
    renderHistoryTop(report);
  } catch {}
}

function drawHistoryChart(report) {
  const canvas = $("history-chart");
  if (!canvas) return;
  const { ctx, w, h } = setupCanvas(canvas, 150);
  const grid = report.heatmap;
  if (!grid || !grid.hours) { return; }

  // Backend flattens as [hour*7 + day]; JS rebuilds hour-major matrix.
  const flat = grid.hours || [];
  const hours = 24;
  const days = grid.weekDays ? grid.weekDays.length : 7;
  const matrix = [];
  for (let hr = 0; hr < hours; hr++) { matrix[hr] = []; for (let d = 0; d < days; d++) { matrix[hr][d] = flat[hr * days + d] || 0; } }
  const legendW = 92, cellGap = 3, padT = 26, padB = 10, padL = 4, padR = 4;
  const cellW = (w - legendW - padL - padR - cellGap * (hours - 1)) / hours;
  const cellH = Math.min(18, (h - padT - padB - cellGap * (days - 1)) / days);

  // Horizontal rows = days (Mon..Sun), vertical columns = hours (0..23).
  ctx.font = "10px Segoe UI";
  for (let d = 0; d < days; d++) {
    const y = padT + d * (cellH + cellGap);
    ctx.fillStyle = "#5a6172"; ctx.textAlign = "right";
    ctx.fillText((grid.weekDays && grid.weekDays[d]) || (d + 1), legendW - 8, y + cellH - 4);
    for (let hr = 0; hr < hours; hr++) {
      const value = matrix[hr] ? (matrix[hr][d] || 0) : 0;
      const intensity = value > 0 ? Math.min(1, Math.log10(value + 1) / 4.5) : 0; // log scale so both tiny and heavy traffic read
      const x = legendW + padL + hr * (cellW + cellGap);
      if (value > 0) {
        ctx.fillStyle = `rgba(108, 140, 255, ${0.18 + intensity * 0.82})`;
      } else {
        ctx.fillStyle = "rgba(255,255,255,0.025)";
      }
      ctx.beginPath();
      if (ctx.roundRect) { ctx.roundRect(x, y, cellW, cellH, 3); } else { ctx.rect(x, y, cellW, cellH); }
      ctx.fill();
    }
  }

  ctx.textAlign = "left"; ctx.fillStyle = "#5a6172";
  for (let hr = 0; hr < hours; hr += 4) {
    const x = legendW + padL + hr * (cellW + cellGap);
    ctx.fillText(String(hr).padStart(2, "0"), x, 12);
  }
}

function renderHistoryTop(report) {
  const el = $("history-top");
  const rows = (report.top || []).filter((r) => r.label);
  if (!rows.length) { el.innerHTML = '<div class="empty">历史数据从仪表盘运行开始累积 · 关掉再开也不会丢</div>'; return; }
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
      <div class="bar-value">${fmtBytes(total)}</div>
    </div>`;
  }).join("");
}

/* ---------- drill ---------- */

async function openDrill(kind, key) {
  $("drill").classList.remove("hidden");
  $("drill-title").textContent = kind === "domain" ? `域名分析 · ${key}` : `应用分析 · ${displayName(key)}`;
  $("drill-summary").innerHTML = "加载中…";
  $("drill-tables").innerHTML = "";
  try {
    const r = await (await fetch(`/api/drill/${kind}?name=${encodeURIComponent(key)}`)).json();
    $("drill-summary").innerHTML = `
      <span>连接 <b>${r.count ?? 0}</b> 次</span>
      <span>下载 <b>${fmtBytes(r.down)}</b></span>
      <span>上传 <b>${fmtBytes(r.up)}</b></span>`;
    const tables = [];
    if (kind === "domain") {
      tables.push(`<div class="drill-table-title">访问过该域名的应用</div><table><thead><tr><th>应用</th><th>路径</th><th class="num">次数</th><th class="num">下载</th><th class="num">上传</th><th>最近访问</th></tr></thead><tbody>${
        (r.apps || []).map((a) => `<tr class="clickable" data-cell="app" data-key="${esc(a.app)}"><td>${esc(displayName(a.app))}</td><td class="rule-cell" title="${esc(a.appPath || "")}">${esc(a.appPath || "—")}</td><td class="num">${a.count}</td><td class="num">${fmtBytes(a.down)}</td><td class="num">${fmtBytes(a.up)}</td><td>${esc(a.lastSeen)}</td></tr>`).join("") || '<tr><td colspan="6" class="empty">暂无数据</td></tr>'}</tbody></table>`);
    } else {
      tables.push(`<div class="drill-table-title">该应用访问过的域名</div><table><thead><tr><th>域名</th><th class="num">次数</th><th class="num">下载</th><th class="num">上传</th><th>最近访问</th></tr></thead><tbody>${
        (r.hosts || []).map((h) => `<tr class="clickable" data-cell="host" data-key="${esc(h.host)}"><td>${esc(h.host)}</td><td class="num">${h.count}</td><td class="num">${fmtBytes(h.down)}</td><td class="num">${fmtBytes(h.up)}</td><td>${esc(h.lastSeen)}</td></tr>`).join("") || '<tr><td colspan="5" class="empty">暂无数据</td></tr>'}</tbody></table>`);
    }
    tables.push(`<div class="drill-table-title">最近事件</div><table><thead><tr><th>时间</th><th>${kind === "domain" ? "应用" : "域名"}</th><th>规则</th><th class="num">下载</th><th class="num">上传</th></tr></thead><tbody>${
      (r.recent || []).map((e) => `<tr><td>${esc((e.timestamp || "").replace("T", " ").slice(5, 19))}</td><td>${esc(kind === "domain" ? displayName(e.app) : e.host)}</td><td class="rule-cell">${esc(e.rule || "—")}</td><td class="num">${fmtBytes(e.down)}</td><td class="num">${fmtBytes(e.up)}</td></tr>`).join("") || '<tr><td colspan="5" class="empty">暂无数据</td></tr>'}</tbody></table>`);
    $("drill-tables").innerHTML = tables.join("");
    $("drill-tables").querySelectorAll(".clickable").forEach((node) => {
      node.onclick = () => openDrill(node.dataset.cell === "app" ? "app" : "domain", node.dataset.key);
    });
  } catch {
    $("drill-summary").textContent = "查询失败";
  }
}

/* ---------- init ---------- */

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
  const stored = JSON.parse(localStorage.getItem("flowledger-config") || "null");
  if (stored) await fetch("/api/config", { method: "POST", body: JSON.stringify(stored) });

  $("settings-btn").onclick = () => $("modal").classList.remove("hidden");
  $("cfg-cancel").onclick = () => $("modal").classList.add("hidden");
  $("drill-close").onclick = () => $("drill").classList.add("hidden");
  $("refresh-btn").onclick = () => {
    if (currentView === "quality") { loadQuality(); return; }
    loadOverview(); refresh();
  };
  document.querySelectorAll(".view-tab").forEach((btn) => {
    btn.onclick = () => switchView(btn.dataset.view);
  });
  switchView(location.hash === "#quality" ? "quality" : "overview");
  $("range-select").onchange = () => {
    overviewRange = $("range-select").value;
    loadOverview();
  };
  $("bucket-select").onchange = () => {
    overviewBucket = Number($("bucket-select").value) || 0;
    loadOverview();
  };
  $("export-csv-btn").onclick = exportCsv;

  // Resize: re-render all canvases without touching live counters.
  let resizeTimer = null;
  window.addEventListener("resize", () => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => {
      if (lastOverview) { drawTrend(lastOverview); drawRatio(lastOverview); }
      if (lastHistory) { drawHistoryChart(lastHistory); }
    }, 180);
  });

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
  loadOverview();
  setInterval(loadOverview, 10000);
  loadQuality();
  setInterval(() => { if (currentView === "quality") { loadQuality(); } }, 5000);

  setInterval(refresh, 2000);
  refresh();
}

function renderDirect(d) {
  const el = $("direct-list");
  const rows = (d.direct || []).filter((r) => r.bytes > 0);
  if (!rows.length) { el.innerHTML = '<div class="empty">暂无直连端点 · 经过代理的流量不计入此表（由代理层统计）</div>'; return; }
  const max = Math.max(...rows.map((r) => r.bytes), 1);
  // Path enum serializes as 0=Direct, 1=OtherProxy, 2=Unknown from the API.
  const pathByNumber = { 0: "直连", 1: "疑似代理", 2: "未知" };
  const pathOf = (r) => pathByNumber[r.path] || "未知";
  el.innerHTML = rows.map((r) => {
    const pct = Math.max(2, (r.bytes / max) * 100);
    const path = pathOf(r);
    const pathClass = r.path === 1 ? " path-proxy" : "";
    return `<div class="bar-row">
      <div class="bar-name" title="${esc(r.app)} → ${esc(r.remote)}">${esc(displayName(r.app))}</div>
      <div class="bar-track"><div class="bar-fill" style="width:${pct}%;background:rgba(245,165,36,0.75)"></div></div>
      <div class="bar-value">${esc(r.remote)}</div>
      <div class="bar-value num-down">${fmtBytes(r.bytes)}</div>
      <div class="bar-value${pathClass}">${path}</div>
    </div>`;
  }).join("");
}

function exportCsv() {
  const stream = document.querySelector("#history-tabs .tab.active")?.dataset.stream || "proxy-hosts";
  const url = `/api/history/csv?stream=${encodeURIComponent(stream)}&days=7`;
  const a = document.createElement("a");
  a.href = url;
  a.download = `netscope-${stream}-${new Date().toISOString().slice(0, 10)}.csv`;
  document.body.appendChild(a);
  a.click();
  a.remove();
}

async function refresh() {
  try {
    const d = await (await fetch("/api/live")).json();
    lastData = d;
    renderStatus(d);
    renderLive(d);
    renderDirect(d);
    // The trend tail moves on every live tick so the chart visibly breathes.
    if (lastOverview) { renderTrend(lastOverview, d); }
    renderBars("rule-list", (d.rules || []).map((r) => ({ host: r.label, down: r.down, up: r.up, count: r.count })));
    renderBars("route-list", d.routes);
    renderBars("app-list", (d.apps || []).map((a) => ({ host: displayName(a.app), down: a.bytes, up: 0, paths: a.paths || [] })));
    renderConnections(d);
  } catch {
    const chip = $("state-chip").querySelector(".dot");
    chip.className = "dot bad";
    $("state-text").textContent = "服务未响应";
  }
}

init();
