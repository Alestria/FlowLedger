const $ = (id) => document.getElementById(id);

const chartColor = (name, fallback) => getComputedStyle(document.documentElement).getPropertyValue(name).trim() || fallback;
const totalBytes = (row) => (row.down ?? 0) + (row.up ?? 0);
const number = (value) => value == null ? "—" : value.toLocaleString("zh-CN");

async function fetchJson(path, options) {
  const timeout = AbortSignal.timeout(8000);
  const signal = options?.signal ? AbortSignal.any([options.signal, timeout]) : timeout;
  const response = await fetch(path, { ...options, signal });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.json();
}

const dateTime = new Intl.DateTimeFormat("zh-CN", {
  month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false,
});

function formatTimestamp(value) {
  if (!value) return "—";
  const time = new Date(value);
  return Number.isNaN(time.getTime()) ? "—" : dateTime.format(time);
}

const ICONS = {
  flow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M4 17l4-6 4 3 5-8 3 4"/></svg>',
  db: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><ellipse cx="12" cy="5" rx="8" ry="2.5"/><path d="M4 5v14c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5V5"/><path d="M4 12c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5"/></svg>',
  globe: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.5 2.7 3.8 5.8 3.8 9S14.5 18.3 12 21c-2.5-2.7-3.8-5.8-3.8-9S9.5 5.7 12 3z"/></svg>',
  apps: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><rect x="3" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="3" y="13.5" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="13.5" width="7.5" height="7.5" rx="1.5"/></svg>',
  pulse: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M2 12h4l3-8 4 16 3-8h6"/></svg>',
  shield: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><path d="M12 2l8 3v6c0 5-3.4 8.6-8 11-4.6-2.4-8-6-8-11V5l8-3z"/><path d="M9 12l2 2 4-4"/></svg>',
};

document.querySelectorAll(".metric-icon").forEach((el) => { el.innerHTML = ICONS[el.dataset.icon] || ""; });

function fmtBytes(n) {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let v = Number(n), i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  const text = i === 0 ? Math.round(v).toString() : v.toFixed(i >= 3 ? 2 : 1);
  return text + " " + units[i];
}

function fmtSpeed(n) { return n == null ? "—" : fmtBytes(n) + "/s"; }

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (ch) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[ch]));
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
  return Object.hasOwn(APP_ALIASES, n) ? APP_ALIASES[n] : name || "—";
}

/* ---------- canvas helper ---------- */

function setupCanvas(canvas, height) {
  const ratio = window.devicePixelRatio || 1;
  const w = canvas.clientWidth;
  if (!w) return null;
  canvas.width = Math.round(w * ratio);
  canvas.height = Math.round(height * ratio);
  const ctx = canvas.getContext("2d");
  ctx.scale(ratio, ratio);
  return { ctx, w, h: height };
}

/* ---------- shared bar renderer ---------- */

function rankBadge(i) {
  const cls = i === 0 ? "top1" : i === 1 ? "top2" : i === 2 ? "top3" : "";
  return `<span class="rank-badge ${cls}">${i + 1}</span>`;
}

function rankedName(label, key, kind) {
  if (!kind || !key) return `<div class="bar-name" title="${esc(label)}">${esc(label)}</div>`;
  return `<button type="button" class="clickable bar-name" data-kind="${kind}" data-key="${esc(key)}" title="${esc(key)} · 查看详情">${esc(label)}</button>`;
}

const renderedContent = new WeakMap();

function replaceContent(el, html) {
  // Keep the current control while the user works through a live table with the keyboard.
  if (el.contains(document.activeElement) || renderedContent.get(el) === html) return;
  el.innerHTML = html;
  renderedContent.set(el, html);
}

function renderBars(containerId, rows, opts) {
  const el = $(containerId);
  if (!el) return;
  const o = opts || {};
  if (!rows?.length) { replaceContent(el, `<div class="empty">${esc(o.empty ?? "暂无数据")}</div>`); return; }
  const value = o.value ?? totalBytes;
  const max = Math.max(...rows.map(value), 1);
  replaceContent(el, rows.map((r, i) => {
    const total = value(r);
    const pct = total ? Math.max(2, (total / max) * 100) : 0;
    const key = o.key ? o.key(r) : (r.host || r.route || r.app);
    const label = o.label ? o.label(r) : key;
    const countCell = o.count ? `<div class="bar-count">${number(r.count)}</div>` : "";
    return `<div class="bar-row">
      ${rankBadge(i)}
      ${rankedName(label, key, o.drill)}
      <div class="bar-track" aria-hidden="true"><div class="bar-fill" style="width:${pct}%"></div></div>
      <div class="bar-value">${esc(o.display ? o.display(r) : fmtBytes(total))}</div>
      ${countCell}
    </div>`;
  }).join(""));
}

function dualBars(containerId, rows, opts) {
  const el = $(containerId);
  if (!el) return;
  if (!rows?.length) { replaceContent(el, `<div class="empty">${esc(opts.empty ?? "暂无数据")}</div>`); return; }
  const max = Math.max(...rows.map(totalBytes), 1);
  replaceContent(el, rows.map((r, i) => {
    const total = totalBytes(r);
    const pct = total ? Math.max(2, (total / max) * 100) : 0;
    const downShare = total > 0 ? ((r.down || 0) / total) * 100 : 0;
    const key = opts.key ? opts.key(r) : (r.host || r.route || r.app);
    return `<div class="bar-row">
      ${rankBadge(i)}
      ${rankedName(opts.label ? opts.label(r) : key, key, opts.drill)}
      <div class="bar-track" aria-hidden="true"><div class="bar-fill" style="width:${pct}%"><div class="bar-down" style="width:${downShare}%"></div><div class="bar-up"></div></div></div>
      <div class="bar-value num-down">${fmtBytes(r.down)}</div>
      <div class="bar-value num-up">${fmtBytes(r.up)}</div>
    </div>`;
  }).join(""));
}

