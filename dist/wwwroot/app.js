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
  return APP_ALIASES[n] || name;
}

/* ---------- canvas helper ---------- */

function setupCanvas(canvas, height) {
  const ratio = window.devicePixelRatio || 1;
  const w = canvas.clientWidth || canvas.parentElement.clientWidth || 600;
  canvas.width = w * ratio; canvas.height = height * ratio;
  canvas.style.height = height + "px";
  const ctx = canvas.getContext("2d");
  ctx.scale(ratio, ratio);
  ctx.clearRect(0, 0, w, height);
  return { ctx, w, h: height };
}

/* ---------- shared bar renderer ---------- */

function rankBadge(i) {
  const cls = i === 0 ? "top1" : i === 1 ? "top2" : i === 2 ? "top3" : "";
  return `<span class="rank-badge ${cls}">${i + 1}</span>`;
}

function renderBars(containerId, rows, opts) {
  const el = $(containerId);
  if (!el) return;
  const o = opts || {};
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map((r) => o.value ? o.value(r) : (r.down || 0) + (r.up || 0)), 1);
  el.innerHTML = rows.map((r, i) => {
    const total = o.value ? o.value(r) : (r.down || 0) + (r.up || 0);
    const pct = Math.max(2, (total / max) * 100);
    const key = o.key ? o.key(r) : (r.host || r.route || r.app);
    const label = o.label ? o.label(r) : key;
    const countCell = o.count ? `<div class="bar-count">${r.count != null ? r.count : ""}</div>` : "";
    const click = o.drill ? ` class="clickable bar-name" data-kind="${o.drill}" data-key="${esc(key)}" title="${esc(String(key))} · 点击查看详情"` : ' class="bar-name"';
    const color = o.color ? o.color(i) : undefined;
    const barStyle = color ? `background:${color}` : "";
    return `<div class="bar-row">
      ${rankBadge(i)}
      <div${click}>${esc(label)}</div>
      <div class="bar-track"><div class="bar-fill" style="width:${pct}%;${barStyle}"></div></div>
      <div class="bar-value">${o.display ? o.display(r) : fmtBytes(total)}</div>
      ${countCell}
    </div>`;
  }).join("");
  el.querySelectorAll(".clickable").forEach((node) => { node.onclick = () => openDrill(node.dataset.kind, node.dataset.key); });
}

function dualBars(containerId, rows, opts) {
  const el = $(containerId);
  if (!el) return;
  if (!rows || !rows.length) { el.innerHTML = '<div class="empty">等待数据…</div>'; return; }
  const max = Math.max(...rows.map((r) => (r.down || 0) + (r.up || 0)), 1);
  el.innerHTML = rows.map((r, i) => {
    const total = (r.down || 0) + (r.up || 0);
    const pct = Math.max(2, (total / max) * 100);
    const downShare = total > 0 ? ((r.down || 0) / total) * 100 : 0;
    const key = opts.key ? opts.key(r) : (r.host || r.route || r.app);
    const click = opts.drill ? ` class="clickable bar-name" data-kind="${opts.drill}" data-key="${esc(key)}" title="${esc(String(key))} · 点击查看详情"` : ' class="bar-name"';
    return `<div class="bar-row">
      ${rankBadge(i)}
      <div${click}>${esc(opts.label ? opts.label(r) : key)}</div>
      <div class="bar-track"><div class="bar-fill" style="width:${pct}%"><div class="bar-down" style="width:${downShare}%"></div><div class="bar-up"></div></div></div>
      <div class="bar-value num-down">${fmtBytes(r.down)}</div>
      <div class="bar-value num-up">${fmtBytes(r.up)}</div>
    </div>`;
  }).join("");
  el.querySelectorAll(".clickable").forEach((node) => { node.onclick = () => openDrill(opts.drill, node.dataset.key); });
}

/* ---------- live data ---------- */

let lastData = null;
let lastOverview = null;
let lastDomainHistory = null;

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

function renderOverviewCards(d) {
  $("today-conns").textContent = d.today.conns ?? "—";
  $("today-traffic").textContent = fmtBytes(d.today.traffic ?? 0);
  $("today-domains").textContent = d.today.domains ?? "—";
  $("today-apps").textContent = d.today.apps ?? "—";
  $("active-count").textContent = d.active ?? "—";
  $("conn-results").textContent = `${d.connsMatched ?? 0} / ${d.connsBlocked ?? 0} / ${d.connsFailed ?? 0}`;
  $("live-down").textContent = "↓ " + fmtSpeed(d.speedDown);
  $("live-up").textContent = "↑ " + fmtSpeed(d.speedUp);
}

