"use strict";

const element = id => document.getElementById(id);
const labels = {
  starting: "Đang khởi động", running: "Đang chạy", partial: "Thiếu mẫu Worker",
  stale: "Dữ liệu cũ", offline: "Mất kết nối",
  Waiting: "Chờ", Playing: "Đang chơi", Finished: "Đã kết thúc"
};
const number = (value, digits = 0) => Number.isFinite(value)
  ? value.toLocaleString("vi-VN", { maximumFractionDigits: digits }) : "N/A";
const metric = (value, unit, digits = 1) => Number.isFinite(value) ? number(value, digits) + " " + unit : "N/A";
const rate = value => metric(value / 1024, "KiB/s");
const set = (id, value) => { element(id).textContent = value; };

let rooms = [];
let last = null;
let runId;
let sampleUtc;
let points = [];
let hoverIndex = -1;
let chartGeom = null;

function cssVar(name) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

function uptime(seconds) {
  if (!Number.isFinite(seconds)) return "N/A";
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor(seconds / 60) % 60;
  const rest = Math.floor(seconds) % 60;
  return [hours, minutes, rest].map(value => String(value).padStart(2, "0")).join(":");
}

function formatTime(ms) {
  const d = new Date(ms);
  return [d.getHours(), d.getMinutes(), d.getSeconds()]
    .map(v => String(v).padStart(2, "0")).join(":");
}

function setAlert(id, level) {
  const el = element(id);
  if (!el) return;
  if (level) el.dataset.alert = level;
  else delete el.dataset.alert;
}

function applyTheme(theme) {
  document.documentElement.dataset.theme = theme;
  const btn = element("theme-toggle");
  const label = element("theme-label");
  if (btn) btn.setAttribute("aria-pressed", String(theme === "dark"));
  if (label) label.textContent = theme === "dark" ? "Sáng" : "Tối";
  try { localStorage.setItem("tb-monitor-theme", theme); } catch (_) {}
  chart();
}

function initTheme() {
  const current = document.documentElement.dataset.theme === "dark" ? "dark" : "light";
  applyTheme(current);
  element("theme-toggle").addEventListener("click", () => {
    const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
    applyTheme(next);
  });
}

function populate(id, rows, columns, empty) {
  const body = element(id);
  if (!rows.length) {
    const cell = document.createElement("td");
    cell.colSpan = columns;
    cell.className = "empty-cell";
    cell.textContent = empty;
    const row = document.createElement("tr");
    row.append(cell);
    body.replaceChildren(row);
    return;
  }
  body.replaceChildren(...rows.map(({ cells, state, rowClass }) => {
    const row = document.createElement("tr");
    if (rowClass) row.className = rowClass;
    for (const c of cells) {
      const td = row.insertCell();
      td.textContent = c.text;
      if (c.cls) td.className = c.cls;
    }
    const tag = document.createElement("span");
    tag.className = "pill";
    tag.dataset.state = state;
    tag.textContent = labels[state] ?? state;
    row.insertCell().append(tag);
    return row;
  }));
}

function renderRooms() {
  const query = element("room-filter").value.trim();
  const filtered = rooms.filter(room => String(room.id).includes(query));
  populate("room-rows", filtered.map(room => ({
    cells: [
      { text: "#" + room.id, cls: "mono" },
      { text: number(room.members), cls: "num" },
      { text: number(room.alivePlayers), cls: "num" }
    ],
    state: room.phase
  })), 4, !last?.rooms ? "Dữ liệu phòng chưa có" : query ? "Không tìm thấy phòng" : "Chưa có phòng");
}

function updateTooltip() {
  const tip = element("chart-tooltip");
  if (hoverIndex < 0 || hoverIndex >= points.length || !chartGeom) {
    tip.hidden = true;
    return;
  }
  const p = points[hoverIndex];
  const px = chartGeom.x(p.time);
  set("tooltip-time", formatTime(p.time));
  set("tooltip-rx", rate(p.rx ?? NaN));
  set("tooltip-tx", rate(p.tx ?? NaN));
  tip.hidden = false;
  const wrapWidth = tip.parentElement.clientWidth;
  const tipWidth = tip.offsetWidth || 160;
  const leftPos = px + 16 + tipWidth > wrapWidth - 12 ? px - tipWidth - 12 : px + 16;
  tip.style.left = Math.max(8, leftPos) + "px";
}