/* ---------- live data ---------- */

let lastData = null;
let lastOverview = null;
let lastDomainHistory = null;
let liveStatus = "loading";

function renderStatus(d) {
  const status = $("state-chip");
  const chip = status.querySelector(".dot");
  const text = $("state-text");
  const connected = d?.state === "Available";
  const label = connected ? "已连接 · " + (d.version || "Mihomo") : liveStatus === "error" ? "服务未响应" :
    !d ? "等待采集…" : d.state === "AccessDenied" ? "Mihomo 密钥被拒绝" : "Mihomo 未连接";
  if (text.textContent !== label) {
    text.textContent = label;
    status.title = label;
  }
  chip.className = connected ? "dot ok" : liveStatus === "loading" ? "dot" : "dot bad";
  const capture = { Running: "运行中", AccessDenied: "权限不足", Unavailable: "不可用", Faulted: "采集失败", Initializing: "初始化中" };
  $("capture-state").textContent = "ETW 采集 · " + (capture[d?.captureState] || d?.captureState || "待确认");
}

function renderOverviewCards(overview, live) {
  const today = overview?.today;
  const connected = live?.state === "Available";
  $("today-conns").textContent = number(today?.conns);
  $("today-traffic").textContent = fmtBytes(today?.traffic);
  $("today-domains").textContent = number(today?.domains);
  $("today-apps").textContent = number(today?.apps);
  $("active-count").textContent = connected ? number(live.active) : "—";
  $("conn-results").textContent = connected ? [live.connsMatched, live.connsBlocked, live.connsFailed].map(number).join(" / ") : "—";
  $("live-down").textContent = "↓ " + fmtSpeed(connected ? live.speedDown : null);
  $("live-up").textContent = "↑ " + fmtSpeed(connected ? live.speedUp : null);
}

/* ---------- trend chart ---------- */

function drawTrend(overview, emptyText = "所选范围内暂无数据") {
  const canvas = $("trend-chart");
  if (!canvas) return;
  const surface = setupCanvas(canvas, 260);
  if (!surface) return;
  const { ctx, w, h } = surface;
  const rows = overview?.trend || [];
  const padL = 54, padR = 14, padT = 14, padB = 26;
  const plotW = w - padL - padR, plotH = h - padT - padB;
  const text = chartColor("--chart-text", "#64748b");
  if (!rows.length) {
    ctx.fillStyle = text;
    ctx.font = "12px Segoe UI";
    ctx.textAlign = "center";
    ctx.fillText(emptyText, w / 2, h / 2, w - 20);
    return;
  }
  const maxV = Math.max(...rows.map((row) => Math.max(row.down, row.up)), 1);
  ctx.strokeStyle = chartColor("--chart-grid", "#e2e8f0"); ctx.lineWidth = 1;
  ctx.fillStyle = text; ctx.font = "10px Segoe UI"; ctx.textAlign = "left";
  for (let i = 0; i <= 4; i++) {
    const y = padT + (plotH / 4) * i;
    ctx.beginPath(); ctx.moveTo(padL, y); ctx.lineTo(w - padR, y); ctx.stroke();
    ctx.fillText(fmtBytes(maxV * (1 - i / 4)), 4, y + 3);
  }
  const earliest = overview.fromUnix ?? rows[0].unix;
  const span = (overview.toUnix ?? rows[rows.length - 1].unix) - earliest;
  const position = (i) => Number.isFinite(rows[i].unix) && span > 0 ?
    Math.max(0, Math.min(1, (rows[i].unix - earliest) / span)) : rows.length === 1 ? 0.5 : i / (rows.length - 1);
  const x = (i) => padL + plotW * position(i);
  const y = (v) => padT + plotH - (v / maxV) * plotH;
  for (const s of [{ key: "down", color: chartColor("--down", "#2563eb") }, { key: "up", color: chartColor("--up", "#0f766e") }]) {
    const pts = rows.map((r, i) => [x(i), y(r[s.key])]);
    ctx.beginPath();
    ctx.strokeStyle = s.color;
    ctx.fillStyle = s.color;
    ctx.lineWidth = 2;
    for (let i = 0; i < pts.length; i++) {
      const [px, py] = pts[i];
      if (i === 0 || (overview.bucketSeconds && rows[i].unix - rows[i - 1].unix > overview.bucketSeconds)) ctx.moveTo(px, py);
      else ctx.lineTo(px, py);
    }
    ctx.stroke();
    ctx.beginPath();
    for (const [px, py] of pts) { ctx.moveTo(px + 2, py); ctx.arc(px, py, 2, 0, Math.PI * 2); }
    ctx.fill();
  }
  ctx.fillStyle = text;
  ctx.textAlign = "center";
  let lastLabelX = -Infinity;
  rows.forEach((row, i) => {
    const labelX = Math.min(w - 22, x(i));
    const final = i === rows.length - 1;
    if (!final && (labelX - lastLabelX < 62 || x(rows.length - 1) - labelX < 62)) return;
    ctx.fillText(row.label, labelX, h - 8);
    lastLabelX = labelX;
  });
}