/* ---------- trend chart with live tail ---------- */

const tail = { down: 0, up: 0 };
let lastSpeedDown = 0, lastSpeedUp = 0, lastTailTime = 0;

function drawTrendCore(rows, height) {
  const canvas = $("trend-chart");
  if (!canvas) return;
  const { ctx, w, h } = setupCanvas(canvas, height);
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
  for (const s of [{ key: "down", color: "#4f9cf9" }, { key: "up", color: "#34d399" }]) {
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
  rows.forEach((r, i) => { if (i % labelEvery === 0 || i === rows.length - 1) { ctx.fillText(r.label, x(i), h - 8); } });
  ctx.textAlign = "left";
}

function drawTrend(d, live) {
  if (live && lastSpeedDown && lastSpeedUp) {
    const now = Date.now() / 1000;
    const elapsed = lastTailTime > 0 ? Math.min(now - lastTailTime, 10) : 2;
    lastTailTime = now;
    tail.down += Math.max(0, live.speedDown) * elapsed;
    tail.up += Math.max(0, live.speedUp) * elapsed;
  }
  lastSpeedDown = live ? live.speedDown : lastSpeedDown;
  lastSpeedUp = live ? live.speedUp : lastSpeedUp;
  const rows = (d.trend || []).slice();
  if (tail.down + tail.up > 0 && rows.length > 0) {
    rows[rows.length - 1] = { label: "现在", down: rows[rows.length - 1].down + tail.down, up: rows[rows.length - 1].up + tail.up };
  } else if (tail.down + tail.up > 0) {
    rows.push({ label: "现在", down: tail.down, up: tail.up });
  }
  drawTrendCore(rows, 260);
}

/* ---------- ratio ring ---------- */

function drawRatio(d) {
  const canvas = $("ratio-chart");
  if (!canvas) return;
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
  const legend = $("ratio-legend");
  if (legend) {
    legend.innerHTML = data.map((seg) =>
      `<span class="legend-item"><span class="legend-dot" style="background:${seg.color}"></span>${seg.name} · ${fmtBytes(seg.bytes)}</span>`).join("");
  }
}

/* ---------- per-page renderers ---------- */

function renderPages(d, o) {
  // overview
  renderOverviewCards(o || {});
  drawTrend(o, d);
  drawRatio(o);
  renderBars("host-list", (o && o.domains) || [], { drill: "domain", count: true, label: (r) => r.name, key: (r) => r.name, display: (r) => fmtBytes((r.down || 0) + (r.up || 0)) });
  renderBars("app-list", (o && o.apps) || [], { drill: "app", count: false, label: (r) => displayName(r.name), key: (r) => r.name, display: (r) => fmtBytes(r.down + r.up) });

  // domains page: count rank + traffic rank
  const domains = (o && o.domains) || [];
  const byCount = [...domains].sort((a, b) => (b.count || 0) - (a.count || 0)).slice(0, 12);
  const byTraffic = [...domains].sort((a, b) => ((b.down || 0) + (b.up || 0)) - ((a.down || 0) + (a.up || 0))).slice(0, 12);
  renderBars("domain-count-list", byCount, { drill: "domain", label: (r) => r.name, key: (r) => r.name, display: (r) => `${r.count || 0} 次` });
  dualBars("domain-traffic-list", byTraffic, { drill: "domain", label: (r) => r.name, key: (r) => r.name });

  // apps page
  const apps = (o && o.apps) || [];
  renderBars("apps-rank-list", [...apps].sort((a, b) => (b.down || 0) - (a.down || 0)).slice(0, 15),
    { drill: "app", label: (r) => displayName(r.name), key: (r) => r.name, display: (r) => fmtBytes(r.down + r.up) });
  renderBars("app-etw-list", (d.apps || []).filter((a) => a.bytes > 0).slice(0, 12),
    { label: (r) => displayName(r.app), key: (r) => r.app, display: (r) => fmtBytes(r.bytes) });

  // routing page
  renderBars("route-dist-list", (d.routes || []).slice(0, 10),
    { label: (r) => r.route, key: (r) => r.route, display: (r) => `${r.count || 0} 次` });
  renderBars("rule-list", (d.rules || []).slice(0, 12), { label: (r) => r.label, key: (r) => r.label, display: (r) => fmtBytes(r.down + r.up), count: true });

  // live connections page
  renderConnections(d);

  // unmatched (page routing)
  const unmatched = (d.connections || []).filter((r) => !r.rule);
  const um = $("unmatched-body");
  if (um) {
    um.innerHTML = unmatched.length
      ? unmatched.map((r) => `<tr><td>${esc(r.host)}</td><td>${esc(displayName(r.app))}</td><td><span class="route-chip route-${esc(r.route)}">${esc(r.route)}</span></td><td class="num">${fmtBytes(r.down)}</td><td class="num">${fmtBytes(r.up)}</td></tr>`).join("")
      : '<tr><td colspan="5" class="empty">所有活动连接都有规则标签（DIRECT 兜底规则）</td></tr>';
  }

  // direct endpoints
  renderDirect(d);
}

function renderConnections(d) {
  const body = $("conn-body");
  if (!body) return;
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

function renderDirect(d) {
  const el = $("direct-list");
  if (!el) return;
  const rows = (d.direct || []).filter((r) => r.bytes > 0);
  if (!rows.length) { el.innerHTML = '<div class="empty">暂无直连端点 · 经过代理的流量不计入此表（由代理层统计）</div>'; return; }
  const max = Math.max(...rows.map((r) => r.bytes), 1);
  const pathByNumber = { 0: "直连", 1: "疑似代理", 2: "未知" };
  el.innerHTML = rows.map((r, i) => {
    const pct = Math.max(2, (r.bytes / max) * 100);
    const path = pathByNumber[r.path] || "未知";
    const pathClass = r.path === 1 ? " path-proxy" : "";
    return `<div class="bar-row">
      ${rankBadge(i)}
      <div class="bar-name" title="${esc(r.app)} → ${esc(r.remote)}">${esc(displayName(r.app))}</div>
      <div class="bar-track"><div class="bar-fill" style="width:${pct}%;background:linear-gradient(90deg,#3a2f1a,rgba(245,165,36,0.8))"></div></div>
      <div class="bar-value">${esc(r.remote)}</div>
      <div class="bar-value num-down">${fmtBytes(r.bytes)}</div>
      <div class="bar-value${pathClass}">${path}</div>
    </div>`;
  }).join("");
}

/* ---------- domain history (page domains) ---------- */

async function loadDomainHistory() {
  try {
    const r = await (await fetch("/api/history/report?stream=proxy-hosts&days=7")).json();
    lastDomainHistory = r;
    const canvas = $("domain-history-chart");
    if (!canvas) return;
    const { ctx, w, h } = setupCanvas(canvas, 150);
    const days = (r.days || []).filter((x) => x.down + x.up > 0);
    if (!days.length) {
      ctx.fillStyle = "#8b93a7"; ctx.font = "12px Segoe UI";
      ctx.fillText("近 7 天暂无数据 · 仪表盘持续运行后自动累积", 8, 20);
      return;
    }
    const maxV = Math.max(...days.map((x) => x.down + x.up), 1);
    const gap = 12, bw = Math.max(14, (w - gap * (days.length + 1)) / days.length);
    days.forEach((d, i) => {
      const total = d.down + d.up;
      const bh = Math.max(2, (total / maxV) * (h - 34));
      const x = gap + i * (bw + gap);
      const downH = total > 0 ? bh * (d.down / total) : 0;
      ctx.fillStyle = "#4f9cf9"; ctx.fillRect(x, h - 22 - downH, bw, downH);
      ctx.fillStyle = "#34d399"; ctx.fillRect(x, h - 22 - bh, bw, bh - downH);
      ctx.fillStyle = "#8b93a7"; ctx.font = "10px Segoe UI"; ctx.textAlign = "center";
      ctx.fillText(d.date, x + bw / 2, h - 8);
      ctx.fillText(fmtBytes(total), x + bw / 2, h - 28 - bh);
      ctx.textAlign = "left";
    });
    renderBars("domain-history-top", (r.top || []).slice(0, 8),
      { label: (x) => x.label, key: (x) => x.label, display: (x) => fmtBytes(x.down + x.up) });
  } catch {}
}

/* ---------- quality page ---------- */

async function loadQuality() {
  try {
    const q = await (await fetch("/api/quality")).json();
    $("quality-time").textContent = "更新于 " + new Date(q.capturedAt).toLocaleTimeString();
    const statusText = { Healthy: "正常", Degraded: "降级", Unavailable: "不可用" };
    const statusClass = { Healthy: "q-ok", Degraded: "q-warn", Unavailable: "q-bad" };
    const cards = (q.layers || []).map((layer) => `
      <div class="quality-card">
        <div class="quality-head">
          <span class="quality-title">${esc(layer.title)}</span>
          <span class="quality-status ${statusClass[layer.status] || ""}">${statusText[layer.status] || layer.status}</span>
        </div>
        <div class="quality-summary">${esc(layer.summary)}</div>
        <div class="quality-metrics">
          ${(layer.metrics || []).map((m) => `<div class="quality-metric"><span>${esc(m.label)}</span><b class="${m.isGood === false ? "q-bad" : m.isGood === true ? "q-ok" : ""}">${esc(m.value)}</b></div>`).join("")}
        </div>
      </div>`).join("");
    $("quality-body").innerHTML = cards || '<div class="empty">无法生成质量报告</div>';
    $("quality-notices").innerHTML = (q.notices || []).map((n) => `<li>${esc(n)}</li>`).join("");
  } catch {
    $("quality-body").innerHTML = '<div class="empty">质量报告加载失败</div>';
  }
}

/* ---------- app recent activity ---------- */

async function loadAppRecent() {
  try {
    const top = lastOverview && lastOverview.apps ? [...lastOverview.apps].sort((a, b) => (b.down || 0) - (a.down || 0))[0] : null;
    if (!top) { $("app-recent-body").innerHTML = '<tr><td colspan="6" class="empty">暂无从排行应用获取最近事件</td></tr>'; return; }
    const r = await (await fetch(`/api/drill/app?name=${encodeURIComponent(top.name)}`)).json();
    const body = $("app-recent-body");
    body.innerHTML = (r.recent || []).slice(0, 30).map((e) => `<tr>
      <td>${esc((e.timestamp || "").replace("T", " ").slice(5, 19))}</td>
      <td>${esc(displayName(e.app))}</td>
      <td>${esc(e.host)}</td>
      <td class="rule-cell">${esc(e.rule || "—")}</td>
      <td class="num">${fmtBytes(e.down)}</td>
      <td class="num">${fmtBytes(e.up)}</td>
    </tr>`).join("") || '<tr><td colspan="6" class="empty">暂无最近事件</td></tr>';
  } catch {}
}

/* ---------- drill modal ---------- */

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
      tables.push(`<div class="drill-table-title">最近事件</div><table><thead><tr><th>时间</th><th>应用</th><th>规则</th><th class="num">下载</th><th class="num">上传</th></tr></thead><tbody>${
        (r.recent || []).map((e) => `<tr><td>${esc((e.timestamp || "").replace("T", " ").slice(5, 19))}</td><td>${esc(displayName(e.app))}</td><td class="rule-cell">${esc(e.rule || "—")}</td><td class="num">${fmtBytes(e.down)}</td><td class="num">${fmtBytes(e.up)}</td></tr>`).join("") || '<tr><td colspan="5" class="empty">暂无数据</td></tr>'}</tbody></table>`);
    } else {
      tables.push(`<div class="drill-table-title">该应用访问过的域名</div><table><thead><tr><th>域名</th><th>路径</th><th class="num">次数</th><th class="num">下载</th><th class="num">上传</th><th>最近访问</th></tr></thead><tbody>${
        (r.hosts || []).map((h) => `<tr class="clickable" data-cell="host" data-key="${esc(h.host)}"><td>${esc(h.host)}</td><td class="rule-cell">${esc(h.appPath || "—")}</td><td class="num">${h.count}</td><td class="num">${fmtBytes(h.down)}</td><td class="num">${fmtBytes(h.up)}</td><td>${esc(h.lastSeen || "")}</td></tr>`).join("") || '<tr><td colspan="6" class="empty">暂无数据</td></tr>'}</tbody></table>`);
      tables.push(`<div class="drill-table-title">最近事件</div><table><thead><tr><th>时间</th><th>域名</th><th>规则</th><th class="num">下载</th><th class="num">上传</th></tr></thead><tbody>${
        (r.recent || []).map((e) => `<tr><td>${esc((e.timestamp || "").replace("T", " ").slice(5, 19))}</td><td>${esc(e.host)}</td><td class="rule-cell">${esc(e.rule || "—")}</td><td class="num">${fmtBytes(e.down)}</td><td class="num">${fmtBytes(e.up)}</td></tr>`).join("") || '<tr><td colspan="5" class="empty">暂无数据</td></tr>'}</tbody></table>`);
    }
    $("drill-tables").innerHTML = tables.join("");
    $("drill-tables").querySelectorAll(".clickable").forEach((node) => {
      node.onclick = () => openDrill(node.dataset.cell === "app" ? "app" : "domain", node.dataset.key);
    });
  } catch {
    $("drill-summary").textContent = "查询失败";
  }
}

