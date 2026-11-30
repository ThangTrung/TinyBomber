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

function uptime(seconds) {
  if (!Number.isFinite(seconds)) return "N/A";
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor(seconds / 60) % 60;
  const rest = Math.floor(seconds) % 60;
  return [hours, minutes, rest].map(value => String(value).padStart(2, "0")).join(":");
}

function populate(id, rows, columns, empty) {
  const body = element(id);
  if (!rows.length) {
    const cell = document.createElement("td");
    cell.colSpan = columns;
    cell.textContent = empty;
    const row = document.createElement("tr");
    row.append(cell);
    body.replaceChildren(row);
    return;
  }
  body.replaceChildren(...rows.map(({ values, state }) => {
    const row = document.createElement("tr");
    for (const value of values) row.insertCell().textContent = value;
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
    values: [room.id, room.members, room.alivePlayers], state: room.phase
  })), 4, !last?.rooms ? "Dữ liệu phòng chưa có" : query ? "Không tìm thấy phòng" : "Chưa có phòng");
}

function chart() {
  const canvas = element("traffic");
  const { width, height } = canvas.getBoundingClientRect();
  if (!width || !height) return;
  const dpr = window.devicePixelRatio || 1;
  canvas.width = width * dpr;
  canvas.height = height * dpr;
  const ctx = canvas.getContext("2d");
  ctx.scale(dpr, dpr);
  const left = 65, right = width - 20, top = 14, bottom = height - 28;
  const end = Date.now();
  const from = end - 60000;
  points = points.filter(point => point.time >= from);
  const max = Math.max(1024, ...points.flatMap(p => [p.rx ?? 0, p.tx ?? 0]));
  const scale = Math.pow(10, Math.floor(Math.log10(max / 1024))) * 1024;
  const ceiling = Math.ceil(max / scale) * scale;
  const x = time => left + Math.min(1, (time - from) / 60000) * (right - left);
  const y = value => bottom - value / ceiling * (bottom - top);
  ctx.font = "11px system-ui";
  ctx.fillStyle = "#506278";
  ctx.strokeStyle = "#dce5ee";
  for (let i = 0; i <= 4; i++) {
    const value = ceiling * i / 4;
    ctx.beginPath();
    ctx.moveTo(left, y(value)); ctx.lineTo(right, y(value)); ctx.stroke();
    ctx.fillText(number(value / 1024, 2), 14, y(value) + 4);
  }
  ctx.fillText("KiB/s", 14, height - 8);
  ctx.fillText("−60 s", left, height - 8);
  ctx.textAlign = "right";
  ctx.fillText("Hiện tại", right, height - 8);
  for (const [key, color] of [["rx", "#315bc9"], ["tx", "#0e7d76"]]) {
    ctx.strokeStyle = color;
    ctx.lineWidth = 2;
    ctx.beginPath();
    let previous = null;
    for (const p of points) {
      if (!Number.isFinite(p[key])) { previous = null; continue; }
      if (previous === null || p.time - previous > 3500) ctx.moveTo(x(p.time), y(p[key]));
      else ctx.lineTo(x(p.time), y(p[key]));
      previous = p.time;
    }
    ctx.stroke();
  }
}

function render(data) {
  last = data;
  const m = data?.metrics;
  const state = data?.state ?? "offline";
  element("status").dataset.state = state;
  set("status", labels[state]);
  set("uptime", "Uptime · " + uptime(data?.uptimeSeconds));
  const notice = element("notice");
  notice.hidden = !["partial", "stale", "offline"].includes(state);
  notice.textContent = {
    partial: "Số phòng và người chơi chỉ tính Worker có mẫu hiện hành. Xem bảng Worker để biết Worker nào thiếu mẫu.",
    stale: "Máy chủ chưa công bố snapshot mới trong 3 giây.",
    offline: "Dashboard chưa kết nối được với máy chủ."
  }[state] ?? "";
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
  const cpuBar = element("cpu-bar");
  cpuBar.hidden = !Number.isFinite(m?.cpuPercent);
  if (!cpuBar.hidden) cpuBar.value = m.cpuPercent;

  if (data && data.runId !== runId) {
    runId = data.runId;
    sampleUtc = undefined;
    points = [];
  }
  if (m && data.sampleUtc !== sampleUtc) {
    sampleUtc = data.sampleUtc;
    points.push({ time: Date.now(), rx: m.receiveBytesPerSecond, tx: m.sendBytesPerSecond });
  }
  chart();
  populate("worker-rows", (data?.workers ?? []).map(w => ({
    values: [w.id, number(w.rooms), number(w.members), metric(w.tickRate, "Hz")], state: w.state
  })), 5, "Dữ liệu Worker chưa có");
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

element("room-filter").addEventListener("input", renderRooms);
new ResizeObserver(chart).observe(element("traffic"));
poll();