/* ---------- ratio ring ---------- */

function drawRatio(d) {
  const canvas = $("ratio-chart");
  if (!canvas) return;
  const surface = setupCanvas(canvas, 200);
  if (!surface) return;
  const { ctx, w } = surface;
  const ratio = d?.ratio || [];
  const text = chartColor("--chart-text", "#64748b");
  const colors = {
    PROXY: chartColor("--route-proxy", "#2563eb"),
    DIRECT: chartColor("--route-direct", "#0f766e"),
    UNKNOWN: chartColor("--route-unknown", "#94a3b8"),
  };
  const names = { PROXY: "代理", DIRECT: "直连", UNKNOWN: "未知" };
  const data = ratio.filter((r) => r.bytes > 0).map((r) => ({
    route: r.route, name: Object.hasOwn(names, r.route) ? names[r.route] : r.route, bytes: r.bytes,
    color: Object.hasOwn(colors, r.route) ? colors[r.route] : colors.UNKNOWN,
  }));
  const total = data.reduce((s, r) => s + r.bytes, 0);
  const cx = w / 2, cy = 96, radius = 66, thickness = 22;
  if (total <= 0) {
    ctx.strokeStyle = chartColor("--chart-grid", "#e2e8f0"); ctx.lineWidth = thickness;
    ctx.beginPath(); ctx.arc(cx, cy, radius, 0, Math.PI * 2); ctx.stroke();
    ctx.fillStyle = text; ctx.font = "12px Segoe UI"; ctx.textAlign = "center";
    ctx.fillText(d ? "暂无数据" : overviewStatus === "error" ? "加载失败" : "加载中…", cx, cy + 4);
  } else {
    let angle = -Math.PI / 2;
    for (const seg of data) {
      const sweep = (seg.bytes / total) * Math.PI * 2;
      ctx.strokeStyle = seg.color; ctx.lineWidth = thickness; ctx.lineCap = "butt";
      ctx.beginPath(); ctx.arc(cx, cy, radius, angle, angle + sweep); ctx.stroke();
      angle += sweep;
    }
    const proxy = data.find((x) => x.route === "PROXY");
    const proxyPct = proxy ? Math.round((proxy.bytes / total) * 100) : 0;
    ctx.fillStyle = chartColor("--chart-main", "#0f172a"); ctx.font = "600 20px Segoe UI"; ctx.textAlign = "center";
    ctx.fillText(proxyPct + "%", cx, cy + 2);
    ctx.fillStyle = text; ctx.font = "10px Segoe UI";
    ctx.fillText("代理占比", cx, cy + 20);
  }
  const legend = $("ratio-legend");
  if (legend) {
    legend.innerHTML = data.map((seg) =>
      `<span class="legend-item"><span class="legend-dot" style="background:${seg.color}"></span>${esc(seg.name)} · ${fmtBytes(seg.bytes)}</span>`).join("");
  }
}

/* ---------- per-page renderers ---------- */

const domainRank = { drill: "domain", label: (row) => row.name, key: (row) => row.name };
const appRank = { drill: "app", label: (row) => displayName(row.name), key: (row) => row.name };
const countValue = (row) => row.count ?? 0;
const showCount = (row) => `${number(row.count)} 次`;
const sortBy = (rows, value) => [...rows].sort((a, b) => value(b) - value(a));
const appRanking = () => sortBy(lastOverview?.apps || [], totalBytes);
const emptyRow = (columns, message) => `<tr><td colspan="${columns}" class="empty">${esc(message)}</td></tr>`;

function overviewMessage() {
  return overviewStatus === "error" ? "流量记录加载失败" : overviewStatus === "loading" ? "正在载入流量记录…" : "所选范围内暂无数据";
}

function renderOverviewPage() {
  renderOverviewCards(lastOverview, lastData);
  drawTrend(lastOverview, overviewMessage());
  drawRatio(lastOverview);
  renderBars("host-list", (lastOverview?.domains || []).slice(0, 8), { ...domainRank, count: true, empty: overviewMessage() });
  renderBars("app-list", appRanking().slice(0, 8), { ...appRank, empty: overviewMessage() });
}

function renderDomains() {
  const domains = lastOverview?.domains || [];
  const byCount = lastOverview?.domainsByCount || sortBy(domains, countValue);
  renderBars("domain-count-list", byCount.slice(0, 12), { ...domainRank, value: countValue, display: showCount, empty: overviewMessage() });
  dualBars("domain-traffic-list", sortBy(domains, totalBytes).slice(0, 12), { ...domainRank, empty: overviewMessage() });
}

function renderApps() {
  renderBars("apps-rank-list", appRanking().slice(0, 15), { ...appRank, empty: overviewMessage() });
  renderEtwApps(lastData);
}

function etwMessage(live, emptyMessage) {
  if (!live) return liveMessage();
  return live.captureState === "Running" ? emptyMessage : "ETW 采集不可用，请查看数据质量";
}

function renderEtwApps(live) {
  const rows = (live?.apps || []).filter((row) => row.bytes > 0).slice(0, 12);
  renderBars("app-etw-list", rows, { label: (row) => displayName(row.app), value: (row) => row.bytes,
    empty: etwMessage(live, "暂无应用流量") });
}