/* ---------- csv export ---------- */

function exportCsv() {
  const stream = "proxy-hosts";
  const a = document.createElement("a");
  a.href = `/api/history/csv?stream=${stream}&days=7`;
  a.download = `netscope-${stream}-${new Date().toISOString().slice(0, 10)}.csv`;
  document.body.appendChild(a); a.click(); a.remove();
}

/* ---------- overview fetch ---------- */

const RANGE_MINUTES = { today: 1440, 15: 15, 60: 60, 360: 360 };
let overviewRange = "today";
let overviewBucket = 0;
let activePage = "overview";

async function loadOverview() {
  try {
    const minutes = RANGE_MINUTES[overviewRange] || 1440;
    const params = new URLSearchParams({ minutes });
    if (overviewBucket > 0) { params.set("bucket", overviewBucket); }
    const d = await (await fetch(`/api/overview?${params}`)).json();
    lastOverview = d;
    tail.down = 0; tail.up = 0;
    renderPages(lastData, d);
    const bucketLabel = d.bucketSeconds ? ` · 粒度 ${d.bucketSeconds >= 3600 ? `${d.bucketSeconds / 3600} 小时` : `${d.bucketSeconds / 60} 分钟`}` : "";
    const hints = { today: "今日", 15: "近 15 分钟", 60: "近 1 小时", 360: "近 6 小时" };
    const hint = $("trend-range-hint");
    if (hint) { hint.textContent = (hints[overviewRange] || "今日") + bucketLabel; }
  } catch {}
}