function chart() {
  const canvas = element("traffic");
  const { width, height } = canvas.getBoundingClientRect();
  if (!width || !height) return;
  const dpr = window.devicePixelRatio || 1;
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  const ctx = canvas.getContext("2d");
  ctx.scale(dpr, dpr);

  const left = 58, right = width - 14, top = 12, bottom = height - 24;
  const end = Date.now();
  const from = end - 60000;
  points = points.filter(point => point.time >= from);
  if (hoverIndex >= points.length) hoverIndex = -1;

  const max = Math.max(1024, ...points.flatMap(p => [p.rx ?? 0, p.tx ?? 0]));
  const scale = Math.pow(10, Math.floor(Math.log10(max / 1024))) * 1024;
  const ceiling = Math.ceil(max / scale) * scale;
  const x = time => left + Math.max(0, Math.min(1, (time - from) / 60000)) * (right - left);
  const y = value => bottom - (value / ceiling) * (bottom - top);
  chartGeom = { left, right, top, bottom, x, y };

  const muted = cssVar("--text-muted") || "#71717a";
  const grid = cssVar("--grid") || "#e4e4e7";
  const rxColor = cssVar("--rx") || "#2563eb";
  const rxFill = cssVar("--rx-fill") || "rgba(37,99,235,0.1)";
  const txColor = cssVar("--tx") || "#0d9488";
  const txFill = cssVar("--tx-fill") || "rgba(13,148,136,0.1)";
  const crosshair = cssVar("--crosshair") || "#a1a1aa";
  const surface = cssVar("--surface") || "#ffffff";

  ctx.font = '11px "JetBrains Mono", ui-monospace, monospace';
  ctx.fillStyle = muted;
  ctx.strokeStyle = grid;
  ctx.lineWidth = 1;

  for (let i = 0; i <= 4; i++) {
    const value = (ceiling * i) / 4;
    const py = Math.round(y(value)) + 0.5;
    ctx.beginPath();
    ctx.moveTo(left, py);
    ctx.lineTo(right, py);
    ctx.stroke();
    ctx.textAlign = "right";
    ctx.fillText(number(value / 1024, 1), left - 8, py + 3.5);
  }

  ctx.textAlign = "left";
  ctx.fillText("KiB/s", 6, height - 6);
  ctx.fillText("-60s", left, height - 6);
  ctx.textAlign = "center";
  ctx.fillText("-30s", left + (right - left) / 2, height - 6);
  ctx.textAlign = "right";
  ctx.fillText("Hiện tại", right, height - 6);

  const series = [
    ["rx", rxColor, rxFill],
    ["tx", txColor, txFill]
  ];

  for (const [key, color, fill] of series) {
    // Draw segmented area + crisp line (breaking on > 3.5s gaps)
    let seg = [];
    const flush = () => {
      if (!seg.length) return;
      if (seg.length > 1) {
        ctx.beginPath();
        ctx.moveTo(seg[0][0], bottom);
        for (const [sx, sy] of seg) ctx.lineTo(sx, sy);
        ctx.lineTo(seg[seg.length - 1][0], bottom);
        ctx.closePath();
        ctx.fillStyle = fill;
        ctx.fill();
      }
      ctx.beginPath();
      seg.forEach(([sx, sy], idx) => (idx === 0 ? ctx.moveTo(sx, sy) : ctx.lineTo(sx, sy)));
      ctx.strokeStyle = color;
      ctx.lineWidth = 1.75;
      ctx.lineJoin = "round";
      ctx.stroke();
      seg = [];
    };

    let prevTime = null;
    for (const p of points) {
      if (!Number.isFinite(p[key])) { flush(); prevTime = null; continue; }
      if (prevTime !== null && p.time - prevTime > 3500) flush();
      seg.push([x(p.time), y(p[key])]);
      prevTime = p.time;
    }
    flush();
  }

  if (hoverIndex >= 0 && hoverIndex < points.length) {
    const p = points[hoverIndex];
    const hx = Math.round(x(p.time)) + 0.5;
    ctx.save();
    ctx.strokeStyle = crosshair;
    ctx.lineWidth = 1;
    ctx.setLineDash([3, 3]);
    ctx.beginPath();
    ctx.moveTo(hx, top);
    ctx.lineTo(hx, bottom);
    ctx.stroke();
    ctx.restore();

    for (const [key, color] of [["rx", rxColor], ["tx", txColor]]) {
      if (!Number.isFinite(p[key])) continue;
      ctx.beginPath();
      ctx.arc(x(p.time), y(p[key]), 4, 0, Math.PI * 2);
      ctx.fillStyle = color;
      ctx.fill();
      ctx.lineWidth = 2;
      ctx.strokeStyle = surface;
      ctx.stroke();
    }
  }
  updateTooltip();
}

function handleChartMove(event) {
  if (!points.length || !chartGeom) return;
  const rect = element("traffic").getBoundingClientRect();
  const mx = event.clientX - rect.left;
  if (mx < chartGeom.left || mx > chartGeom.right) {
    if (hoverIndex !== -1) { hoverIndex = -1; chart(); }
    return;
  }
  let best = -1;
  let bestDist = Infinity;
  for (let i = 0; i < points.length; i++) {
    const dist = Math.abs(chartGeom.x(points[i].time) - mx);
    if (dist < bestDist) { bestDist = dist; best = i; }
  }
  if (best !== hoverIndex) {
    hoverIndex = best;
    chart();
  } else {
    updateTooltip();
  }
}