function liveMessage() {
  return liveStatus === "error" ? "实时数据加载失败" : !lastData ? "正在等待实时数据…" : "Mihomo 未连接，请检查设置";
}

function routeChip(route) {
  const known = route === "DIRECT" || route === "PROXY" ? route : "UNKNOWN";
  return `<span class="route-chip route-${known}">${esc(route || "未知")}</span>`;
}

function renderRouting(d) {
  const connected = d?.state === "Available";
  const routes = connected ? sortBy(d.routes || [], countValue) : [];
  renderBars("route-dist-list", routes.slice(0, 10), { value: countValue, display: showCount,
    empty: connected ? "暂无路由事件" : liveMessage() });
  renderBars("rule-list", connected ? (d.rules || []).slice(0, 12) : [], { key: (row) => row.label, count: true,
    empty: connected ? "暂无规则命中记录" : liveMessage() });

  const rows = connected ? d.connections || [] : [];
  const unmatched = rows.filter((row) => !row.rule);
  const body = $("unmatched-body");
  replaceContent(body, unmatched.length ? unmatched.map((row) => `<tr><td>${esc(row.host || "—")}</td><td>${esc(displayName(row.app))}</td><td>${routeChip(row.route)}</td><td class="num">${fmtBytes(row.down)}</td><td class="num">${fmtBytes(row.up)}</td></tr>`).join("") :
    emptyRow(5, connected ? rows.length ? "当前连接均有规则标签" : "暂无活动连接" : liveMessage()));
}

function cellLink(label, key, kind) {
  return key ? `<button type="button" class="cell-link clickable" data-kind="${kind}" data-key="${esc(key)}" title="${esc(key)} · 查看详情">${esc(label)}</button>` : "—";
}

function renderConnections(d) {
  const body = $("conn-body");
  const connected = d?.state === "Available";
  const rows = connected ? d.connections || [] : [];
  if (!rows.length) { replaceContent(body, emptyRow(7, connected ? "暂无活动连接" : liveMessage())); return; }
  replaceContent(body, rows.map((r) => `<tr>
    <td>${cellLink(r.host, r.host, "domain")}</td>
    <td>${cellLink(displayName(r.app), r.app, "app")}</td>
    <td>${routeChip(r.route)}</td>
    <td class="rule-cell" title="${esc(r.rule)}">${esc(r.rule || "—")}</td>
    <td>${esc(r.network)}</td>
    <td class="num">${fmtBytes(r.down)}</td>
    <td class="num">${fmtBytes(r.up)}</td>
  </tr>`).join(""));
}

const pathNames = { 0: "直连", 1: "疑似代理", 2: "未知", Direct: "直连", OtherProxy: "疑似代理", Unknown: "未知" };
const directRows = (live) => (live?.direct || []).filter((row) => row.bytes > 0);

function renderDirect(d) {
  const el = $("direct-list");
  const rows = directRows(d);
  $("export-csv-btn").disabled = rows.length === 0;
  if (!rows.length) { replaceContent(el, `<div class="empty">${esc(etwMessage(d, "暂无直连端点"))}</div>`); return; }
  const max = Math.max(...rows.map((r) => r.bytes), 1);
  replaceContent(el, rows.map((r, i) => {
    const pct = Math.max(2, (r.bytes / max) * 100);
    const path = pathNames[r.path] || "未知";
    const pathClass = path === "疑似代理" ? " path-proxy" : "";
    return `<div class="bar-row">
      ${rankBadge(i)}
      <div class="bar-name" title="${esc(r.app)} → ${esc(r.remote)}">${esc(displayName(r.app))}</div>
      <div class="bar-track" aria-hidden="true"><div class="bar-fill" style="width:${pct}%"></div></div>
      <div class="bar-value" title="${esc(r.remote)}">${esc(r.remote)}</div>
      <div class="bar-value num-down">${fmtBytes(r.bytes)}</div>
      <div class="bar-value${pathClass}">${path}</div>
    </div>`;
  }).join(""));
}

/* ---------- domain history (page domains) ---------- */

let historyRequest = null;

async function loadDomainHistory() {
  historyRequest?.abort();
  const request = new AbortController();
  historyRequest = request;
  try {
    const report = await fetchJson("/api/history/report?stream=proxy-hosts&days=7", { signal: request.signal });
    if (historyRequest !== request || request.signal.aborted) return;
    lastDomainHistory = report;
  } catch (error) {
    if (request.signal.aborted) return;
    lastDomainHistory = { error: true };
  }
  if (activePage === "domains") renderDomainHistory(lastDomainHistory);
}