/* ---------- app recent refresh ---------- */

async function refreshLive() {
  try {
    const d = await (await fetch("/api/live")).json();
    lastData = d;
    renderStatus(d);
    if (lastOverview) { renderPages(d, lastOverview); }
    if (activePage === "apps") { loadAppRecent(); }
  } catch {
    const chip = $("state-chip").querySelector(".dot");
    chip.className = "dot bad";
    $("state-text").textContent = "服务未响应";
  }
}

/* ---------- navigation ---------- */

function setPage(page) {
  activePage = page;
  document.querySelectorAll(".nav-tab").forEach((t) => t.classList.toggle("active", t.dataset.page === page));
  document.querySelectorAll(".page").forEach((p) => p.classList.toggle("active", p.id === `page-${page}`));
  if (page === "domains") { loadDomainHistory(); }
  if (page === "apps") { loadAppRecent(); }
  if (page === "quality") { loadQuality(); }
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

  // navigation
  document.querySelectorAll(".nav-tab").forEach((tab) => {
    tab.onclick = () => setPage(tab.dataset.page);
  });

  // controls
  $("settings-btn").onclick = () => $("modal").classList.remove("hidden");
  $("open-settings").onclick = () => $("modal").classList.remove("hidden");
  $("cfg-cancel").onclick = () => $("modal").classList.add("hidden");
  $("drill-close").onclick = () => $("drill").classList.add("hidden");
  $("refresh-btn") && ($("refresh-btn").onclick = () => { loadOverview(); refreshLive(); });
  $("export-csv-btn").onclick = exportCsv;
  $("export-domain-csv").onclick = exportCsv;
  $("export-all-csv").onclick = exportCsv;
  $("range-select").onchange = () => { overviewRange = $("range-select").value; loadOverview(); };
  $("bucket-select").onchange = () => { overviewBucket = Number($("bucket-select").value) || 0; loadOverview(); };

  $("cfg-save").onclick = async () => {
    const config = {
      controller: $("cfg-controller").value.trim(),
      secret: $("cfg-secret").value,
      port: Number($("cfg-port").value) || 7897,
    };
    localStorage.setItem("flowledger-config", JSON.stringify(config));
    await fetch("/api/config", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(config) });
    $("modal").classList.add("hidden");
    loadQuality();
  };

  // resize redraw
  let resizeTimer = null;
  window.addEventListener("resize", () => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => {
      if (lastOverview) { drawTrend(lastOverview, lastData); drawRatio(lastOverview); }
      if (lastDomainHistory) { loadDomainHistory(); }
    }, 200);
  });

  loadOverview();
  setInterval(loadOverview, 10000);
  setInterval(refreshLive, 2000);
  setInterval(() => { if (activePage === "quality") { loadQuality(); } }, 30000);
  refreshLive();
}

init();