function render(data) {
  last = data;
  const m = data?.metrics;
  const state = data?.state ?? "offline";
  element("status").dataset.state = state;
  set("status", labels[state] ?? state);
  set("uptime", "Uptime " + uptime(data?.uptimeSeconds));

  // Alert notice
  const workers = data?.workers ?? [];
  const lowWorkers = workers.filter(w => Number.isFinite(w.tickRate) && w.tickRate < 28);
  const notice = element("notice");
  let noticeMsg = {
    partial: "Một số Worker thiếu mẫu hiện hành. Số phòng và người chơi chỉ tính từ Worker còn hoạt động.",
    stale: "Máy chủ chưa công bố snapshot mới trong 3 giây gần nhất.",
    offline: "Dashboard mất kết nối với máy chủ GameServer."
  }[state] ?? "";
  let severity = state === "offline" ? "error" : "warn";
  if (!noticeMsg && lowWorkers.length) {
    noticeMsg = `Cảnh báo hiệu năng: ${lowWorkers.length} Worker có tick rate dưới 28 Hz.`;
  }
  notice.hidden = !noticeMsg;
  if (noticeMsg) {
    notice.dataset.severity = severity;
    set("notice-text", noticeMsg);
  }

  // KPI values
  set("connections", number(m?.connectedClients) + " / " + number(data?.maxConnections));
  set("rooms-total", number(m?.roomCount));
  set("playing", number(m?.playingRooms) + " đang diễn ra");
  set("players", number(m?.activePlayers));
  set("alive", number(m?.alivePlayers) + " còn sống");
  set("ping", metric(m?.pingMs, "ms"));
  set("tick", metric(m?.tickRate, "Hz"));
  set("rx", rate(m?.receiveBytesPerSecond ?? NaN));
  set("tx", rate(m?.sendBytesPerSecond ?? NaN));
  set("cpu", metric(m?.cpuPercent, "%"));
  set("ram", metric(m?.workingSetBytes / 1048576, "MiB"));

  // Semantic threshold highlights (neutral by default)
  const connRatio = Number.isFinite(m?.connectedClients) && Number.isFinite(data?.maxConnections) && data.maxConnections > 0
    ? m.connectedClients / data.maxConnections : 0;
  setAlert("card-connections", connRatio >= 0.95 ? "error" : connRatio >= 0.85 ? "warn" : "");
  setAlert("card-ping", Number.isFinite(m?.pingMs) ? (m.pingMs >= 200 ? "error" : m.pingMs >= 100 ? "warn" : "") : "");
  setAlert("card-tick", Number.isFinite(m?.tickRate) ? (m.tickRate < 20 ? "error" : m.tickRate < 28 ? "warn" : "") : "");
  setAlert("res-cpu", Number.isFinite(m?.cpuPercent) ? (m.cpuPercent >= 90 ? "error" : m.cpuPercent >= 80 ? "warn" : "") : "");

  const cpuBar = element("cpu-bar");
  const cpuFill = element("cpu-fill");
  const hasCpu = Number.isFinite(m?.cpuPercent);
  cpuBar.hidden = !hasCpu;
  if (hasCpu) {
    const clamped = Math.max(0, Math.min(100, m.cpuPercent));
    cpuBar.value = clamped;
    cpuFill.style.width = clamped.toFixed(1) + "%";
  } else {
    cpuFill.style.width = "0%";
  }

  if (data && data.runId !== runId) {
    runId = data.runId;
    sampleUtc = undefined;
    points = [];
    hoverIndex = -1;
  }
  if (m && data.sampleUtc !== sampleUtc) {
    sampleUtc = data.sampleUtc;
    points.push({ time: Date.now(), rx: m.receiveBytesPerSecond, tx: m.sendBytesPerSecond });
    set("sample-meta", "Mẫu cuối " + formatTime(Date.now()));
  }
  chart();

  set("worker-count", String(workers.length));
  populate("worker-rows", workers.map(w => {
    const tickBad = Number.isFinite(w.tickRate) && w.tickRate < 28;
    const tickCrit = Number.isFinite(w.tickRate) && w.tickRate < 20;
    const stale = w.state === "stale";
    return {
      cells: [
        { text: "#" + w.id, cls: "mono" },
        { text: number(w.rooms), cls: "num" },
        { text: number(w.members), cls: "num" },
        { text: metric(w.tickRate, "Hz"), cls: "num" + (tickCrit ? " val-error" : tickBad ? " val-warn" : "") }
      ],
      state: w.state,
      rowClass: stale || tickCrit ? "row-error" : tickBad ? "row-warn" : ""
    };
  }), 5, "Dữ liệu Worker chưa có");

  rooms = [...(data?.rooms ?? [])].sort((a, b) => a.id - b.id);
  renderRooms();
}

async function poll() {
  try {
    const response = await fetch("/api/monitor", { cache: "no-store", signal: AbortSignal.timeout(2500) });
    if (!response.ok) throw new Error(String(response.status));
    render(await response.json());
  } catch {
    render(null);
  } finally {
    setTimeout(poll, 1000);
  }
}

initTheme();
element("room-filter").addEventListener("input", renderRooms);
const trafficCanvas = element("traffic");
trafficCanvas.addEventListener("mousemove", handleChartMove);
trafficCanvas.addEventListener("mouseleave", () => {
  if (hoverIndex !== -1) { hoverIndex = -1; chart(); }
});
new ResizeObserver(chart).observe(trafficCanvas);
poll();