function renderDomainHistory(report) {
  const surface = setupCanvas($("domain-history-chart"), 150);
  if (!surface) return;
  const { ctx, w, h } = surface;
  const days = report?.days || [];
  const text = chartColor("--chart-text", "#64748b");
  const message = !report ? "正在载入域名历史…" : report.error ? "历史数据加载失败" :
    report.exists === false ? "历史数据不可用" : "近 7 天暂无域名历史";
  ctx.fillStyle = text;
  ctx.textAlign = "center";
  ctx.font = "12px Segoe UI";
  if (!days.length) {
    ctx.fillText(message, w / 2, h / 2, w - 20);
  } else {
    const maxV = Math.max(...days.map(totalBytes), 1);
    const groupWidth = (w - 20) / days.length;
    const barWidth = Math.min(64, groupWidth * 0.58);
    const down = chartColor("--down", "#2563eb");
    const up = chartColor("--up", "#0f766e");
    const baseline = h - 24;
    days.forEach((day, i) => {
      const height = totalBytes(day) / maxV * (h - 49);
      const center = 10 + groupWidth * (i + 0.5);
      const x = center - barWidth / 2;
      const downHeight = day.down / maxV * (h - 49);
      ctx.fillStyle = down;
      ctx.fillRect(x, baseline - downHeight, barWidth, downHeight);
      ctx.fillStyle = up;
      ctx.fillRect(x, baseline - height, barWidth, height - downHeight);
      ctx.fillStyle = text;
      ctx.font = "10px Segoe UI";
      ctx.fillText(day.date, center, h - 6, groupWidth - 2);
      ctx.fillText(fmtBytes(totalBytes(day)), center, baseline - height - 5, groupWidth - 2);
    });
  }
  renderBars("domain-history-top", (report?.top || []).slice(0, 8),
    { ...domainRank, label: (row) => row.label, key: (row) => row.label, empty: message });
}

/* ---------- quality page ---------- */

let qualityRequest = null;

async function loadQuality() {
  qualityRequest?.abort();
  const request = new AbortController();
  qualityRequest = request;
  try {
    const q = await fetchJson("/api/quality", { signal: request.signal });
    if (qualityRequest !== request || request.signal.aborted) return;
    $("quality-time").textContent = q.capturedAt ? "更新于 " + formatTimestamp(q.capturedAt) : "";
    if ($("quality-summary")) $("quality-summary").textContent = q.summary || "";
    const statusText = { Healthy: "正常", Degraded: "降级", Unavailable: "不可用" };
    const statusClass = { Healthy: "q-ok", Degraded: "q-warn", Unavailable: "q-bad" };
    const cards = (q.layers || []).map((layer) => `
      <div class="quality-card">
        <div class="quality-head">
          <span class="quality-title">${esc(layer.title)}</span>
          <span class="quality-status ${statusClass[layer.status] || ""}">${esc(statusText[layer.status] || layer.status)}</span>
        </div>
        <div class="quality-summary">${esc(layer.summary)}</div>
        <div class="quality-metrics">
          ${(layer.metrics || []).map((m) => `<div class="quality-metric"><span>${esc(m.label)}</span><b class="${m.isGood === false ? "q-bad" : m.isGood === true ? "q-ok" : ""}">${esc(m.value)}</b></div>`).join("")}
        </div>
      </div>`).join("");
    $("quality-body").innerHTML = cards || '<div class="empty">无法生成质量报告</div>';
    $("quality-notices").innerHTML = (q.notices || []).map((n) => `<li>${esc(n)}</li>`).join("") || "<li>暂无告警</li>";
  } catch {
    if (request.signal.aborted) return;
    $("quality-time").textContent = "";
    if ($("quality-summary")) $("quality-summary").textContent = "";
    $("quality-body").innerHTML = '<div class="empty">质量报告加载失败</div>';
    $("quality-notices").innerHTML = "<li>质量状态暂不可用</li>";
  }
}

/* ---------- app recent activity ---------- */

let appRecentRequest = null;
let recentApp = null;

async function loadAppRecent() {
  const top = appRanking()[0];
  const body = $("app-recent-body");
  const label = $("app-recent-label");
  appRecentRequest?.abort();
  if (!top?.name) {
    recentApp = null;
    if (label) label.textContent = "";
    body.innerHTML = emptyRow(6, lastOverview ? "暂无应用流量事件" : overviewMessage());
    return;
  }
  if (label) label.textContent = displayName(top.name);
  if (recentApp !== top.name) body.innerHTML = emptyRow(6, "正在载入最近事件…");
  recentApp = top.name;
  const request = new AbortController();
  appRecentRequest = request;
  try {
    const r = await fetchJson(`/api/drill/app?${new URLSearchParams({ name: top.name })}`, { signal: request.signal });
    if (appRecentRequest !== request || request.signal.aborted) return;
    body.innerHTML = (r.recent || []).slice(0, 30).map((e) => `<tr>
      <td>${esc(formatTimestamp(e.timestamp))}</td>
      <td>${esc(displayName(e.app))}</td>
      <td>${esc(e.host)}</td>
      <td class="rule-cell">${esc(e.rule || "—")}</td>
      <td class="num">${fmtBytes(e.down)}</td>
      <td class="num">${fmtBytes(e.up)}</td>
    </tr>`).join("") || emptyRow(6, "暂无最近事件");
  } catch {
    if (!request.signal.aborted) body.innerHTML = emptyRow(6, "最近事件加载失败");
  }
}

/* ---------- drill modal ---------- */

let drillRequest = null;

function drillTable(title, headers, rows) {
  return `<h3 class="drill-table-title">${title}</h3><div class="table-wrap"><table><thead><tr>${headers.map((name) => `<th scope="col">${name}</th>`).join("")}</tr></thead><tbody>${rows.join("") || emptyRow(headers.length, "暂无数据")}</tbody></table></div>`;
}

async function openDrill(kind, key) {
  if (!key || (kind !== "domain" && kind !== "app")) return;
  drillRequest?.abort();
  const request = new AbortController();
  drillRequest = request;
  showModal("drill", "drill-close");
  $("drill-title").textContent = kind === "domain" ? `域名分析 · ${key}` : `应用分析 · ${displayName(key)}`;
  $("drill-summary").textContent = "正在查询…";
  $("drill-tables").replaceChildren();
  try {
    const r = await fetchJson(`/api/drill/${kind}?${new URLSearchParams({ name: key })}`, { signal: request.signal });
    if (drillRequest !== request || request.signal.aborted) return;
    $("drill-summary").innerHTML = `
      <span>流量事件 <b>${number(r.count)}</b> 次</span>
      <span>下载 <b>${fmtBytes(r.down)}</b></span>
      <span>上传 <b>${fmtBytes(r.up)}</b></span>`;
    let entities;
    if (kind === "domain") {
      entities = drillTable("访问过该域名的应用", ["应用", "路径", "事件数", "下载", "上传", "最近访问"],
        (r.apps || []).map((a) => `<tr><td>${cellLink(displayName(a.app), a.app, "app")}</td><td class="rule-cell" title="${esc(a.appPath)}">${esc(a.appPath || "—")}</td><td class="num">${number(a.count)}</td><td class="num">${fmtBytes(a.down)}</td><td class="num">${fmtBytes(a.up)}</td><td>${esc(formatTimestamp(a.lastSeen))}</td></tr>`));
    } else {
      entities = drillTable("该应用访问过的域名", ["域名", "事件数", "下载", "上传", "最近访问"],
        (r.hosts || []).map((h) => `<tr><td>${cellLink(h.host, h.host, "domain")}</td><td class="num">${number(h.count)}</td><td class="num">${fmtBytes(h.down)}</td><td class="num">${fmtBytes(h.up)}</td><td>${esc(formatTimestamp(h.lastSeen))}</td></tr>`));
    }
    const events = drillTable("最近事件", ["时间", kind === "domain" ? "应用" : "域名", "规则", "下载", "上传"],
      (r.recent || []).map((event) => `<tr><td>${esc(formatTimestamp(event.timestamp))}</td><td>${esc(kind === "domain" ? displayName(event.app) : event.host)}</td><td class="rule-cell">${esc(event.rule || "—")}</td><td class="num">${fmtBytes(event.down)}</td><td class="num">${fmtBytes(event.up)}</td></tr>`));
    $("drill-tables").innerHTML = entities + events;
  } catch {
    if (!request.signal.aborted) $("drill-summary").textContent = "详情查询失败，请重新打开";
  }
}

/* ---------- csv export ---------- */

let exportFeedbackTimer;

function exportFeedback(message, error = false) {
  const status = $("export-feedback");
  if (!status) return;
  status.textContent = message;
  status.dataset.state = error ? "error" : "success";
  clearTimeout(exportFeedbackTimer);
  exportFeedbackTimer = setTimeout(() => { status.textContent = ""; }, 5500);
}

function downloadCsv(text, name) {
  const date = new Intl.DateTimeFormat("sv-SE", { dateStyle: "short" }).format(new Date());
  const url = URL.createObjectURL(new Blob(["\uFEFF", text], { type: "text/csv;charset=utf-8" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = `netscope-${name}-${date}.csv`;
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function exportDirectCsv() {
  const rows = directRows(lastData);
  if (!rows.length) { exportFeedback("暂无直连端点可导出", true); return; }
  const cell = (value) => {
    const text = String(value ?? "");
    const safe = /^[\s]*[=+@-]|^[\t\r\n]/.test(text) ? "'" + text : text;
    return '"' + safe.replaceAll('"', '""') + '"';
  };
  const lines = rows.map((row) => [row.app, row.remote, row.bytes, pathNames[row.path] || "未知"].map(cell).join(","));
  downloadCsv(["应用,远端,流量字节,路径", ...lines].join("\r\n"), "direct");
  exportFeedback("已导出直连端点 CSV");
}

async function exportHistoryCsv(button, stream) {
  button.disabled = true;
  try {
    const response = await fetch(`/api/history/csv?${new URLSearchParams({ stream, days: 7 })}`, { signal: AbortSignal.timeout(8000) });
    if (!response.ok || !response.headers.get("Content-Type")?.startsWith("text/csv")) throw new Error("History unavailable");
    const csv = await response.text();
    if (!csv.trim().includes("\n")) { exportFeedback("所选数据类型近 7 天暂无历史记录", true); return; }
    downloadCsv(csv, stream);
    exportFeedback("已导出近 7 天历史 CSV");
  } catch {
    exportFeedback("历史 CSV 导出失败，请检查数据质量", true);
  } finally {
    button.disabled = false;
  }
}

/* ---------- data refresh ---------- */

const RANGES = { today: { minutes: 1440, label: "今日" }, 15: { minutes: 15, label: "近 15 分钟" },
  60: { minutes: 60, label: "近 1 小时" }, 360: { minutes: 360, label: "近 6 小时" } };
let overviewRange = "today";
let overviewBucket = 0;
let activePage = "overview";
let overviewStatus = "loading";
let overviewRequest = null;
let liveRequest = null;

async function loadOverview(selectionChanged = false) {
  if (overviewRequest && !selectionChanged) return;
  overviewRequest?.abort();
  const request = new AbortController();
  overviewRequest = request;
  const range = RANGES[overviewRange];
  if (selectionChanged) {
    lastOverview = null;
    overviewStatus = "loading";
    $("trend-range-hint").textContent = range.label;
    renderOverviewPage();
  }
  try {
    const params = new URLSearchParams({ minutes: range.minutes });
    if (overviewBucket > 0) { params.set("bucket", overviewBucket); }
    const d = await fetchJson(`/api/overview?${params}`, { signal: request.signal });
    if (overviewRequest !== request) return;
    lastOverview = d;
    overviewStatus = "ready";
    const bucketLabel = d.bucketSeconds ? ` · 粒度 ${d.bucketSeconds >= 3600 ? `${d.bucketSeconds / 3600} 小时` : `${d.bucketSeconds / 60} 分钟`}` : "";
    $("trend-range-hint").textContent = range.label + bucketLabel;
  } catch {
    if (request.signal.aborted) return;
    overviewStatus = "error";
    $("trend-range-hint").textContent = `${range.label} · ${lastOverview ? "刷新失败，显示上次记录" : "加载失败"}`;
  } finally {
    if (overviewRequest === request) overviewRequest = null;
  }
  if (activePage === "overview") renderOverviewPage();
  if (activePage === "domains") renderDomains();
  if (activePage === "apps") { renderApps(); loadAppRecent(); }
}

async function refreshLive(replace = false) {
  if (liveRequest && !replace) return;
  liveRequest?.abort();
  const request = new AbortController();
  liveRequest = request;
  try {
    const d = await fetchJson("/api/live", { signal: request.signal });
    if (liveRequest !== request) return;
    lastData = d;
    liveStatus = d ? "ready" : "loading";
  } catch {
    if (request.signal.aborted) return;
    lastData = null;
    liveStatus = "error";
  } finally {
    if (liveRequest === request) liveRequest = null;
  }
  renderLiveData();
}

function renderLiveData() {
  renderStatus(lastData);
  if (activePage === "overview") renderOverviewCards(lastOverview, lastData);
  if (activePage === "apps") renderEtwApps(lastData);
  if (activePage === "routing") renderRouting(lastData);
  if (activePage === "live") { renderConnections(lastData); renderDirect(lastData); }
}

/* ---------- navigation ---------- */

function setPage(page) {
  if (page === activePage || !$(`page-${page}`)) return;
  if (activePage === "apps") appRecentRequest?.abort();
  if (activePage === "quality") qualityRequest?.abort();
  activePage = page;
  document.querySelectorAll(".nav-tab").forEach((tab) => {
    const current = tab.dataset.page === page;
    tab.classList.toggle("active", current);
    if (current) tab.setAttribute("aria-current", "page");
    else tab.removeAttribute("aria-current");
  });
  document.querySelectorAll(".page").forEach((p) => p.classList.toggle("active", p.id === `page-${page}`));
  if (page === "overview") renderOverviewPage();
  if (page === "domains") { renderDomains(); renderDomainHistory(lastDomainHistory); loadDomainHistory(); }
  if (page === "apps") { renderApps(); loadAppRecent(); }
  if (page === "routing") renderRouting(lastData);
  if (page === "live") { renderConnections(lastData); renderDirect(lastData); }
  if (page === "quality") loadQuality();
}

/* ---------- dialogs and settings ---------- */

let openDialog = null;
let dialogOpener = null;
let settingsRequest = null;
let savingSettings = false;
let currentSettings = null;

function showModal(id, focusTo) {
  if (openDialog?.id !== id) dialogOpener = document.activeElement;
  openDialog = $(id);
  openDialog.classList.remove("hidden");
  document.querySelectorAll(".skip-link, .sidebar, .workspace").forEach((el) => { el.inert = true; });
  $(focusTo).focus({ preventScroll: true });
}

function closeModal() {
  if (!openDialog || savingSettings) return;
  if (openDialog.id === "drill") drillRequest?.abort();
  if (openDialog.id === "modal") { settingsRequest?.abort(); $("cfg-secret").value = ""; }
  openDialog.classList.add("hidden");
  document.querySelectorAll(".skip-link, .sidebar, .workspace").forEach((el) => { el.inert = false; });
  openDialog = null;
  dialogOpener?.focus({ preventScroll: true });
  dialogOpener = null;
}

function settingsFeedback(message) {
  const feedback = $("cfg-error");
  if (!feedback) return;
  feedback.textContent = message;
  feedback.hidden = !message;
}

function setSettingsControls(loading) {
  ["cfg-controller", "cfg-port", "cfg-save", "cfg-secret", "cfg-clear-secret"].forEach((id) => {
    if ($(id)) $(id).disabled = loading;
  });
}

async function openSettings() {
  settingsRequest?.abort();
  const request = new AbortController();
  settingsRequest = request;
  currentSettings = null;
  $("cfg-controller").value = "";
  $("cfg-port").value = "";
  $("cfg-secret").value = "";
  $("cfg-cancel").disabled = false;
  if ($("cfg-clear-secret")) $("cfg-clear-secret").checked = false;
  setSettingsControls(true);
  settingsFeedback("正在读取连接设置…");
  showModal("modal", "cfg-cancel");
  try {
    const config = await fetchJson("/api/config", { signal: request.signal });
    if (settingsRequest !== request || request.signal.aborted) return;
    currentSettings = config;
    $("cfg-controller").value = config.controller;
    $("cfg-port").value = config.port;
    $("cfg-secret").placeholder = config.hasSecret ? "已保存密钥，留空则保留" : "如有密钥请填写";
    setSettingsControls(false);
    if ($("cfg-clear-secret")) $("cfg-clear-secret").disabled = !config.hasSecret;
    settingsFeedback("");
    if (document.activeElement === $("cfg-cancel")) $("cfg-controller").focus({ preventScroll: true });
  } catch {
    if (!request.signal.aborted) settingsFeedback("无法读取连接设置，请关闭后重试");
  }
}

function validController(value) {
  try {
    const url = new URL(value);
    return ["http:", "https:"].includes(url.protocol) && (/^127(?:\.\d{1,3}){3}$/.test(url.hostname) || url.hostname === "[::1]") &&
      !url.username && !url.password && url.href === url.origin + "/" && url.port !== "0";
  } catch { return false; }
}

async function saveSettings() {
  if (!currentSettings || savingSettings) return;
  const controller = $("cfg-controller").value.trim();
  const port = $("cfg-port").valueAsNumber;
  const secret = $("cfg-secret").value;
  const clear = $("cfg-clear-secret")?.checked;
  if (!validController(controller)) {
    settingsFeedback("请输入本机 HTTP 或 HTTPS 控制器地址，例如 http://127.0.0.1:9097 或 http://[::1]:9097。");
    $("cfg-controller").focus();
    return;
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    settingsFeedback("代理端口必须是 1 到 65535 的整数。");
    $("cfg-port").focus();
    return;
  }
  const config = { controller: new URL(controller).origin, port };
  if (clear || secret) config.secret = clear ? "" : secret;
  savingSettings = true;
  setSettingsControls(true);
  $("cfg-cancel").disabled = true;
  openDialog.querySelector("[role=dialog]").focus({ preventScroll: true });
  settingsFeedback("正在保存设置…");
  let saved = false;
  try {
    const response = await fetch("/api/config", { method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify(config), signal: AbortSignal.timeout(8000) });
    const result = await response.json();
    if (!response.ok || !result.ok) {
      settingsFeedback(result.error || "设置保存失败，请重试");
      return;
    }
    saved = true;
  } catch {
    settingsFeedback("设置提交未收到确认，请重新打开以核对是否已保存");
  } finally {
    savingSettings = false;
    setSettingsControls(false);
    $("cfg-cancel").disabled = false;
    if ($("cfg-clear-secret")) $("cfg-clear-secret").disabled = !currentSettings.hasSecret;
    $("cfg-secret").disabled = Boolean(clear);
  }
  if (!saved) return;
  closeModal();
  lastData = null;
  liveStatus = "loading";
  renderLiveData();
  refreshLive(true);
  if (activePage === "quality") loadQuality();
}

/* ---------- init ---------- */

function init() {
  document.querySelectorAll(".nav-tab").forEach((tab) => {
    tab.onclick = () => setPage(tab.dataset.page);
  });
  $("settings-btn").onclick = openSettings;
  $("open-settings").onclick = openSettings;
  $("cfg-cancel").onclick = closeModal;
  $("drill-close").onclick = closeModal;
  $("cfg-save").onclick = saveSettings;
  if ($("cfg-clear-secret")) $("cfg-clear-secret").onchange = (event) => { $("cfg-secret").disabled = event.target.checked; };
  $("export-csv-btn").onclick = exportDirectCsv;
  $("export-domain-csv").onclick = (event) => exportHistoryCsv(event.currentTarget, "proxy-hosts");
  $("export-all-csv").onclick = (event) => exportHistoryCsv(event.currentTarget, $("export-history-stream")?.value || "proxy-hosts");
  $("range-select").onchange = (event) => { overviewRange = event.target.value; loadOverview(true); };
  $("bucket-select").onchange = (event) => { overviewBucket = Number(event.target.value) || 0; loadOverview(true); };

  document.addEventListener("click", (event) => {
    if (event.target === openDialog) { closeModal(); return; }
    const target = event.target.closest("button[data-kind][data-key]");
    if (target) openDrill(target.dataset.kind, target.dataset.key);
  });
  document.addEventListener("keydown", (event) => {
    if (!openDialog) return;
    if (event.key === "Escape") { event.preventDefault(); closeModal(); return; }
    if (event.key === "Enter" && openDialog.id === "modal" && event.target.matches("input:not([type=checkbox])")) {
      event.preventDefault(); saveSettings(); return;
    }
    if (event.key !== "Tab") return;
    const focusable = Array.from(openDialog.querySelectorAll("button:not(:disabled), input:not(:disabled), [tabindex='0']"));
    if (!focusable.length) { event.preventDefault(); return; }
    const edge = event.shiftKey ? focusable[0] : focusable[focusable.length - 1];
    if (document.activeElement === edge || !focusable.includes(document.activeElement)) {
      event.preventDefault();
      (event.shiftKey ? focusable[focusable.length - 1] : focusable[0]).focus();
    }
  });

  let resizeTimer = null;
  window.addEventListener("resize", () => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => {
      if (activePage === "overview") { drawTrend(lastOverview, overviewMessage()); drawRatio(lastOverview); }
      if (activePage === "domains") renderDomainHistory(lastDomainHistory);
    }, 200);
  });

  renderOverviewPage();
  loadOverview();
  setInterval(() => loadOverview(), 10000);
  setInterval(() => refreshLive(), 2000);
  setInterval(() => { if (activePage === "quality") { loadQuality(); } }, 30000);
  refreshLive();
}

init();
