"use strict";

// ---------- host bridge ----------
const host = window.chrome && window.chrome.webview;
const demo = !host || location.search.includes("demo");
const pending = new Map();
let nextId = 1;

function send(msg) { if (host) host.postMessage(msg); }

function load(start, end, purpose, snapshot) {
  const id = nextId++;
  if (demo) return Promise.resolve(demoData(start, end));
  return new Promise((resolve, reject) => {
    const timeout = setTimeout(() => {
      pending.delete(id);
      reject(new Error("Calendar refresh timed out."));
    }, 60000);
    pending.set(id, {
      snapshot,
      resolve: (data) => { clearTimeout(timeout); resolve(data); },
      reject: (error) => { clearTimeout(timeout); reject(error); },
    });
    send({ type: "load", id, purpose, start: localIso(start), end: localIso(end), calendars: [...state.extraCalendars] });
  });
}

function applyDock(m) {
  const wasTop = state.dock.side === "top";
  state.dock = { side: m.side || "", autoHide: m.autoHide === true, compact: m.compact === true };
  if (!(state.dock.side === "top" && state.dock.compact)) {
    state.peeking = false;
    clearTimeout(unpeekTimer);
  }
  document.body?.classList?.toggle("dock-top", state.dock.side === "top");
  const miniChanged = updateMini();
  $("dock").setAttribute("aria-pressed", String(!!state.dock.side));
  const label = state.dock.side ? "Undock" : "Dock as sidebar";
  $("dock").title = label;
  $("dock").setAttribute("aria-label", label);
  if (wasTop !== (state.dock.side === "top")) state.savedScroll = null;
  if (wasTop !== (state.dock.side === "top") || miniChanged) render(true);
  if (state.settingsOpen) renderSettings();
  if (!$("menu").hidden && state.menuKind === "more") renderMoreMenu(false);
}

function applyTheme(theme) {
  state.theme = theme;
  document.documentElement.dataset.theme = theme;
  updateSnow();
  render();
  if (state.settingsOpen) renderSettings();
}

if (host) {
  host.addEventListener("message", (e) => {
    const m = e.data;
    if (m.type === "snapshot") {
      pending.get(m.id)?.snapshot?.(m);
    } else if (m.type === "data" || m.type === "error") {
      // A denial can arrive after the UI timeout, from this view or its search.
      if (m.accessDenied && m.id >= state.refreshVersion) return accessDenied(m);
      const p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      m.type === "data" ? p.resolve(m) : p.reject(Object.assign(new Error(m.message), { userFacing: m.userFacing }));
    } else if (m.type === "accountReset") {
      resetAccount();
    } else if (m.type === "accountSwitchFailed") {
      state.accountSwitch = "failed";
      state.error = "Couldn't switch accounts.";
      showStatus(state.error, true);
      render(false);
    } else if (m.type === "refresh") {
      if (m.accountSwitched) state.accountSwitch = null;
      refresh(true);
    } else if (m.type === "shown") {
      onShown();
    } else if (m.type === "resumed") {
      ensure(true, true);
      state.lastTick = Date.now();
    } else if (m.type === "dock") {
      applyDock(m);
    } else if (m.type === "theme") {
      applyTheme(m.theme);
    } else if (m.type === "regional") {
      applyRegional(m);
    } else if (m.type === "teamsAvailable" || m.type === "outlookAvailable") {
      state[m.type] = m.available === true;
      if (state.settingsOpen) renderSettings();
      if (state.menuKind === "more") renderMoreMenu(false);
    } else if (m.type === "keepOpenChanged") {
      setKeepOpen(m.on, false);
    } else if (m.type === "settings") {
      clearTimeout(unpeekTimer);
      if (needsPeek()) peek(() => showSettings(true));
      else showSettings(true);
    }
  });
}

// ---------- dates ----------
const DAY = 86400000;
const startOfDay = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate());
const addDays = (d, n) => new Date(d.getFullYear(), d.getMonth(), d.getDate() + n);
const sameDay = (a, b) => a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
// What Windows says about the regional format: locale for Intl, first day of the week (0 = Sunday) and
// the hour cycle. Replaced when the host sends "regional"; until then the page behaves as it always did.
let regional = { locale: undefined, firstDay: 0, hourCycle: undefined };
// True from startup until the host first answers: the week to load isn't known before then.
let awaitingRegional = false;
const weekStart = (d) => addDays(startOfDay(d), -((d.getDay() - state.weekFirstDay + 7) % 7));
// UTC arithmetic avoids daylight-saving shifts when calculating ISO weeks.
function isoWeek(d) {
  const thursday = new Date(Date.UTC(d.getFullYear(), d.getMonth(), d.getDate()));
  thursday.setUTCDate(thursday.getUTCDate() + 3 - ((thursday.getUTCDay() + 6) % 7));
  const year = thursday.getUTCFullYear();
  const number = Math.ceil(((thursday - Date.UTC(year, 0, 1)) / DAY + 1) / 7);
  return { year, number };
}
const pad = (n) => String(n).padStart(2, "0");
const localIso = (d) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}:00`;
// An explicit hour12 (the clock's 12h/24h choice) wins over the Windows hour cycle.
// The grid counts Gregorian months and days, so the names describing it must too: some locales (fa-IR,
// th-TH) otherwise default to their own calendar.
function fmt(opts) {
  const options = { calendar: "gregory", ...opts };
  if (opts.hour && opts.hour12 === undefined && regional.hourCycle) options.hourCycle = regional.hourCycle;
  try { return new Intl.DateTimeFormat(regional.locale, options); }
  catch { return new Intl.DateTimeFormat(undefined, options); } // a locale name Intl doesn't know
}
let fmtHeading, fmtTime, fmtHour, fmtDow, fmtMonthShort, fmtMonthYear, fmtAgendaDay, fmtDayMonth;
function buildFormats() {
  fmtHeading = fmt({ weekday: "long", month: "short", day: "numeric" });
  fmtTime = fmt({ hour: "numeric", minute: "2-digit" });
  fmtHour = fmt({ hour: "numeric" });
  fmtDow = fmt({ weekday: "narrow" });
  fmtMonthShort = fmt({ month: "short" });
  fmtMonthYear = fmt({ month: "long", year: "numeric" });
  fmtAgendaDay = fmt({ weekday: "long", month: "long", day: "numeric" });
  fmtDayMonth = fmt({ month: "short", day: "numeric" });
}
buildFormats();

// ---------- colors ----------
const PRESETS = ["#C50F1F", "#A74109", "#FF8C00", "#EAA300", "#13A10E", "#00B7C3", "#73AA24", "#00BCF2", "#7160E8", "#E43BA6",
  "#859599", "#005B70", "#7A7574", "#5D5A58", "#393939", "#750B1C", "#DA3B01", "#4D291C", "#C19C00", "#0B6A0B",
  "#006666", "#498205", "#003966", "#401B6C", "#77004D"];
const DEFAULT_COLOR = "#0078D4";
const dark = matchMedia("(prefers-color-scheme: dark)");

function hexToRgb(h) { const n = parseInt(h.slice(1), 16); return [n >> 16, (n >> 8) & 255, n & 255]; }
function mix(hex, toward, amount) {
  const a = hexToRgb(hex), b = hexToRgb(toward);
  return "#" + a.map((v, i) => Math.round(v + (b[i] - v) * amount).toString(16).padStart(2, "0")).join("");
}
// Outlook's named calendar colors, used when a calendar has no hex color.
const CALENDAR_COLORS = { lightblue: "#0078D4", lightgreen: "#13A10E", lightorange: "#DA3B01", lightgray: "#7A7574",
  lightyellow: "#C19C00", lightteal: "#038387", lightpink: "#E43BA6", lightbrown: "#8E562E", lightred: "#C50F1F" };
function calendarColor(calendar) {
  if (!calendar) return null;
  if (/^#[0-9a-f]{6}$/i.test(calendar.hexColor || "")) return calendar.hexColor;
  return CALENDAR_COLORS[String(calendar.color || "").toLowerCase()] || null;
}
const calendarOf = (ev) => ev.calendarId ? state.calendars.find((c) => c.id === ev.calendarId) : null;
function colorVars(ev) {
  const preset = ev.category && state.categories[ev.category];
  const m = preset && /^Preset(\d+)$/i.exec(preset);
  const base = m ? PRESETS[+m[1]] || DEFAULT_COLOR : calendarColor(calendarOf(ev)) || DEFAULT_COLOR;
  if (dark.matches || state.theme === "christmas") {
    return { "--accent": mix(base, "#ffffff", 0.1), "--fill": mix(base, "#000000", 0.38), "--fill-2": mix(base, "#000000", 0.6),
      "--edge": mix(base, "#000000", 0.5), "--ink": "#ffffff", "--ink-2": "rgba(255,255,255,.88)" };
  }
  return { "--accent": base, "--fill": mix(base, "#ffffff", 0.8), "--fill-2": mix(base, "#ffffff", 0.92),
    "--edge": mix(base, "#ffffff", 0.55), "--ink": "#242424", "--ink-2": "#424242" };
}

// ---------- tiny DOM helper (always textContent, never innerHTML for event data) ----------
function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v == null || v === false) continue;
    if (k === "class") el.className = v;
    else if (k === "style") Object.entries(v).forEach(([p, val]) => el.style.setProperty(p, val));
    else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else el.setAttribute(k, v);
  }
  for (const kid of kids.flat(Infinity)) if (kid != null && kid !== false) el.append(kid);
  return el;
}
const ICONS = {
  video: "M2 6.5A2.5 2.5 0 0 1 4.5 4h6A2.5 2.5 0 0 1 13 6.5v.38l2.98-1.9A1.3 1.3 0 0 1 18 6.08v7.84a1.3 1.3 0 0 1-2.02 1.1L13 13.12v.38A2.5 2.5 0 0 1 10.5 16h-6A2.5 2.5 0 0 1 2 13.5v-7Z",
  recur: "M14.6 4.9A6.5 6.5 0 0 0 3.6 8.4a.5.5 0 1 0 .98.2A5.5 5.5 0 0 1 13.9 5.6H12a.5.5 0 0 0 0 1h3a.5.5 0 0 0 .5-.5v-3a.5.5 0 0 0-1 0v1.8Zm-9.2 10.2a6.5 6.5 0 0 0 11-3.5.5.5 0 1 0-.98-.2 5.5 5.5 0 0 1-9.32 3H8a.5.5 0 0 0 0-1H5a.5.5 0 0 0-.5.5v3a.5.5 0 0 0 1 0v-1.8Z",
  chevL: "M12.35 15.85a.5.5 0 0 1-.7 0L6.15 10.35a.5.5 0 0 1 0-.7l5.5-5.5a.5.5 0 0 1 .7.7L7.21 10l5.14 5.15a.5.5 0 0 1 0 .7Z",
  chevR: "M7.65 4.15a.5.5 0 0 1 .7 0l5.5 5.5a.5.5 0 0 1 0 .7l-5.5 5.5a.5.5 0 0 1-.7-.7L12.79 10 7.65 4.85a.5.5 0 0 1 0-.7Z",
  chevD: "M15.85 7.65a.5.5 0 0 0-.7 0L10 12.79 4.85 7.65a.5.5 0 1 0-.7.7l5.5 5.5c.2.2.5.2.7 0l5.5-5.5a.5.5 0 0 0 0-.7Z",
  lock: "M10 2a3 3 0 0 0-3 3v2H6a2 2 0 0 0-2 2v7a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-1V5a3 3 0 0 0-3-3Zm2 5H8V5a2 2 0 1 1 4 0v2Z",
  ext: "M6.5 4A2.5 2.5 0 0 0 4 6.5v7A2.5 2.5 0 0 0 6.5 16h7a2.5 2.5 0 0 0 2.5-2.5V11a.5.5 0 0 0-1 0v2.5c0 .83-.67 1.5-1.5 1.5h-7A1.5 1.5 0 0 1 5 13.5v-7C5 5.67 5.67 5 6.5 5H9a.5.5 0 0 0 0-1H6.5Zm4.5.5a.5.5 0 0 1 .5-.5h4a.5.5 0 0 1 .5.5v4a.5.5 0 0 1-1 0V5.71l-4.65 4.64a.5.5 0 0 1-.7-.7L14.29 5H11.5a.5.5 0 0 1-.5-.5Z",
  pin: "M12.1 2.4a1.5 1.5 0 0 1 2.12 0l3.38 3.38a1.5 1.5 0 0 1 0 2.12l-2.6 2.6-.72 3.1a1 1 0 0 1-1.68.48l-2.4-2.4-4.35 4.35a.5.5 0 0 1-.7-.7l4.35-4.35-2.4-2.4a1 1 0 0 1 .48-1.68l3.1-.72 2.42-3.78Z",
  dock: "M4.5 3A2.5 2.5 0 0 0 2 5.5v9A2.5 2.5 0 0 0 4.5 17h11a2.5 2.5 0 0 0 2.5-2.5v-9A2.5 2.5 0 0 0 15.5 3h-11ZM3 5.5C3 4.67 3.67 4 4.5 4H12v12H4.5A1.5 1.5 0 0 1 3 14.5v-9ZM13 16V4h2.5c.83 0 1.5.67 1.5 1.5v9c0 .83-.67 1.5-1.5 1.5H13Z",
  dockLeft: "M4.5 3A2.5 2.5 0 0 0 2 5.5v9A2.5 2.5 0 0 0 4.5 17h11a2.5 2.5 0 0 0 2.5-2.5v-9A2.5 2.5 0 0 0 15.5 3h-11ZM7 4v12H4.5A1.5 1.5 0 0 1 3 14.5v-9C3 4.67 3.67 4 4.5 4H7Zm1 0h7.5c.83 0 1.5.67 1.5 1.5v9c0 .83-.67 1.5-1.5 1.5H8V4Z",
  dockTop: "M4.5 3A2.5 2.5 0 0 0 2 5.5v9A2.5 2.5 0 0 0 4.5 17h11a2.5 2.5 0 0 0 2.5-2.5v-9A2.5 2.5 0 0 0 15.5 3h-11ZM3 8h14v6.5c0 .83-.67 1.5-1.5 1.5h-11A1.5 1.5 0 0 1 3 14.5V8Zm1.5-4h11c.83 0 1.5.67 1.5 1.5V7H3V5.5C3 4.67 3.67 4 4.5 4Z",
  popup: "M5.5 3A2.5 2.5 0 0 0 3 5.5v9A2.5 2.5 0 0 0 5.5 17h9a2.5 2.5 0 0 0 2.5-2.5v-9A2.5 2.5 0 0 0 14.5 3h-9ZM4 5.5C4 4.67 4.67 4 5.5 4h9c.83 0 1.5.67 1.5 1.5v9c0 .83-.67 1.5-1.5 1.5h-9A1.5 1.5 0 0 1 4 14.5v-9Z",
  gear: "M8.68 2.2a1.5 1.5 0 0 1 2.64 0l.48.88a1.5 1.5 0 0 0 1.85.68l.95-.33a1.5 1.5 0 0 1 1.87 1.87l-.33.95a1.5 1.5 0 0 0 .68 1.85l.88.48a1.5 1.5 0 0 1 0 2.64l-.88.48a1.5 1.5 0 0 0-.68 1.85l.33.95a1.5 1.5 0 0 1-1.87 1.87l-.95-.33a1.5 1.5 0 0 0-1.85.68l-.48.88a1.5 1.5 0 0 1-2.64 0l-.48-.88a1.5 1.5 0 0 0-1.85-.68l-.95.33a1.5 1.5 0 0 1-1.87-1.87l.33-.95a1.5 1.5 0 0 0-.68-1.85l-.88-.48a1.5 1.5 0 0 1 0-2.64l.88-.48a1.5 1.5 0 0 0 .68-1.85l-.33-.95A1.5 1.5 0 0 1 5.4 3.43l.95.33a1.5 1.5 0 0 0 1.85-.68l.48-.88ZM10 7.5a2.5 2.5 0 1 0 0 5 2.5 2.5 0 0 0 0-5Z",
  update: "M10 3a.5.5 0 0 1 .5.5v8.79l2.65-2.64a.5.5 0 0 1 .7.7l-3.5 3.5a.5.5 0 0 1-.7 0l-3.5-3.5a.5.5 0 1 1 .7-.7L9.5 12.29V3.5A.5.5 0 0 1 10 3ZM4 15.5a.5.5 0 0 1 .5-.5h11a.5.5 0 0 1 0 1h-11a.5.5 0 0 1-.5-.5Z",
  info: "M10 2a8 8 0 1 0 0 16 8 8 0 0 0 0-16Zm0 1a7 7 0 1 1 0 14 7 7 0 0 1 0-14Zm0 3a.9.9 0 1 0 0 1.8.9.9 0 0 0 0-1.8Zm0 3.25a.5.5 0 0 0-.5.5v4a.5.5 0 0 0 1 0v-4a.5.5 0 0 0-.5-.5Z",
  cal: "M5.5 3A2.5 2.5 0 0 0 3 5.5v9A2.5 2.5 0 0 0 5.5 17h9a2.5 2.5 0 0 0 2.5-2.5v-9A2.5 2.5 0 0 0 14.5 3h-9ZM4 7h12v7.5c0 .83-.67 1.5-1.5 1.5h-9A1.5 1.5 0 0 1 4 14.5V7Z",
  sliders: "M3 5.5a.5.5 0 0 1 .5-.5h3.1a2 2 0 0 1 3.8 0h6.1a.5.5 0 0 1 0 1h-6.1a2 2 0 0 1-3.8 0H3.5a.5.5 0 0 1-.5-.5Zm0 4.5a.5.5 0 0 1 .5-.5h8.1a2 2 0 0 1 3.8 0h1.1a.5.5 0 0 1 0 1h-1.1a2 2 0 0 1-3.8 0H3.5a.5.5 0 0 1-.5-.5Zm.5 4a.5.5 0 0 0 0 1h2.1a2 2 0 0 0 3.8 0h7.1a.5.5 0 0 0 0-1H9.4a2 2 0 0 0-3.8 0H3.5Z",
  palette: "M10 2a8 8 0 1 0 0 16 1.5 1.5 0 0 0 1.4-2.05 1.5 1.5 0 0 1 1.4-2.05h1.7A3.5 3.5 0 0 0 18 10.4C18 5.76 14.42 2 10 2ZM6.5 9a1 1 0 1 1 0-2 1 1 0 0 1 0 2Zm2-3a1 1 0 1 1 0-2 1 1 0 0 1 0 2Zm3.5 0a1 1 0 1 1 0-2 1 1 0 0 1 0 2Zm2.5 3a1 1 0 1 1 0-2 1 1 0 0 1 0 2Z",
  check: "M15.85 5.65a.5.5 0 0 1 0 .7l-7.25 7.25a.5.5 0 0 1-.7 0L4.15 9.85a.5.5 0 1 1 .7-.7l3.4 3.4 6.9-6.9a.5.5 0 0 1 .7 0Z",
  clock: "M10 2a8 8 0 1 0 0 16 8 8 0 0 0 0-16Zm0 1a7 7 0 1 1 0 14 7 7 0 0 1 0-14ZM9.5 5.5a.5.5 0 0 1 1 0V10h2.5a.5.5 0 0 1 0 1h-3a.5.5 0 0 1-.5-.5v-5Z",
};
function icon(name, cls) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("viewBox", "0 0 20 20");
  if (cls) svg.setAttribute("class", cls);
  const p = document.createElementNS("http://www.w3.org/2000/svg", "path");
  p.setAttribute("d", ICONS[name]);
  svg.append(p);
  return svg;
}

// ---------- state ----------
const $ = (id) => document.getElementById(id);
function readJson(key, fallback) {
  try { const v = JSON.parse(localStorage.getItem(key)); return Array.isArray(v) ? v : fallback; } catch { return fallback; }
}
// Empty colors use the current theme. Resetting stages leaves the meeting and time preferences alone.
const CLOCK_STAGES = { normal: "Normal", soon: "Soon", now: "Now" };
const CLOCK_STAGE_DEFAULTS = {
  normalColor: "", normalFlash: false,
  soonAt: 5, soonColor: "", soonFlash: false,
  nowAt: 1, nowColor: "", nowFlash: false,
};
const CLOCK_DEFAULTS = {
  on: false, hours: "system", seconds: false, size: "compact", display: "theme",
  include: "organizer", before: 10, after: "since", afterMinutes: 5, countdownSeconds: false,
  ...CLOCK_STAGE_DEFAULTS,
};
// The picker and saved preferences share the same allowed values, in display order.
const CLOCK_CHOICES = {
  hours: [["system", "Auto"], ["12", "12h"], ["24", "24h"]],
  size: [["compact", "Compact"], ["large", "Large"]],
  display: [["theme", "Match theme", "Light or dark, like the app"], ["led", "LED", "Dark display in every theme"]],
  include: [["accepted", "Accepted", "Accepted only"], ["organizer", "+ Mine", "Accepted and ones you organize"],
    ["tentative", "+ Tentative", "Also tentative and unanswered"]],
  after: [["off", "Off", "Back to the clock at the start"], ["since", "Since start", "Minutes since the start"],
    ["until", "Until end", "Minutes left to the end"]],
};
const CLOCK_LIMITS = { before: [0, 60], afterMinutes: [1, 60], soonAt: [0, 60], nowAt: [0, 60] };
function cleanClock(saved, base = CLOCK_DEFAULTS) {
  const out = { ...base };
  if (!saved || typeof saved !== "object") return out;
  for (const [key, fallback] of Object.entries(CLOCK_DEFAULTS)) {
    const v = saved[key], choices = CLOCK_CHOICES[key];
    if (typeof v !== typeof fallback || (choices && !choices.some(([value]) => value === v))) continue;
    if (CLOCK_LIMITS[key]) {
      const [min, max] = CLOCK_LIMITS[key];
      if (Number.isFinite(v)) out[key] = Math.min(max, Math.max(min, Math.round(v)));
    } else if (key.endsWith("Color")) {
      if (/^(#[0-9a-f]{6})?$/i.test(v)) out[key] = v.toLowerCase();
    } else out[key] = v;
  }
  // Keep the side the user just edited. If both were saved out of order, cap Now at Soon.
  if (out.nowAt > out.soonAt) {
    if (saved.soonAt === undefined) out.soonAt = out.nowAt;
    else out.nowAt = out.soonAt;
  }
  return out;
}
function readClock() {
  try {
    const saved = JSON.parse(localStorage.getItem("clock"));
    // Earlier builds omitted "on" when the clock was off. Keep that choice on upgrade.
    if (saved && typeof saved === "object" && !("on" in saved)) saved.on = false;
    return cleanClock(saved);
  } catch { return cleanClock(null); }
}

// "weekStartsMonday" predates following Windows: true and false are explicit choices, no value follows Windows.
const savedWeekStart = localStorage.getItem("weekStartsMonday");
const weekStartPref = savedWeekStart === "true" ? "mon" : savedWeekStart === "false" ? "sun" : "system";
const weekFirstDay = weekStartPref === "mon" ? 1 : weekStartPref === "sun" ? 0 : regional.firstDay;
const state = {
  selected: startOfDay(new Date()),
  view: localStorage.getItem("view") === "agenda" ? "agenda" : "day",
  weekStartPref,
  weekFirstDay,
  showWeekNumbers: weekFirstDay === 1 && localStorage.getItem("showWeekNumbers") === "true",
  opener: ["outlook", "classic", "teams"].includes(localStorage.getItem("appointmentOpener")) ? localStorage.getItem("appointmentOpener") : "web",
  outlookAvailable: false,
  teamsAvailable: false,
  keepOpen: localStorage.getItem("keepOpen") === "true",
  theme: "system",
  showAllDay: localStorage.getItem("showAllDay") !== "false",
  showFocusTime: localStorage.getItem("showFocusTime") !== "false",
  showWeekends: localStorage.getItem("showWeekends") !== "false",
  clock: readClock(),
  range: null,          // { start, end } currently loaded
  verifiedRange: null,  // portion of the loaded range refreshed most recently
  clockWindow: null,    // verified events around now, independent of the selected week
  events: [],
  isPartial: false,
  categories: {},
  calendars: [],        // every calendar in the mailbox, from the last load
  extraCalendars: new Set(readJson("extraCalendars", [])), // ids of non-default calendars to show
  loadedAt: 0,
  snapshot: null,
  accountSwitch: null,
  refreshVersion: 0,   // request ID of the current view; its searches follow it
  lastTick: Date.now(),
  loading: null,
  error: null,
  query: "",
  search: null,         // { events, loadedAt }
  lastShown: Date.now(),
  dock: { side: "", autoHide: false, compact: false }, // sidebar mode, set by the host
  mini: false, // the compact one-row top bar is showing (not peeking open)
  settingsOpen: false,
  expandedSettings: new Set(),
  savedScroll: null,
  menuKind: null,       // null | "simple" | "more"
  moreSub: null,        // null | "docking"
};

function parseEvent(e) {
  return { ...e, s: new Date(e.start), e: new Date(e.end), hasJoin: !!e.joinUrl, verifiedAt: Date.now(), version: state.refreshVersion };
}

function clearCalendar() {
  state.clockWindow = null;
  state.range = state.verifiedRange = state.snapshot = null;
  state.loadedAt = 0;
  state.isPartial = false;
  state.events = [];
  state.categories = {};
  state.calendars = [];
  state.search = null;
  state.loading = null;
  state.refreshVersion = nextId;
  for (const p of pending.values()) p.reject(new Error("Calendar cleared."));
  pending.clear();
  clearTimeout(searchTimer);
  $("search").value = state.query = "";
  hideMenu();
  if (state.settingsOpen) renderSettings();
}

function resetAccount() {
  state.accountSwitch = "pending";
  state.error = null;
  state.extraCalendars.clear();
  clearCalendar();
  showStatus("Signing in to Microsoft 365…");
  render(true);
}

function accessDenied(err) {
  clearCalendar();
  state.error = err.message;
  showStatus("Couldn't load your calendar.", true);
  render(false);
}

function showLoadingStatus() {
  if (state.snapshot) {
    const saved = state.snapshot.savedAt;
    const date = sameDay(saved, new Date()) ? "" : `${fmtDayMonth.format(saved)}, `;
    showStatus(`Refreshing · Updated ${date}${fmtTime.format(saved)}`);
  } else {
    showStatus(state.loadedAt ? "Refreshing calendar; Join is disabled until verified." : "Loading calendar…");
  }
}

const FRESH_FOR = 5 * 60000;
const AGENDA_DAYS = 14;
const covers = (outer, inner) => outer && inner.start >= outer.start && inner.end <= outer.end;
const dayScrollAxis = () => state.dock.side === "top" ? "scrollLeft" : "scrollTop";
function canJoin(ev) {
  return !!ev.joinUrl && !!state.loadedAt && !state.loading && state.error === null &&
    !ev.isCancelled && ev.response !== "Declined" &&
    ev.version === state.refreshVersion && Date.now() - ev.verifiedAt < FRESH_FOR &&
    Date.now() - state.lastTick < 90000;
}

function calendarRange() {
  const week = weekStart(state.selected);
  const range = { start: week, end: addDays(week, 7) };
  if (state.view === "agenda") range.end = addDays(state.selected, AGENDA_DAYS);

  // Keep today's Up Next when today was inside the old prefetch window, without loading the rest of that window.
  const today = startOfDay(new Date());
  if (today >= addDays(week, -7) && today < addDays(week, 35)) {
    if (today < range.start) range.start = today;
    if (today >= range.end) range.end = addDays(today, 1);
  }
  return range;
}

async function ensure(force = false, preferToday = false) {
  if (state.accountSwitch || awaitingRegional) return;
  const range = calendarRange();
  const covered = covers(state.range, range);
  const today = startOfDay(new Date());
  const day = { start: today, end: addDays(today, 1) };
  const showingToday = covered && state.view === "day" && !state.query && sameDay(state.selected, today);
  if (!force) {
    const loading = state.loading;
    if (loading ? covers(loading.range, range) || (showingToday && covers(loading.range, day) && loading.todayOnly)
      : covered && covers(state.verifiedRange, showingToday ? day : range)) return;
  }
  const todayOnly = preferToday && showingToday;
  const requested = todayOnly ? day : range;
  const req = { range: requested, todayOnly };
  state.loading = req;
  state.refreshVersion = nextId;
  state.search = null;
  state.error = null;
  hideMenu();
  const slow = setTimeout(() => {
    if (state.loading === req && !state.loadedAt && !state.snapshot) showStatus("Signing in to Microsoft 365…");
  }, 1500);
  const startup = !state.loadedAt && !state.snapshot && sameDay(state.selected, today);
  const purpose = startup ? "startup" : todayOnly ? "today" : "view";
  let firstRender = false;
  try {
    const promise = load(requested.start, requested.end, purpose, (saved) => {
      if (!startup || state.loading !== req) return;
      // Only live responses get a verification version or count as covering a range.
      state.events = saved.events.map((e) => ({ ...e, s: new Date(e.start), e: new Date(e.end) }));
      state.snapshot = { start: new Date(saved.start), end: new Date(saved.end), savedAt: new Date(saved.savedAt) };
      state.categories = saved.categories;
      state.calendars = saved.calendars;
      if (state.settingsOpen) renderSettings();
      showLoadingStatus();
      render(true);
    });
    showLoadingStatus();
    render(false);
    const data = await promise;
    if (state.loading !== req) return;
    const events = data.events.map(parseEvent);
    firstRender = !covered;
    if (state.snapshot) {
      const untouched = state.snapshot.emptyScroll === $("scroller")[dayScrollAxis()];
      firstRender = !state.query && (state.view === "day" || state.mini) && (!savedDay() || untouched);
    }
    if (todayOnly) {
      // Other days keep their busy dots, but their old refresh version still blocks Join and Copy.
      state.events = state.events.filter((ev) => ev.s >= day.end || ev.e <= day.start).concat(events);
      state.isPartial ||= data.isPartial;
    } else {
      state.range = range;
      state.events = events;
      state.isPartial = data.isPartial;
    }
    state.verifiedRange = requested;
    // Do not include tomorrow's stale busy dots after a today-only refresh.
    if (covers(requested, day)) state.clockWindow = { ...requested, version: state.refreshVersion, events };
    state.categories = data.categories || {};
    if (Array.isArray(data.calendars) && data.calendars.length) {
      state.calendars = data.calendars;
      if (!data.isPartial && !data.failedCalendars?.length && data.calendars.some(c => c.isDefault)) {
        const available = new Set(data.calendars.filter(c => !c.isDefault).map(c => c.id));
        const selected = new Set([...state.extraCalendars].filter(id => available.has(id)));
        if (selected.size !== state.extraCalendars.size) saveCalendarSelection(selected);
      }
      if (state.calendars.length <= 1) state.expandedSettings.delete("calendars");
      if (state.settingsOpen) renderSettings();
    }
    state.loadedAt = Date.now();
    state.snapshot = null;
    const failed = data.failedCalendars || [];
    if (failed.length) toast(`Couldn't load ${failed.join(", ")}.`);
  } catch (err) {
    if (state.loading !== req) return;
    state.error = err.message;
    const hasEvents = state.loadedAt || state.snapshot;
    const message = err.userFacing ? err.message : hasEvents ? "Couldn't refresh." : "Couldn't load your calendar.";
    showStatus(message + (hasEvents ? " Saved events may be out of date; Join is disabled." : ""), true);
  } finally {
    clearTimeout(slow);
    if (state.loading === req) state.loading = null;
  }
  render(firstRender);
}

function refresh(force) {
  ensure(force);
}

function onShown() {
  if (Date.now() - state.lastShown > 10 * 60000) select(startOfDay(new Date()), false);
  state.lastShown = Date.now();
  if (!state.loading && Date.now() - state.loadedAt > 60000) ensure(true, true);
  state.lastTick = Date.now();
  render(true);
}

function showStatus(text, retry, busy = !retry) {
  const el = $("status");
  el.replaceChildren();
  if (!text) { el.hidden = true; el.className = "status"; return; }
  el.className = retry ? "status is-error" : "status";
  el.title = retry ? state.error || text : text;
  if (busy) el.append(h("span", { class: "status-spinner", "aria-hidden": "true" }));
  el.append(h("span", { class: "status-text" }, text));
  if (retry) el.append(" ", h("button", { type: "button", class: "status-action",
    onclick: () => state.accountSwitch === "failed" ? send({ type: "retrySwitchAccount" }) : ensure(true) }, "Try again"));
  el.hidden = false;
}

function select(day, scroll = true) {
  state.selected = startOfDay(day);
  $("monthPicker").hidden = true;
  $("dateHeading").setAttribute("aria-expanded", "false");
  render(scroll);
  ensure();
}

// pref is "system" (follow Windows), "sun" or "mon".
function applyWeekStart(pref) {
  const first = pref === "mon" ? 1 : pref === "sun" ? 0 : regional.firstDay;
  state.weekStartPref = pref;
  state.weekFirstDay = first;
  // ISO weeks only make sense Monday-first. The saved choice is kept, so it returns with a Monday-first week.
  state.showWeekNumbers = first === 1 && localStorage.getItem("showWeekNumbers") === "true";
}

function setWeekStart(pref) {
  if (state.weekStartPref === pref) return;
  applyWeekStart(pref);
  if (pref === "system") localStorage.removeItem("weekStartsMonday");
  else localStorage.setItem("weekStartsMonday", String(pref === "mon"));
  if (state.weekFirstDay !== 1) localStorage.setItem("showWeekNumbers", "false"); // choosing another day turns the numbers off
  render(false);
  if (!$("monthPicker").hidden) renderPicker();
  if (state.settingsOpen) renderSettings();
  ensure();
}

// The host reports Windows' regional format on request and whenever the person changes it.
function applyRegional(m) {
  const hourCycle = m.uses24HourClock === true ? "h23" : m.uses24HourClock === false ? "h12" : undefined;
  const firstDay = Number.isInteger(m.firstDayOfWeek) && m.firstDayOfWeek >= 0 && m.firstDayOfWeek <= 6 ? m.firstDayOfWeek : 0;
  regional = { locale: m.localeName || undefined, firstDay, hourCycle };
  buildFormats();
  clockFmtKey = ""; // the clock formatter depends on the hour cycle
  applyWeekStart(state.weekStartPref);
  awaitingRegional = false;
  render(false);
  if (!$("monthPicker").hidden) renderPicker();
  if (state.settingsOpen) renderSettings();
  ensure(); // the first load, or the loaded range may no longer cover the week
}

function toggleWeekNumbers() {
  if (state.weekFirstDay !== 1) return;
  state.showWeekNumbers = !state.showWeekNumbers;
  localStorage.setItem("showWeekNumbers", String(state.showWeekNumbers));
  renderWeek();
  if (!$("monthPicker").hidden) renderPicker();
  if (state.settingsOpen) renderSettings();
}

const isWeekend = (d) => d.getDay() === 0 || d.getDay() === 6;
// Moves by whole days, skipping Saturday and Sunday while weekends are hidden.
function stepDay(d, dir) {
  let n = addDays(d, dir);
  while (!state.showWeekends && isWeekend(n)) n = addDays(n, dir);
  return n;
}

function toggleWeekends() {
  state.showWeekends = !state.showWeekends;
  localStorage.setItem("showWeekends", String(state.showWeekends));
  renderWeek();
  if (state.settingsOpen) renderSettings();
}

function isEventVisible(ev) { return (state.showAllDay || !ev.isAllDay) && (state.showFocusTime || !ev.isInsightsBlock); }

function eventsOn(day, list = state.events) {
  const s = startOfDay(day), e = addDays(s, 1);
  return list.filter((ev) => isEventVisible(ev) && ev.s < e && ev.e > s && !(ev.isAllDay && ev.e.getTime() === s.getTime()));
}

// Gentle falling snow for the Christmas theme; it ignores the mouse and sits below menus and tooltips.
function updateSnow() {
  const on = state.theme === "christmas";
  let layer = $("snow");
  if (!on) { layer?.remove(); return; }
  if (layer) return;
  layer = h("div", { id: "snow", "aria-hidden": "true" });
  for (let i = 0; i < 28; i++) {
    const size = 6 + Math.random() * 8;
    layer.append(h("span", { class: "flake", style: { left: `${Math.random() * 100}%`, "font-size": `${size}px`,
      "--fall": `${9 + Math.random() * 9}s`, "--delay": `${-Math.random() * 18}s`, "--drift": `${(Math.random() - 0.5) * 60}px`,
      opacity: String(0.35 + Math.random() * 0.45) } }, "\u2744"));
  }
  document.body.append(layer);
}

// ---------- rendering ----------
function savedDay() {
  return covers(state.snapshot, { start: state.selected, end: addDays(state.selected, 1) });
}

function render(scroll) {
  hideTooltip();
  if (!state.loading && !state.accountSwitch && state.error === null) {
    const partial = state.query ? state.search?.isPartial : state.isPartial;
    showStatus(partial ? "Some results are missing. Open Outlook to see the full calendar." : null, false, false);
  }
  renderHeader();
  renderWeek();
  const unsavedDay = state.snapshot && (state.view === "day" || state.mini) && !savedDay();
  if (state.accountSwitch === "failed") {
    $("scroller").replaceChildren();
  } else if (state.accountSwitch || (!state.query && (state.loading || awaitingRegional) && !state.loadedAt && (!state.snapshot || unsavedDay))) {
    $("allDay").replaceChildren();
    $("scroller").replaceChildren(h("div", { class: "calendar-skeleton", "aria-hidden": "true" },
      h("div"), h("div"), h("div")));
  } else if (state.query) renderSearch();
  else if (unsavedDay) {
    $("allDay").replaceChildren();
    $("scroller").replaceChildren(h("div", { class: "empty" }, "This date was not saved."));
  }
  else if (state.view === "agenda" && !state.mini) renderAgenda(scroll);
  else renderDay(scroll);
  renderClock();
  renderUpNext();
}

function renderHeader() {
  $("dateText").textContent = fmtHeading.format(state.selected);
  $("viewText").textContent = state.view === "agenda" ? "Agenda" : "Day";
}

function renderWeek() {
  const start = weekStart(state.selected), today = startOfDay(new Date());
  const label = $("weekNumber");
  label.hidden = !state.showWeekNumbers;
  if (state.showWeekNumbers) {
    const week = isoWeek(state.selected);
    label.textContent = `Week ${week.number}`;
    label.title = `ISO week ${week.number}, ${week.year}`;
  }
  const days = [];
  for (let i = 0; i < 7; i++) {
    const d = addDays(start, i);
    if (!state.showWeekends && isWeekend(d)) continue;
    const cls = ["day", sameDay(d, today) && "today", sameDay(d, state.selected) && "selected",
      eventsOn(d).some((e) => !e.isCancelled) && "busy"].filter(Boolean).join(" ");
    days.push(h("button", { class: cls, onclick: () => select(d), "aria-label": fmtAgendaDay.format(d), "aria-current": sameDay(d, today) ? "date" : null },
      h("span", { class: "dow" }, fmtDow.format(d)),
      h("span", { class: "num", "data-month": fmtMonthShort.format(d) }, String(d.getDate())),
      h("span", { class: "dot" })));
  }
  $("days").style.gridTemplateColumns = `repeat(${days.length}, 1fr)`;
  $("days").replaceChildren(...days);
}

function statusClasses(ev) {
  return [ev.isCancelled && "cancelled", ev.response === "Declined" && "declined",
    (ev.showAs === "Tentative" || ev.response === "TentativelyAccepted" || ev.response === "NotResponded") && !ev.isOrganizer && "tentative",
    ev.showAs === "Free" && "free", ev.e < new Date() && "past"].filter(Boolean);
}

function joinButton(ev, iconOnly) {
  return h("button", { class: "join" + (iconOnly ? " icon-only" : ""), disabled: !canJoin(ev),
    title: canJoin(ev) ? "Join" : "Join unavailable until this meeting is verified by a successful refresh.",
    "aria-label": `Join ${ev.subject}`,
    onclick: (e) => { e.stopPropagation(); join(ev); } }, icon("video"), iconOnly ? null : "Join");
}

function details(ev) {
  return [ev.location, ev.isOrganizer ? null : ev.organizer].filter(Boolean);
}

// Outlook sensitivity: Normal, Personal, Private, or Confidential.
function isSensitive(ev) { return !!ev.sensitivity && ev.sensitivity !== "Normal"; }

function sensitivityIcon(ev) {
  if (!isSensitive(ev)) return null;
  const svg = icon("lock", "sensitivity");
  svg.setAttribute("role", "img");
  svg.setAttribute("aria-label", ev.sensitivity);
  return svg;
}

function eventTooltip(ev) {
  const end = ev.isAllDay ? addDays(ev.e, -1) : ev.e;
  const format = (date) => `${ev.isAllDay ? "All day" : fmtTime.format(date)}, ${fmtAgendaDay.format(date)}`;
  const organizer = ev.organizer || (ev.isOrganizer ? "You" : null);
  return [ev.subject, `Starts: ${format(ev.s)}`, `Ends: ${format(end)}`,
    ev.location && `Location: ${ev.location}`, organizer && `Organizer: ${organizer}`,
    ev.sensitivity && ev.sensitivity !== "Normal" && `Sensitivity: ${ev.sensitivity}`,
    calendarOf(ev) && `Calendar: ${calendarOf(ev).name}`].filter(Boolean).join("\n");
}

function renderDay(scroll) {
  const hourPx = parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--hour")) || 64;
  const day = state.selected, list = eventsOn(day);
  const allDay = list.filter((e) => e.isAllDay || e.e - e.s >= DAY);
  const timed = list.filter((e) => !allDay.includes(e));

  $("allDay").replaceChildren(...allDay.map((ev) =>
    attachTooltip(h("div", { class: ["event", "compact", ...statusClasses(ev)].join(" "), style: colorVars(ev), tabindex: 0,
      onclick: () => openEvent(ev), oncontextmenu: (e) => eventMenu(e, ev),
      onkeydown: (e) => { if (e.key === "Enter") openEvent(ev); } },
      h("span", { class: "line" }, h("span", { class: "t" }, sensitivityIcon(ev), ev.subject))), ev)));

  const dayStart = startOfDay(day).getTime(), dayEnd = addDays(startOfDay(day), 1).getTime();
  // Wall-clock minutes, so the 24 fixed hour rows stay correct on DST transition days.
  const wallMin = (d) => d <= dayStart ? 0 : d >= dayEnd ? 1440 : d.getHours() * 60 + d.getMinutes();
  if (state.dock.side === "top") { renderTimeline(day, timed, wallMin, scroll); return; }

  const grid = h("div", { class: "grid" });
  for (let hr = 0; hr < 24; hr++) {
    grid.append(h("div", { class: "hour", style: { top: hr * hourPx + "px" } },
      hr ? h("span", { class: "hour-label" }, fmtHour.format(new Date(2000, 0, 1, hr))) : null));
  }

  const minMinutes = 22 / hourPx * 60;
  const items = timed.map((ev) => {
    const s = wallMin(ev.s), e = wallMin(ev.e);
    return { ev, s, e: Math.max(e, s + minMinutes) };
  }).sort((a, b) => a.s - b.s || b.e - a.e);
  layoutColumns(items);

  const width = ($("scroller").clientWidth || 400) - 57;
  for (const it of items) {
    const top = it.s / 60 * hourPx, height = Math.max(20, (it.e - it.s) / 60 * hourPx - 2);
    const pxWidth = width * it.span / it.cols;
    const ev = it.ev, extra = details(ev);
    const cls = ["event", ...statusClasses(ev)];
    let body;
    if (height < 40) {
      cls.push("compact");
      if (height < 26) cls.push("tiny");
      body = [h("span", { class: "line first" }, h("span", { class: "t" }, sensitivityIcon(ev), ev.subject), extra.length ? " " + extra.join(" ") : "")];
    } else if (height < 60) {
      body = [h("span", { class: "line t first" }, sensitivityIcon(ev), ev.subject), extra.length ? h("span", { class: "line sub" }, extra.join(" ")) : null];
    } else {
      body = [h("span", { class: (height >= 90 ? "wrap" : "line") + " t first" }, sensitivityIcon(ev), ev.subject),
        ...extra.map((x) => h("span", { class: "line sub" }, x))];
    }
    if (ev.hasJoin && height >= 18) {
      const iconOnly = pxWidth < 220;
      cls.push("has-join");
      if (iconOnly) body[0].classList.add("icon-pad");
      body.push(joinButton(ev, iconOnly));
    }
    if (ev.isRecurring && height >= 56 && pxWidth > 80) body.push(icon("recur", "recur"));
    grid.append(attachTooltip(h("div", {
      class: cls.join(" "), tabindex: 0, role: "button", "aria-label": `${ev.subject}, ${fmtTime.format(ev.s)} to ${fmtTime.format(ev.e)}${isSensitive(ev) ? `, ${ev.sensitivity}` : ""}`,
      style: { ...colorVars(ev), top: top + "px", height: height + "px",
        left: `calc(${it.col / it.cols * 100}% + 1px)`, width: `calc(${it.span / it.cols * 100}% - 3px)` },
      onclick: () => openEvent(ev), oncontextmenu: (e) => eventMenu(e, ev),
      onkeydown: (e) => { if (e.key === "Enter") openEvent(ev); },
    }, body), ev));
  }

  const now = new Date();
  if (sameDay(now, day)) {
    grid.append(h("div", { class: "now-line", style: { top: wallMin(now) / 60 * hourPx + "px" } }));
  }

  showDayGrid(grid, items, day, hourPx, scroll);
}

function showDayGrid(grid, items, day, hourPx, scroll) {
  const scroller = $("scroller"), axis = dayScrollAxis();
  const position = scroll ? Math.max(0, initialHour(items, day)) * hourPx : scroller[axis];
  scroller.replaceChildren(grid);
  scroller[axis] = position;
  if (scroll && state.snapshot) state.snapshot.emptyScroll = items.length ? null : scroller[axis];
}

// The hour to scroll to when a day opens.
function initialHour(items, day) {
  const now = new Date();
  const first = items.length ? items[0].s / 60 : 8;
  const demoHour = demo && new URLSearchParams(location.search).get("hour");
  let target = Math.min(first, 8);
  if (sameDay(now, day)) {
    // Keep "now" near the start, but never open on an empty evening: show the last meetings instead.
    const nowH = now.getHours() + now.getMinutes() / 60 - 1;
    const lastStart = items.length ? Math.max(...items.map((it) => it.s)) / 60 - 0.5 : nowH;
    target = Math.min(nowH, Math.max(lastStart, first - 0.25));
  }
  return demoHour ? +demoHour : target;
}

// Day view docked to the top of the screen: hours run left to right and overlapping events stack in lanes.
function renderTimeline(day, timed, wallMin, scroll) {
  const hourPx = parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--hour-w")) || 120;
  const scroller = $("scroller");
  const grid = h("div", { class: "grid timeline" });
  for (let hr = 0; hr < 24; hr++) {
    grid.append(h("div", { class: "hour", style: { left: hr * hourPx + "px" } },
      h("span", { class: "hour-label" }, fmtHour.format(new Date(2000, 0, 1, hr)))));
  }
  const lanes = h("div", { class: "lanes" });
  grid.append(lanes);

  const minMinutes = 36 / hourPx * 60;
  const items = timed.map((ev) => {
    const s = wallMin(ev.s), e = wallMin(ev.e);
    return { ev, s, e: Math.max(e, s + minMinutes) };
  }).sort((a, b) => a.s - b.s || b.e - a.e);
  layoutColumns(items);

  const laneArea = Math.max(24, (scroller.clientHeight || 160) - (state.mini ? 16 : 30));
  for (const it of items) {
    const ev = it.ev, extra = details(ev);
    const height = laneArea * it.span / it.cols - 2;
    const width = Math.max(20, (it.e - it.s) / 60 * hourPx - 2);
    const cls = ["event", ...statusClasses(ev)];
    let body;
    if (height < 40) {
      cls.push("compact");
      if (height < 26) cls.push("tiny");
      if (height < 14) cls.push("sliver");
      body = [h("span", { class: "line first" }, h("span", { class: "t" }, ev.subject), extra.length ? " " + extra.join(" ") : "")];
    } else {
      body = [h("span", { class: (height >= 70 ? "wrap" : "line") + " t first" }, ev.subject),
        extra.length ? h("span", { class: "line sub" }, extra.join(" · ")) : null];
    }
    if (ev.hasJoin && height >= 18 && width >= 60) {
      const iconOnly = width < 200;
      cls.push("has-join");
      if (iconOnly) body[0].classList.add("icon-pad");
      body.push(joinButton(ev, iconOnly));
    }
    if (ev.isRecurring && height >= 56 && width > 80) body.push(icon("recur", "recur"));
    const el = h("div", {
      class: cls.join(" "), tabindex: 0, role: "button", "aria-label": `${ev.subject}, ${fmtTime.format(ev.s)} to ${fmtTime.format(ev.e)}`,
      style: { ...colorVars(ev), left: it.s / 60 * hourPx + 1 + "px", width: width + "px",
        top: `calc(${it.col / it.cols * 100}% + 1px)`, height: `calc(${it.span / it.cols * 100}% - 2px)` },
      onclick: () => openEvent(ev), oncontextmenu: (e) => eventMenu(e, ev),
      onkeydown: (e) => { if (e.key === "Enter") openEvent(ev); },
    }, body);
    // The compact bar is too short for the custom tooltip; a native one can draw below the window.
    if (state.mini) el.title = [ev.subject, `${fmtTime.format(ev.s)} – ${fmtTime.format(ev.e)}`, ...extra].join("\n");
    else attachTooltip(el, ev);
    lanes.append(el);
  }

  const now = new Date();
  if (sameDay(now, day)) grid.append(h("div", { class: "now-line", style: { left: wallMin(now) / 60 * hourPx + "px" } }));

  showDayGrid(grid, items, day, hourPx, scroll);
}

// Packs overlapping events into columns; each event then widens to the right while there's room.
function layoutColumns(items) {
  let cluster = [], clusterEnd = -1;
  const flush = () => {
    const cols = [];
    for (const it of cluster) {
      let c = cols.findIndex((end) => end <= it.s);
      if (c < 0) { c = cols.length; cols.push(0); }
      cols[c] = it.e;
      it.col = c;
    }
    for (const it of cluster) {
      it.cols = cols.length;
      it.span = 1;
      for (let k = it.col + 1; k < cols.length; k++) {
        if (cluster.some((o) => o.col === k && o.s < it.e && o.e > it.s)) break;
        it.span++;
      }
    }
    cluster = [];
  };
  for (const it of items) {
    if (it.s >= clusterEnd && cluster.length) flush();
    cluster.push(it);
    clusterEnd = Math.max(clusterEnd, it.e);
  }
  if (cluster.length) flush();
}

const agendaResponses = new Map([
  ["Accepted", "Accepted"], ["TentativelyAccepted", "Tentatively accepted"],
  ["NotResponded", "Not responded"], ["Declined", "Declined"],
]);
const agendaAvailability = new Map([
  ["Free", "Free"], ["Tentative", "Tentative"], ["Busy", "Busy"],
  ["Oof", "Out of office"], ["WorkingElsewhere", "Working elsewhere"],
]);

function agendaList(groups, emptyText) {
  const wrap = h("div", { class: "agenda" });
  const today = startOfDay(new Date());
  for (const [day, list] of groups) {
    if (!list.length) continue;
    const label = sameDay(day, today) ? `Today · ${fmtAgendaDay.format(day)}` : fmtAgendaDay.format(day);
    wrap.append(h("div", { class: "ag-day" + (sameDay(day, today) ? " today" : "") }, label));
    for (const ev of list) {
      const time = ev.isAllDay ? "All day" : fmtTime.format(ev.s);
      const response = !ev.isOrganizer && agendaResponses.get(ev.response);
      const availability = agendaAvailability.get(ev.showAs);
      const status = [response && `Response: ${response}`, availability && `Show as: ${availability}`].filter(Boolean).join(" · ");
      wrap.append(attachTooltip(h("div", { class: ["ag-item", ...statusClasses(ev)].join(" "), role: "button", tabindex: 0, style: colorVars(ev),
        onclick: () => openEvent(ev), oncontextmenu: (e) => eventMenu(e, ev), onkeydown: (e) => { if (e.key === "Enter") openEvent(ev); } },
        h("div", { class: "ag-time" }, time, ev.isAllDay ? null : h("div", { class: "sub" }, fmtTime.format(ev.e))),
        h("div", { class: "ag-bar" }),
        h("div", { class: "ag-body" }, h("div", { class: "t" }, sensitivityIcon(ev), ev.subject),
          details(ev).length ? h("div", { class: "sub" }, details(ev).join(" · ")) : null,
          status ? h("div", { class: "ag-status" }, status) : null),
        ev.hasJoin ? joinButton(ev) : null), ev));
    }
  }
  if (!wrap.children.length && emptyText) wrap.append(h("div", { class: "empty" }, emptyText));
  return wrap;
}

function renderAgenda(scroll) {
  $("allDay").replaceChildren();
  const groups = [];
  for (let i = 0; i < AGENDA_DAYS; i++) {
    const d = addDays(state.selected, i);
    groups.push([d, eventsOn(d).sort((a, b) => b.isAllDay - a.isAllDay || a.s - b.s)]);
  }
  const scroller = $("scroller"), prev = scroller.scrollTop;
  const incomplete = state.snapshot && !covers(state.snapshot, { start: state.selected, end: addDays(state.selected, AGENDA_DAYS) });
  const list = agendaList(groups, incomplete || (!state.snapshot && !state.loadedAt) ? null : "Nothing scheduled yet");
  if (incomplete) {
    const first = fmtAgendaDay.format(state.snapshot.start), last = fmtAgendaDay.format(addDays(state.snapshot.end, -1));
    list.append(h("div", { class: "empty" }, `Dates outside ${first} to ${last} were not saved.`));
  }
  scroller.replaceChildren(list);
  scroller.scrollTop = scroll ? 0 : prev;
}

async function renderSearch() {
  $("allDay").replaceChildren();
  if (!state.search) {
    const today = startOfDay(new Date());
    const search = state.search = { events: null };
    const version = state.refreshVersion;
    try {
      const data = await load(addDays(today, -30), addDays(today, 90), "search");
      if (state.search !== search) return;
      search.events = data.events.map((e) => ({ ...parseEvent(e), version }));
      search.isPartial = !!(data.isPartial || data.failedCalendars?.length);
    } catch (err) {
      if (state.search !== search) return;
      search.error = err.userFacing ? err.message : "Couldn't search your calendar.";
    }
    if (state.query) render(false);
    return;
  }
  if (state.search.error != null) {
    $("scroller").replaceChildren(h("div", { class: "empty" }, state.search.error,
      h("button", { type: "button", class: "status-action", onclick: () => refresh(true) }, "Try again")));
    return;
  }
  if (!state.search.events) { $("scroller").replaceChildren(h("div", { class: "empty" }, "Searching…")); return; }
  const q = state.query.toLowerCase();
  const hits = state.search.events.filter((e) =>
    isEventVisible(e) && [e.subject, e.location, e.organizer, e.preview].some((x) => x && x.toLowerCase().includes(q)));
  const byDay = new Map();
  for (const ev of hits) {
    const k = startOfDay(ev.s).getTime();
    if (!byDay.has(k)) byDay.set(k, []);
    byDay.get(k).push(ev);
  }
  const groups = [...byDay.entries()].sort((a, b) => a[0] - b[0]).map(([k, l]) => [new Date(k), l]);
  $("scroller").replaceChildren(agendaList(groups, `No events match "${state.query}"`));
}

function upcoming() {
  const now = new Date();
  return state.events
    .filter((e) => isEventVisible(e) && !e.isAllDay && !e.isCancelled && e.response !== "Declined" && e.showAs !== "Free" && e.e > now && sameDay(e.s, now))
    .sort((a, b) => a.s - b.s)[0];
}

function duration(ms) {
  const mins = Math.max(1, Math.round(ms / 60000));
  if (mins < 60) return `${mins} min`;
  const hrs = Math.floor(mins / 60), rem = mins % 60;
  return rem ? `${hrs} hr ${rem} min` : `${hrs} hr`;
}

function renderUpNext() {
  // While the clock counts down to a meeting it already names it and joins it, so Up Next steps aside.
  const el = $("upNext"), ev = state.query || clockView?.ev ? null : upcoming();
  if (!ev || ev.s - new Date() > 4 * 3600000) { el.hidden = true; return; }
  const started = ev.s <= new Date();
  el.replaceChildren(h("span", { class: "label" }, started ? "Now" : "Up next"),
    h("span", { class: "subject" }, ev.subject),
    ...(started ? [] : [h("span", { class: "when" }, `Starts in ${duration(ev.s - new Date())}`)]));
  el.onclick = () => (ev.hasJoin ? join(ev) : openEvent(ev));
  el.disabled = !ev.verifiedAt || (ev.hasJoin ? !canJoin(ev) : !eventOpener(ev));
  el.setAttribute("aria-label", `${ev.hasJoin ? "Join" : "Open"} ${ev.subject}`);
  attachTooltip(el, ev);
  el.hidden = false;
}

// ---------- clock & meeting countdown ----------
// Count only accepted meetings and the additional groups chosen in Settings.
function countsForClock(ev, include) {
  if (ev.isAllDay || ev.isCancelled || ev.response === "Declined" || ev.showAs === "Free" || ev.isInsightsBlock) return false;
  if (ev.isOrganizer) return include !== "accepted";
  if (ev.response === "Accepted") return true;
  return include === "tentative" &&
    (ev.response === "TentativelyAccepted" || ev.response === "NotResponded" || ev.showAs === "Tentative");
}

// A short top dock gives priority to the existing controls and Up Next.
function clockShown() {
  return state.clock.on && !state.settingsOpen && !state.mini && !(state.dock.side === "top" && innerHeight < 216);
}

// Reuse the calendar response when it includes today. For distant weeks fetch just today,
// once per completed refresh. The previous countdown stays visible but fails canJoin's version check.
async function loadClockDay(day, version) {
  const previous = state.clockWindow;
  const keep = previous && previous.version !== version;
  const request = { ...day, version, events: keep ? previous.events : [] };
  state.clockWindow = request;
  try {
    const data = await load(day.start, day.end, "today");
    if (state.clockWindow !== request || state.refreshVersion !== version) return;
    request.events = data.events.map(parseEvent);
    // Keep verified meetings usable and warn once until a complete refresh succeeds.
    request.incomplete = !!(data.isPartial || data.failedCalendars?.length);
    if (request.incomplete && !previous?.incomplete && state.clock.on) {
      toast("The countdown may miss meetings. Check Outlook.");
    }
  } catch {
    if (state.clockWindow !== request || state.refreshVersion !== version) return;
    request.events = [];
    toast("Couldn't refresh the meeting countdown.");
  }
  renderClock();
  renderUpNext();
}

function clockWindow(now) {
  const win = state.clockWindow;
  if (state.loadedAt && !state.loading && state.error === null &&
      (win?.version !== state.refreshVersion || now < win.start || now >= win.end)) {
    const start = startOfDay(new Date(now));
    loadClockDay({ start, end: addDays(start, 1) }, state.refreshVersion);
  }
  return state.clockWindow;
}

// The earliest upcoming meeting takes priority over a running one once it enters the countdown.
function clockMeeting(now, c, wall) {
  const win = clockWindow(now);
  if (!win) return { wakeAt: wall };
  let next, running;
  // Anything later cannot enter the countdown before the next wall-clock tick.
  const horizon = wall + c.before * 60000;
  const since = c.after === "since" ? now - c.afterMinutes * 60000 : -Infinity;
  for (const ev of win.events) {
    if (ev.e <= now || ev.s > horizon || ev.s >= win.end || !countsForClock(ev, c.include)) continue;
    if (ev.s > now) {
      if (!next || ev.s < next.s) next = ev;
    } else if (c.after !== "off" && ev.s > since && (!running || ev.s > running.s)) running = ev;
  }
  const entry = next ? next.s - c.before * 60000 : Infinity;
  return entry <= now ? { ev: next, wakeAt: +next.s } : { ev: running, wakeAt: entry };
}

// Meetings need not start on a whole minute. Track the next change relative to the
// meeting as well as the wall clock, including entry when only the time is showing.
function clockFrame(now, c) {
  const minute = 60000;
  const step = c.seconds ? 1000 : minute;
  const wall = now + step - now % step;
  if (!c.before && c.after === "off") return { wakeAt: wall };
  const { ev, wakeAt } = clockMeeting(now, c, wall);
  if (!ev) return { wakeAt: Math.min(wall, wakeAt) };
  const phase = ev.s > now ? "before" : c.after;
  const ms = phase === "until" ? ev.e - now : Math.abs(ev.s - now);
  const stage = phase === "since" || ms <= c.nowAt * minute ? "now" : ms <= c.soonAt * minute ? "soon" : "normal";
  const unit = c.countdownSeconds || ms <= minute ? 1000 : minute;
  const change = phase === "since" ? unit - ms % unit : ms % unit || unit;
  return { cd: { ev, phase, ms, stage }, wakeAt: Math.min(wall, wakeAt, +ev.e, now + change) };
}

// Round time remaining up and elapsed time down. Build both labels from the same amount.
function countdownText({ phase, ms }, seconds) {
  const precise = seconds || ms < 60000;
  const round = phase === "since" ? Math.floor : Math.ceil;
  const n = round(ms / (precise ? 1000 : 60000));
  const amount = precise ? `${Math.floor(n / 60)}:${pad(n % 60)}` : String(n);
  const duration = precise ? amount : `${amount} min`;
  const unit = precise ? "" : "min";
  if (phase === "until") return { digits: amount, unit: precise ? "left" : "min left", label: `ends in ${duration}` };
  if (phase === "since") return { digits: "+" + amount, unit, label: `started ${duration} ago` };
  return { digits: "−" + amount, unit, label: `starts in ${duration}` };
}

let clockFmt = null, clockFmtKey = "";
// The time in big digits with any AM/PM set apart, so the period can sit small beside them.
function clockTime(d) {
  const { hours, seconds } = state.clock, key = `${hours}|${seconds}`;
  if (key !== clockFmtKey) {
    clockFmt = fmt({ hour: "numeric", minute: "2-digit", second: seconds ? "2-digit" : undefined,
      hour12: hours === "system" ? undefined : hours === "12" });
    clockFmtKey = key;
  }
  const parts = clockFmt.formatToParts(d);
  const digits = parts.filter((p) => p.type !== "dayPeriod").map((p) => p.value).join("").trim();
  const unit = parts.find((p) => p.type === "dayPeriod")?.value || "";
  return { digits, unit, formatted: unit ? `${digits} ${unit}` : digits };
}

const setText = (el, text) => { if (el && el.textContent !== text) el.textContent = text; };

function buildClockFace(key, cd) {
  const part = (name) => h("span", { class: "clock-" + name });
  const main = part("main"), unit = part("unit");
  const digits = h("span", { class: "clock-digits" }, main, unit);
  if (!cd) return { key, main, unit, face: h("div", { class: "clock-face" }, digits) };

  const time = part("time"), subject = part("subject");
  const action = h("span", { class: "clock-join", "aria-hidden": "true" }, icon("video"), "Join");
  const view = { key, main, unit, time, subject, action };
  view.face = h("button", { class: "clock-face", type: "button",
    onclick: () => view.ev.joinUrl ? join(view.ev) : openEvent(view.ev) },
    digits, h("span", { class: "clock-meta" }, time, subject, action));
  return view;
}

let clockView = null, clockTimer = 0;
function clockTick() {
  clockTimer = 0;
  const wasCounting = !!clockView?.ev;
  renderClock();
  if (wasCounting !== !!clockView?.ev) renderUpNext();
}

// The same meeting can acquire a new subject or link on refresh. Keep the click target
// tied to the event on screen until the next render.
function updateClockMeeting(view, ev, time, label) {
  const { face } = view;
  setText(view.time, time);
  if (view.ev !== ev) {
    view.ev = ev;
    view.subject.replaceChildren(...[sensitivityIcon(ev), ev.subject].filter(Boolean));
    view.action.hidden = !ev.joinUrl;
    attachTooltip(face, ev);
  }
  face.disabled = !!ev.joinUrl && !canJoin(ev);
  const title = ev.subject + (isSensitive(ev) ? `, ${ev.sensitivity}` : "");
  face.setAttribute("aria-label", `${ev.joinUrl ? "Join" : "Open"} ${title}, ${label}`);
}

function renderClock() {
  clearTimeout(clockTimer);
  clockTimer = 0;
  const el = $("clock"), c = state.clock;
  const now = new Date(), shown = clockShown();
  const { cd, wakeAt } = shown ? clockFrame(now.getTime(), c) : {};
  const key = cd ? `${cd.ev.id}|${cd.ev.start}|${cd.phase}` : "clock";
  if (clockView && (!shown || key !== clockView.key)) {
    if (ttTarget === clockView.face) hideTooltip();
    clockView = null;
    if (!shown) el.replaceChildren();
  }

  // Keep the correct palette for the Settings color pickers even while hidden.
  const stage = cd?.stage || "normal";
  const size = state.dock.side === "top" && innerHeight < 256 ? "compact" : c.size;
  const cls = ["clock", size, c.display === "led" && "led", `stage-${stage}`, cd && "counting",
    cd && c[`${stage}Flash`] && "flash"].filter(Boolean).join(" ");
  if (el.className !== cls) el.className = cls;
  el.hidden = !shown;
  if (!shown) return;

  if (!clockView) {
    clockView = buildClockFace(key, cd);
    el.replaceChildren(clockView.face);
  }
  const time = clockTime(now), text = cd ? countdownText(cd, c.countdownSeconds) : time;
  setText(clockView.main, text.digits);
  setText(clockView.unit, text.unit);
  if (cd) updateClockMeeting(clockView, cd.ev, time.formatted, text.label);
  el.style.setProperty("--clock-color", c[`${stage}Color`] || `var(--clock-${stage})`);

  // Aim just past the boundary even when rendering took a few milliseconds.
  clockTimer = setTimeout(clockTick, Math.max(0, wakeAt - Date.now()) + 5);
}

// ---------- tooltips ----------
let ttTimer = 0, ttTarget = null;

function hideTooltip() {
  clearTimeout(ttTimer);
  ttTimer = 0;
  if (ttTarget) {
    ttTarget.removeAttribute("aria-describedby");
    ttTarget = null;
  }
  $("tooltip").hidden = true;
}

function showTooltip(target, ev) {
  clearTimeout(ttTimer);
  ttTimer = 0;
  if (!target || !target.isConnected || !$("menu").hidden) return;
  if (ttTarget && ttTarget !== target) ttTarget.removeAttribute("aria-describedby");
  ttTarget = target;
  target.setAttribute("aria-describedby", "tooltip");

  const el = $("tooltip");
  const s = statusClasses(ev).find((c) => c !== "past");
  const status = s ? s[0].toUpperCase() + s.slice(1) : null;
  const [subject, starts, ends, ...extra] = eventTooltip(ev).split("\n");
  el.style.setProperty("--accent", colorVars(ev)["--accent"]);
  el.replaceChildren(h("div", { class: "tt-head" },
    h("div", { class: "tt-bar" }),
    h("div", { class: "tt-content" },
      h("div", { class: "tt-subject" }, subject),
      h("div", { class: "tt-time" }, h("span", null, starts), status ? h("span", { class: "tt-status" }, status) : null),
      h("div", { class: "tt-time" }, h("span", null, ends)),
      extra.length ? h("div", { class: "tt-meta" }, ...extra.map((x) => h("span", null, x))) : null)));

  el.hidden = false;
  const tr = target.getBoundingClientRect();
  const scroller = target.closest("#scroller");
  const sr = scroller && scroller.getBoundingClientRect();
  const trTop = sr ? Math.max(tr.top, sr.top) : tr.top;
  const trBottom = sr ? Math.min(tr.bottom, sr.bottom) : tr.bottom;
  const tip = el.getBoundingClientRect();
  const gap = 8, margin = 8;
  const minTop = sr ? sr.top + margin : margin;

  let pos = "bottom";
  let top = trBottom + gap;
  if (top + tip.height > innerHeight - margin) {
    const above = trTop - gap - tip.height;
    if (above >= minTop || above > innerHeight - margin - (trBottom + gap)) {
      pos = "top";
      top = Math.max(minTop, above);
    } else {
      top = Math.max(minTop, innerHeight - margin - tip.height);
    }
  }

  const centerX = tr.left + tr.width / 2;
  const left = Math.max(margin, Math.min(centerX - tip.width / 2, innerWidth - margin - tip.width));
  const arrowX = Math.max(14, Math.min(tip.width - 14, centerX - left));

  el.dataset.pos = pos;
  el.style.left = left + "px";
  el.style.top = top + "px";
  el.style.setProperty("--arrow-x", arrowX + "px");
}

function scheduleTooltip(target, ev) {
  clearTimeout(ttTimer);
  ttTimer = 0;
  if (!$("menu").hidden) return;
  ttTimer = setTimeout(() => { ttTimer = 0; showTooltip(target, ev); }, 350);
}

function attachTooltip(el, ev) {
  el._ttEvent = ev;
  if (el._ttBound) return el;
  el._ttBound = true;
  el.addEventListener("mouseover", (e) => {
    if (e.target.closest(".join")) { hideTooltip(); return; }
    if (ttTarget !== el && !ttTimer) scheduleTooltip(el, el._ttEvent);
  });
  el.addEventListener("mouseleave", () => { if (ttTarget === el || ttTimer) hideTooltip(); });
  el.addEventListener("mousedown", hideTooltip);
  el.addEventListener("focus", () => { if (el.matches(":focus-visible")) showTooltip(el, el._ttEvent); });
  el.addEventListener("blur", () => { if (ttTarget === el) hideTooltip(); });
  return el;
}

// ---------- month picker ----------
let pickerMonth = null;
function renderPicker() {
  const el = $("monthPicker");
  const first = new Date(pickerMonth.getFullYear(), pickerMonth.getMonth(), 1);
  const start = weekStart(first), today = startOfDay(new Date());
  const grid = h("div", { class: state.showWeekNumbers ? "mp-grid with-week-numbers" : "mp-grid" });
  if (state.showWeekNumbers) grid.append(h("div", { class: "dow week-column", title: "ISO week number", "aria-label": "ISO week number" }, "Wk"));
  for (let i = 0; i < 7; i++) grid.append(h("div", { class: "dow" }, fmtDow.format(addDays(start, i))));
  for (let i = 0; i < 42; i++) {
    const d = addDays(start, i);
    if (state.showWeekNumbers && i % 7 === 0) {
      const week = isoWeek(d);
      grid.append(h("div", { class: "mp-week-number week-column", title: `ISO week ${week.number}, ${week.year}`,
        "aria-label": `Week ${week.number}, ${week.year}` }, String(week.number)));
    }
    const cls = [d.getMonth() !== first.getMonth() && "other", sameDay(d, today) && "today", sameDay(d, state.selected) && "sel"].filter(Boolean).join(" ");
    grid.append(h("button", { class: cls, onclick: () => select(d), "aria-label": fmtAgendaDay.format(d) }, String(d.getDate())));
  }
  const shift = (n) => { pickerMonth = new Date(pickerMonth.getFullYear(), pickerMonth.getMonth() + n, 1); renderPicker(); };
  el.replaceChildren(h("div", { class: "mp-head" },
    h("button", { onclick: () => shift(-1), "aria-label": "Previous month" }, icon("chevL")),
    h("span", null, fmtMonthYear.format(first)),
    h("button", { onclick: () => shift(1), "aria-label": "Next month" }, icon("chevR"))), grid);
}

// ---------- actions ----------
function join(ev) {
  if (!canJoin(ev)) {
    toast("Refresh your calendar successfully before joining this meeting.");
    if (!state.loading && state.error === null && ev.version === state.refreshVersion &&
        !ev.isCancelled && ev.response !== "Declined") refresh(true);
    return;
  }
  send({ type: "join", url: ev.joinUrl });
}
// Keep the selected appointment even when Outlook is unavailable and the effective opener is Web.
const eventLink = (ev) => state.opener === "outlook" ? ev.outlookLink : ev.webLink;
function eventOpener(ev) {
  if (ev && !eventLink(ev) && !ev.id && state.opener !== "classic") return null;
  if (state.opener === "teams" && !state.teamsAvailable) return "web";
  if (state.opener === "outlook" && !state.outlookAvailable) return "web";
  return state.opener;
}
function openEvent(ev) {
  if (!ev.verifiedAt) { toast("Refresh your calendar before opening this event."); return; }
  const opener = eventOpener(ev);
  if (!opener) { toast("No link is available for this event."); return; }
  send({ type: "openEvent", opener, id: ev.id, subject: ev.subject, start: ev.start, end: ev.end, isAllDay: ev.isAllDay, webLink: eventLink(ev) });
}
function setOpener(opener) {
  state.opener = opener;
  localStorage.setItem("appointmentOpener", opener);
  if (state.settingsOpen) renderSettings(`opener-${opener}`);
}
function setKeepOpen(on, notifyHost = true) {
  state.keepOpen = on;
  try { localStorage.setItem("keepOpen", String(on)); }
  catch (err) { console.error(err); toast("Couldn't save Keep open setting."); }
  if (notifyHost) send({ type: "keepOpen", on });
  if (state.settingsOpen) renderSettings();
  if (!$("menu").hidden && state.menuKind === "more") renderMoreMenu(false);
}
function toggleKeepOpen() { setKeepOpen(!state.keepOpen); }

function toggleAllDay() {
  const show = !state.showAllDay;
  try {
    localStorage.setItem("showAllDay", String(show));
    state.showAllDay = show;
  } catch (err) {
    console.error(err);
    toast("Couldn't save all-day event visibility.");
  }
  render();
  if (state.settingsOpen) renderSettings();
}

function toggleFocusTime() {
  const show = !state.showFocusTime;
  try {
    localStorage.setItem("showFocusTime", String(show));
    state.showFocusTime = show;
  } catch (err) {
    console.error(err);
    toast("Couldn't save focus and break time visibility.");
  }
  render();
  if (state.settingsOpen) renderSettings();
}

function saveCalendarSelection(next) {
  try { localStorage.setItem("extraCalendars", JSON.stringify([...next])); }
  catch (err) { console.error(err); toast("Couldn't save calendar selection."); return false; }
  state.extraCalendars = next;
  return true;
}
function toggleCalendar(id) {
  const next = new Set(state.extraCalendars);
  next.has(id) ? next.delete(id) : next.add(id);
  if (!saveCalendarSelection(next)) return;
  if (state.snapshot) {
    state.events = [];
    state.snapshot = null;
  }
  if (state.settingsOpen) renderSettings();
  ensure(true);
}

// Save the on/off choice explicitly so a future default change preserves it.
function saveClock(patch) {
  const next = cleanClock(patch, state.clock);
  const changed = Object.entries(next).filter(([k, v]) => k === "on" || v !== CLOCK_DEFAULTS[k]);
  try { localStorage.setItem("clock", JSON.stringify(Object.fromEntries(changed))); }
  catch (err) {
    console.error(err);
    toast("Couldn't save clock settings.");
    return false;
  }
  state.clock = next;
  return true;
}

function setClock(patch) {
  if (!saveClock(patch)) return;
  renderClock();
  if (state.settingsOpen) renderSettings();
  else renderUpNext();
}

// Keep the focused input in place, including after a failed save. Thresholds can move together.
function editClockInput(key, input, value) {
  saveClock({ [key]: value });
  input.value = state.clock[key] === "" ? input.defaultValue : String(state.clock[key]);
  const group = $("settingsView").querySelector('[data-exp="clock"]');
  setText(group.querySelector(".exp-sub"), clockSummary());
  for (const stage of Object.keys(CLOCK_STAGES)) {
    setText(group.querySelector(`[data-clock-hint="${stage}"]`), clockStageHint(stage));
    const at = group.querySelector(`[data-setting="clock-${stage}At"]`);
    if (at && at !== input) at.value = String(state.clock[`${stage}At`]);
  }
}

const setDock = (side, autoHide = state.dock.autoHide) => send({ type: "dock", side, autoHide });
const setDockCompact = (on) => send({ type: "dockCompact", on });
const setTheme = (theme) => send({ type: "theme", theme });

// ---------- settings summaries & in-app Settings view ----------
const THEME_NAMES = { system: "Match Windows", light: "Light", dark: "Dark", christmas: "Christmas", pride: "Pride" };
const OPENER_NAMES = { web: "Outlook Web", outlook: "Outlook", classic: "Outlook Classic", teams: "Microsoft Teams" };

function dockShort() {
  if (!state.dock.side) return "Popup";
  return { left: "Left", right: "Right", top: state.dock.compact ? "Top · Compact" : "Top" }[state.dock.side] || "Popup";
}
function dockSummary() {
  if (!state.dock.side) return state.keepOpen ? "Floating popup · Kept open" : "Floating popup";
  const side = { left: "Docked left", right: "Docked right", top: "Docked top" }[state.dock.side];
  const mods = [state.dock.side === "top" && state.dock.compact && "Compact", state.dock.autoHide && "Auto-hide"].filter(Boolean);
  return mods.length ? `${side} · ${mods.join(" · ")}` : side;
}
function calendarsSummary() {
  const selected = state.calendars.filter((c) => c.isDefault || state.extraCalendars.has(c.id)).length;
  return selected === state.calendars.length
    ? `All ${state.calendars.length} calendars selected`
    : `${selected} of ${state.calendars.length} selected`;
}
const DAY_NAMES = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
function displaySummary() {
  const parts = [];
  if (state.showAllDay) parts.push("All-day");
  if (state.showFocusTime) parts.push("Focus");
  const first = DAY_NAMES[state.weekFirstDay], last = DAY_NAMES[(state.weekFirstDay + 6) % 7];
  parts.push(state.showWeekends ? `${first}–${last}` : "Mon–Fri");
  if (state.showWeekNumbers) parts.push("ISO weeks");
  return parts.join(" · ");
}
function clockSummary() {
  const c = state.clock;
  if (!c.on) return "Off";
  const parts = [{ system: "Windows time format", 12: "12-hour", 24: "24-hour" }[c.hours]];
  if (c.before) parts.push(`${c.before} min before`);
  if (c.after === "since") parts.push(`${c.afterMinutes} min after`);
  else if (c.after === "until") parts.push("Until end");
  if (!c.before && c.after === "off") parts.push("No countdown");
  return parts.join(" · ");
}

function clockStageHint(stage) {
  const c = state.clock;
  let when = "Before the other stages";
  if (stage === "soon") when = c.soonAt === c.nowAt ? "Skipped when Soon and Now match" : `From ${c.soonAt} min to go`;
  if (stage === "now") when = `From ${c.nowAt} min to go` + (c.after === "since" ? ", and once started" : "");
  return `${when} · ${c[`${stage}Color`] ? "Custom color" : "Theme color"}`;
}

function clockSettingsRows(switchRow) {
  const c = state.clock;
  const toggle = (key, label, hint = null, cls = "") =>
    switchRow(`clock-${key}`, label, hint, c[key], () => setClock({ [key]: !state.clock[key] }), cls);
  const show = toggle("on", "Show clock", "Counts down to your next meeting");
  if (!c.on) return [show];

  const heading = (label) => h("div", { class: "exp-block compact-bottom" }, h("span", { class: "exp-block-label" }, label));
  const caption = (label, hint, stage) => h("span", { class: "exp-row-text" }, h("span", null, label),
    hint && h("span", { class: "exp-hint", "data-clock-hint": stage }, hint));
  const choice = (key, label, cls = "") => {
    const options = CLOCK_CHOICES[key];
    const [, , hint] = options.find(([value]) => value === c[key]);
    return h("div", { class: `exp-row ${cls}`.trim() }, caption(label, hint),
      h("div", { class: "seg-bar clock-seg", role: "group", "aria-label": label },
        options.map(([value, text]) => h("button", { type: "button", "data-setting": `clock-${key}-${value}`,
          "aria-pressed": String(c[key] === value), onclick: () => setClock({ [key]: value }) }, text))));
  };
  const minutes = (key, label) => {
    const [min, max] = CLOCK_LIMITS[key];
    return [h("input", { class: "num-input", type: "number", inputmode: "numeric", min, max, step: "1",
      value: String(c[key]), "data-setting": `clock-${key}`, "aria-label": label,
      onchange: ({ target }) => editClockInput(key, target, target.value === "" ? NaN : Number(target.value)) }),
    h("span", { class: "exp-hint" }, "min")];
  };
  const numberRow = (key, label, hint, cls = "") => h("label", { class: `exp-row ${cls}`.trim() },
    caption(label, hint), h("span", { class: "exp-ctl" }, minutes(key, label)));

  const palette = getComputedStyle($("clock"));
  const stageRows = ([stage, label]) => {
    const key = `${stage}Color`, shade = palette.getPropertyValue(`--clock-${stage}`).trim();
    return [
      h("div", { class: "exp-row" }, caption(label, clockStageHint(stage), stage),
        h("span", { class: "exp-ctl" },
          stage === "normal" ? null : minutes(`${stage}At`, `${label} from, minutes`),
          h("input", { class: "color-input", type: "color", value: c[key] || shade, "data-setting": `clock-${key}`,
            "aria-label": `${label} color`, onchange: ({ target }) => editClockInput(key, target, target.value) }))),
      toggle(`${stage}Flash`, `Flash during ${label}`, null, "nested"),
    ];
  };

  return [
    show,
    choice("hours", "Time format", "nested"),
    toggle("seconds", "Show seconds", null, "nested"),
    choice("size", "Size", "nested"),
    choice("display", "Style", "nested"),
    heading("Meeting countdown"),
    choice("include", "Meetings", "after-label"),
    numberRow("before", "Before the start", "0 turns it off"),
    choice("after", "Once started"),
    c.after === "since" && numberRow("afterMinutes", "Keep counting for", "Then back to the clock", "nested"),
    toggle("countdownSeconds", "Always show seconds", "Otherwise only in the last minute"),
    heading("Colors & flashing"),
    Object.entries(CLOCK_STAGES).map(stageRows),
    h("button", { class: "exp-row interactive", type: "button", "data-setting": "clock-reset",
      onclick: () => setClock(CLOCK_STAGE_DEFAULTS) }, h("span", null, "Reset colors & flashing")),
  ];
}

function showSettings(on, returnFocus = true) {
  hideMenu();
  hideTooltip();
  const picker = $("monthPicker");
  if (on && picker && !picker.hidden) {
    picker.hidden = true;
    $("dateHeading")?.setAttribute("aria-expanded", "false");
  }
  const scroller = $("scroller");
  if (on && !state.settingsOpen && scroller) {
    state.savedScroll = { top: scroller.scrollTop || 0, left: scroller.scrollLeft || 0 };
  }
  const wasOpen = state.settingsOpen;
  state.settingsOpen = !!on;
  if (on) state.expandedSettings = new Set();
  document.body?.classList?.toggle("settings-open", state.settingsOpen);
  const el = $("settingsView");
  if (el) el.hidden = !state.settingsOpen;
  if (state.settingsOpen) {
    renderClock();
    renderSettings();
    el?.querySelector?.("button")?.focus();
  } else {
    const saved = state.savedScroll;
    state.savedScroll = null;
    render(!saved);
    if (scroller && saved) {
      scroller.scrollTop = saved.top;
      scroller.scrollLeft = saved.left;
    }
    if (wasOpen && returnFocus) $("more")?.focus();
  }
}

function toggleSettingGroup(id) {
  const opening = !state.expandedSettings.has(id);
  opening ? state.expandedSettings.add(id) : state.expandedSettings.delete(id);
  renderSettings();
  if (opening && typeof requestAnimationFrame === "function") {
    requestAnimationFrame(() => {
      const reduced = typeof matchMedia === "function" && matchMedia("(prefers-reduced-motion: reduce)").matches;
      $("settingsView")?.querySelector?.(`[data-exp="${id}"]`)?.scrollIntoView?.({
        behavior: reduced ? "auto" : "smooth", block: "nearest",
      });
    });
  }
}

function findControl(root, predicate) {
  for (const child of root?.children || []) {
    if (typeof child !== "object") continue;
    if ((child.tagName === "BUTTON" || child.tagName === "INPUT") && predicate(child)) return child;
    const found = findControl(child, predicate);
    if (found) return found;
  }
}

function renderSettings(focusKey = null) {
  const el = $("settingsView");
  if (!el || !state.settingsOpen) return;
  const active = typeof document.activeElement === "object" ? document.activeElement : null;
  const focusedCalId = !focusKey && active?.getAttribute?.("data-cal-id");
  const focused = focusKey || active?.getAttribute?.("data-setting");

  const exp = (id, ic, title, subtitle, body) => {
    const open = state.expandedSettings.has(id);
    return h("div", { class: "exp-card", "data-exp": id },
      h("button", { class: "exp-trigger", type: "button", "data-setting": `exp-${id}`,
        "aria-expanded": String(open), onclick: () => toggleSettingGroup(id) },
        h("span", { class: "exp-ico", "aria-hidden": "true" }, icon(ic)),
        h("span", { class: "exp-meta" },
          h("span", { class: "exp-title" }, title),
          h("span", { class: "exp-sub" }, subtitle)),
        icon("chevD", "exp-chev")),
      open ? h("div", { class: "exp-body" }, body) : null);
  };

  const switchRow = (key, label, hint, checked, onclick, extraCls = "") =>
    h("button", { class: "exp-row interactive" + (extraCls ? " " + extraCls : ""), type: "button",
      role: "switch", "aria-checked": String(checked), "data-setting": key, onclick },
      hint ? h("span", { class: "exp-row-text" }, h("span", null, label), h("span", { class: "exp-hint" }, hint))
        : h("span", null, label),
      h("span", { class: "sw" + (checked ? " on" : ""), "aria-hidden": "true" }));

  const stack = h("div", { class: "exp-stack" });

  // 1. Calendars (shown only when the mailbox has additional calendars)
  if (state.calendars.length > 1) {
    stack.append(exp("calendars", "cal", "Calendars", calendarsSummary(),
      state.calendars.map((c) => {
        const checked = c.isDefault || state.extraCalendars.has(c.id);
        return h("button", { class: "exp-row interactive", type: "button", role: "checkbox",
          "aria-checked": String(checked), "data-cal-id": c.id,
          disabled: c.isDefault, onclick: c.isDefault ? null : () => toggleCalendar(c.id) },
          h("span", { class: "exp-row-lead" },
            h("span", { class: "cal-swatch", style: { background: calendarColor(c) || DEFAULT_COLOR }, "aria-hidden": "true" }),
            h("span", null, c.isDefault ? `${c.name} (default)` : c.name)),
          h("span", { class: "chk-box" + (checked ? " on" : ""), "aria-hidden": "true" }, checked ? icon("check") : null));
      })));
  }

  // 2. Display & week
  stack.append(exp("display", "sliders", "Display & week", displaySummary(), [
    switchRow("all-day", "Show all-day events", null, state.showAllDay, toggleAllDay),
    switchRow("focus-time", "Show focus & break time", "Viva Insights scheduled blocks", state.showFocusTime, toggleFocusTime),
    switchRow("weekends", "Show weekends", null, state.showWeekends, toggleWeekends),
    h("div", { class: "exp-row" },
      h("span", null, "Week starts on"),
      h("div", { class: "seg-bar week-seg", role: "group", "aria-label": "Week starts on" },
        h("button", { type: "button", "data-setting": "week-system", "aria-pressed": String(state.weekStartPref === "system"),
          title: `Follow Windows (${DAY_NAMES[regional.firstDay]})`,
          "aria-label": `Follow Windows (${DAY_NAMES[regional.firstDay]})`, onclick: () => setWeekStart("system") }, "Windows"),
        h("button", { type: "button", "data-setting": "week-sun", "aria-pressed": String(state.weekStartPref === "sun"),
          onclick: () => setWeekStart("sun") }, "Sun"),
        h("button", { type: "button", "data-setting": "week-mon", "aria-pressed": String(state.weekStartPref === "mon"),
          onclick: () => setWeekStart("mon") }, "Mon"))),
    state.weekFirstDay === 1
      ? switchRow("iso-weeks", "Show ISO week numbers", "Shown on week strip and month picker",
        state.showWeekNumbers, toggleWeekNumbers, "nested") : null,
  ]));

  // 3. Clock & countdown
  stack.append(exp("clock", "clock", "Clock", clockSummary(),
    state.expandedSettings.has("clock") ? clockSettingsRows(switchRow) : null));

  // 4. Window & docking (mini-monitor placement diagrams + contextual behavior)
  const dockCard = (val, label, cls) => h("button", {
    class: "dock-diag-btn", type: "button", "data-setting": `dock-${cls}`,
    "aria-pressed": String(state.dock.side === val), onclick: () => setDock(val),
  },
    h("span", { class: "mini-screen", "aria-hidden": "true" },
      h("span", { class: `mini-win ${cls}` }), h("span", { class: "mini-taskbar" })),
    h("span", null, label));

  stack.append(exp("window", "dock", "Window & docking", dockSummary(), [
    h("div", { class: "exp-block" },
      h("span", { class: "exp-block-label" }, "Placement"),
      h("div", { class: "dock-diagram-grid", role: "group", "aria-label": "Window placement" },
        dockCard("", "Floating popup", "popup"),
        dockCard("right", "Dock right", "right"),
        dockCard("left", "Dock left", "left"),
        dockCard("top", "Dock top", "top"))),
    !state.dock.side
      ? switchRow("keep-open", "Keep popup open", "Stay visible when clicking away", state.keepOpen, toggleKeepOpen)
      : [
          state.dock.side === "top"
            ? switchRow("dock-compact", "Compact top bar", "Single 48 px row; peeks open for menus",
              state.dock.compact, () => setDockCompact(!state.dock.compact), "nested") : null,
          switchRow("dock-autohide", "Auto-hide at screen edge", "Slide open when hovering the edge",
            state.dock.autoHide, () => setDock(state.dock.side, !state.dock.autoHide), "nested"),
        ],
  ]));

  // 5. App & appearance (opener radio rows + visual theme swatches)
  const currentOpener = eventOpener();
  const openers = [
    ["web", "Opens in your default browser"],
    state.outlookAvailable && ["outlook", "Opens existing events in the app. New events open on the web."],
    ["classic", "Falls back to web if appointment isn't found"],
    state.teamsAvailable && ["teams", "Opens in the desktop Teams app"],
  ].filter(Boolean);
  const onOpenerKey = (e) => {
    const dir = e.key === "ArrowDown" || e.key === "ArrowRight" ? 1 : e.key === "ArrowUp" || e.key === "ArrowLeft" ? -1 : 0;
    if (!dir) return;
    e.preventDefault();
    const cur = openers.findIndex(([v]) => v === currentOpener);
    const next = openers[(Math.max(0, cur) + dir + openers.length) % openers.length][0];
    setOpener(next);
  };

  const themeTile = (val, label, bg, b1, b2, stripe) => h("button", {
    class: "theme-card", type: "button", "data-setting": `theme-${val}`,
    "aria-pressed": String(state.theme === val), onclick: () => setTheme(val),
  },
    h("span", { class: "theme-preview", style: { background: bg }, "aria-hidden": "true" },
      stripe ? h("span", { class: "tp-stripe", style: { background: stripe } }) : null,
      h("span", { class: "tp-b1", style: { background: b1 } }),
      h("span", { class: "tp-b2", style: { background: b2 } })),
    h("span", null, label));

  stack.append(exp("app", "palette", "App & appearance",
    `${OPENER_NAMES[currentOpener] || "Outlook Web"} · ${THEME_NAMES[state.theme] || "Match Windows"}`, [
      h("div", { class: "exp-block compact-bottom" },
        h("span", { class: "exp-block-label" }, "Open events in")),
      h("div", { role: "radiogroup", "aria-label": "Open events in", onkeydown: onOpenerKey },
        openers.map(([val, hint], idx) =>
          h("button", { class: "exp-row interactive" + (idx === 0 ? " after-label" : ""), type: "button",
            role: "radio", "aria-checked": String(currentOpener === val),
            tabindex: currentOpener === val ? "0" : "-1", "data-setting": `opener-${val}`,
            onclick: () => setOpener(val) },
            h("span", { class: "exp-row-text" }, h("span", null, OPENER_NAMES[val]), h("span", { class: "exp-hint" }, hint)),
            h("span", { class: "radio-dot" + (currentOpener === val ? " on" : ""), "aria-hidden": "true" })))),
      h("div", { class: "exp-block" },
        h("span", { class: "exp-block-label" }, "Theme"),
        h("div", { class: "theme-grid", role: "group", "aria-label": "Theme" },
          themeTile("system", "Match Windows", "linear-gradient(135deg,#f5f5f5 50%,#292929 50%)", "#479ef5", "#888"),
          themeTile("light", "Light", "#f5f5f5", "#0f6cbd", "#888"),
          themeTile("dark", "Dark", "#292929", "#479ef5", "#adadad"),
          themeTile("christmas", "Christmas", "#10261a", "#e5484d", "#a7c1ad", "repeating-linear-gradient(135deg,#e5484d 0 6px,#fff 6px 12px)"),
          themeTile("pride", "Pride", "#292929", "#479ef5", "#adadad", "linear-gradient(90deg,#e40303,#ff8c00,#ffed00,#008026,#24408e,#732982)"))),
    ]));

  const firstExp = state.calendars.length > 1 ? "exp-calendars" : "exp-display";
  el.replaceChildren(
    h("div", { class: "sp-header" },
      h("div", { class: "sp-header-left" },
        h("button", { class: "sp-back", type: "button", title: "Back to calendar", "aria-label": "Back to calendar",
          "data-setting": "back", onclick: () => showSettings(false) }, icon("chevL")),
        h("h1", null, "Settings")),
      state.expandedSettings.size > 0
        ? h("button", { class: "sp-collapse", type: "button", "data-setting": "collapse-all",
          onclick: () => { state.expandedSettings = new Set(); renderSettings(firstExp); } }, "Collapse all") : null),
    stack);

  if (focusedCalId) {
    (findControl(el, (b) => b.getAttribute?.("data-cal-id") === focusedCalId)
      || findControl(el, (b) => b.getAttribute?.("data-setting") === "exp-calendars")
      || findControl(el, (b) => b.getAttribute?.("data-setting") === "back"))?.focus();
  } else if (focused) {
    findControl(el, (b) => b.getAttribute?.("data-setting") === focused)?.focus();
  }
}

function toast(text) {
  const el = $("toast");
  el.textContent = text;
  el.hidden = false;
  clearTimeout(toast.t);
  toast.t = setTimeout(() => (el.hidden = true), 2000);
}

function positionMenu(el, x, y) {
  el.hidden = false;
  el.scrollTop = 0;
  el.style.left = "0px";
  el.style.top = "0px";
  const r = el.getBoundingClientRect();
  el.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 4)) + "px";
  el.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 4)) + "px";
}

function showMenu(x, y, items) {
  hideTooltip();
  state.menuKind = "simple";
  state.moreSub = null;
  const el = $("menu");
  el.className = "menu";
  $("more")?.setAttribute("aria-expanded", "false");
  el.replaceChildren(...items.filter(Boolean).map((it) => it === "-" ? h("hr") :
    h("button", { role: "menuitem", ...it[2], disabled: !it[1],
      onclick: it[1] && (() => { hideMenu(); it[1](); }) }, it[0])));
  if (!el.children.length) { hideMenu(); return; }
  positionMenu(el, x, y);
  el.querySelector("button")?.focus();
}

function renderMoreMenu(focus = true) {
  hideTooltip();
  const wanted = typeof focus === "string" ? focus
    : !focus && typeof document.activeElement === "object" && document.activeElement?.getAttribute?.("data-action");
  state.menuKind = "more";
  const el = $("menu");
  el.className = "menu more-menu";
  $("more")?.setAttribute("aria-expanded", "true");

  const row = ({ key, ic, label, value, chevron, sw, radio, hasPopup, onclick }) =>
    h("button", {
      class: "menu-row",
      "data-action": key,
      role: sw != null ? "menuitemcheckbox" : radio != null ? "menuitemradio" : "menuitem",
      "aria-checked": sw != null ? String(sw) : radio != null ? String(radio) : null,
      "aria-haspopup": hasPopup ? "menu" : null,
      onclick,
    },
      ic ? icon(ic, "ico") : null,
      radio != null ? h("span", { class: "radio-dot" + (radio ? " on" : ""), "aria-hidden": "true" }) : null,
      h("span", { class: "lbl" }, label),
      value ? h("span", { class: "val" }, value) : null,
      sw != null ? h("span", { class: "sw" + (sw ? " on" : ""), "aria-hidden": "true" }) : null,
      chevron ? icon("chevR", "chev") : null);

  if (state.moreSub === "docking") {
    el.replaceChildren(
      h("div", { class: "menu-head" },
        h("button", { class: "menu-back", "data-action": "dock-back", role: "menuitem",
          onclick: () => { state.moreSub = null; renderMoreMenu("docking"); } },
          icon("chevL"), "Docking")),
      ...[["", "Floating popup", "popup"], ["left", "Dock left", "dockLeft"],
        ["right", "Dock right", "dock"], ["top", "Dock top", "dockTop"]].map(([val, label, ic]) =>
        row({ key: `dock-${val || "popup"}`, ic, label, radio: state.dock.side === val, onclick: () => { setDock(val); } })),
      ...(state.dock.side ? [
        h("hr"),
        state.dock.side === "top"
          ? row({ key: "dock-compact", label: "Compact top bar", sw: state.dock.compact, onclick: () => setDockCompact(!state.dock.compact) }) : null,
        row({ key: "dock-autohide", label: "Auto-hide at edge", sw: state.dock.autoHide, onclick: () => setDock(state.dock.side, !state.dock.autoHide) }),
      ].filter(Boolean) : []));
  } else {
    const opener = eventOpener();
    el.replaceChildren(
      row({ key: "refresh", ic: "recur", label: "Refresh", onclick: () => { hideMenu(); refresh(true); } }),
      row({ key: "open-calendar", ic: "ext", label: `Open ${OPENER_NAMES[opener]}`,
        onclick: () => { hideMenu(); send({ type: "openCalendar", opener }); } }),
      h("hr"),
      row({ key: "keep-open", ic: "pin", label: "Keep open", sw: state.keepOpen, onclick: toggleKeepOpen }),
      row({ key: "docking", ic: "dock", label: "Docking", value: dockShort(), chevron: true, hasPopup: true,
        onclick: () => { state.moreSub = "docking"; renderMoreMenu(true); } }),
      h("hr"),
      row({ key: "settings", ic: "gear", label: "Settings", chevron: true, onclick: () => { hideMenu(); showSettings(true); } }),
      ...(host ? [row({ key: "app-options", label: "System tray and app options…", onclick: () => { hideMenu(); send({ type: "appOptions" }); } })] : []),
      h("hr"),
      row({ key: "updates", ic: "update", label: "Check for updates…", onclick: () => { hideMenu(); send({ type: "checkUpdates" }); } }),
      row({ key: "about", ic: "info", label: "About…", onclick: () => { hideMenu(); send({ type: "open", url: "https://github.com/shanselman/opencalendarcompanion" }); } }));
  }

  const r = $("more")?.getBoundingClientRect?.();
  positionMenu(el, r ? r.right - 244 : innerWidth - 252, r ? r.bottom + 4 : 46);
  const target = wanted && el.querySelector ? el.querySelector(`[data-action="${wanted}"]`) : null;
  if (target) target.focus();
  else if (focus === true) el.querySelector("button")?.focus();
}

function hideMenu() {
  $("menu").hidden = true;
  state.menuKind = null;
  state.moreSub = null;
  $("more")?.setAttribute("aria-expanded", "false");
}

function eventMenu(e, ev) {
  e.preventDefault();
  if (!ev.verifiedAt && !ev.hasJoin) return;
  if (needsPeek()) { const { clientX, clientY } = e; peek(() => eventMenu({ preventDefault() {}, clientX, clientY }, ev)); return; }
  const opener = eventOpener(ev);
  const app = opener === "teams" ? "Teams" : OPENER_NAMES.outlook;
  showMenu(e.clientX, e.clientY, [
    ev.hasJoin && ["Join", canJoin(ev) ? () => join(ev) : null],
    ev.hasJoin && ["Copy meeting link", canJoin(ev) ? () => {
      if (!canJoin(ev)) { toast("Refresh your calendar successfully before copying this meeting link."); return; }
      send({ type: "copy", text: ev.joinUrl }); toast("Join link copied");
    } : null],
    ev.verifiedAt && opener && [`Open in ${app}`, () => openEvent(ev)],
    ev.organizerEmail && !ev.isOrganizer && ["Email organizer", () => send({ type: "mail", to: ev.organizerEmail, subject: ev.subject })],
  ]);
}

// ---------- wiring ----------
$("today").onclick = () => { $("search").value = ""; state.query = ""; select(new Date()); };
$("prevWeek").onclick = () => select(addDays(state.selected, -7));
$("nextWeek").onclick = () => select(addDays(state.selected, 7));
$("newEvent").onclick = () => {
  // New Outlook's compose app link opens the calendar, not a blank event editor.
  const opener = eventOpener();
  send({ type: "newEvent", opener: opener === "outlook" ? "web" : opener });
};

// Compact top bar: one row while collapsed. Menus and the month picker need room, so the host briefly
// "peeks" the bar open over other windows and it folds back when the mouse leaves.
function updateMini() {
  const wasMini = state.mini;
  state.mini = state.dock.side === "top" && state.dock.compact && innerHeight < 100;
  document.body?.classList?.toggle("top-mini", state.mini);
  if (state.mini && !wasMini) {
    state.peeking = false;
    clearTimeout(unpeekTimer);
    hideMenu();
    if (state.settingsOpen) showSettings(false, false);
  }
  return wasMini !== state.mini;
}
let unpeekTimer;
const needsPeek = () => state.mini && !state.peekFailed;
function peek(then) {
  clearTimeout(unpeekTimer);
  state.peeking = true;
  send({ type: "peek", on: true });
  const started = Date.now();
  const wait = () => {
    if (!state.mini) then();
    else if (Date.now() - started < 1000) setTimeout(wait, 30);
    else {
      // The bar couldn't expand (e.g. the host refused); open it anyway rather than silently doing nothing.
      state.peekFailed = true;
      try { then(); } finally { state.peekFailed = false; }
    }
  };
  wait();
}
function unpeekSoon() {
  if (!state.peeking) return;
  clearTimeout(unpeekTimer);
  unpeekTimer = setTimeout(() => {
    state.peeking = false;
    hideMenu();
    hideTooltip();
    if (state.settingsOpen) showSettings(false, false);
    if (!$("monthPicker").hidden) $("dateHeading").click();
    send({ type: "peek", on: false });
  }, 600);
}
document.documentElement.addEventListener("mouseleave", unpeekSoon);
document.documentElement.addEventListener("mouseenter", () => clearTimeout(unpeekTimer));
$("dock").onclick = () => setDock(state.dock.side ? "" : "right");
$("disableClock").onclick = () => {
  hideTooltip();
  setClock({ on: false });
  if (!state.clock.on) {
    $("more").focus();
    toast("Clock off. Turn it back on in Settings → Clock.");
  }
};
// Drag the header (not its buttons) to move the window; moving an undocked popup turns on Keep open.
$("top").addEventListener("mousedown", (e) => {
  if (e.button === 0 && !e.target.closest("button")) send({ type: "drag" });
});
$("dateHeading").onclick = () => {
  if (needsPeek()) { peek(() => $("dateHeading").click()); return; }
  const el = $("monthPicker"), open = el.hidden;
  if (open) { pickerMonth = new Date(state.selected.getFullYear(), state.selected.getMonth(), 1); renderPicker(); }
  el.hidden = !open;
  $("dateHeading").setAttribute("aria-expanded", String(open));
};
$("viewBtn").onclick = (e) => {
  if (!$("menu").hidden) { hideMenu(); return; }
  const r = e.currentTarget.getBoundingClientRect();
  const setView = (v) => { state.view = v; localStorage.setItem("view", v); render(true); ensure(); };
  showMenu(r.left, r.bottom + 4, [["Day", () => setView("day")], ["Agenda", () => setView("agenda")]]);
};
$("more").onclick = () => {
  if (needsPeek()) { peek(() => $("more").click()); return; }
  if (!$("menu").hidden && state.menuKind === "more") { hideMenu(); return; }
  state.moreSub = null;
  renderMoreMenu(true);
};

let searchTimer;
// The top-docked timeline scrolls sideways; let a normal mouse wheel do that.
$("scroller").addEventListener("wheel", (e) => {
  if (!e.currentTarget.querySelector(".timeline") || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return;
  e.preventDefault();
  e.currentTarget.scrollLeft += e.deltaY;
}, { passive: false });
$("search").addEventListener("input", (e) => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => { state.query = e.target.value.trim(); render(true); }, 150);
});

// mousedown, not click: dragging the header starts a native move that swallows the click.
document.addEventListener("mousedown", (e) => { if (!$("menu").contains(e.target) && !e.target.closest("#viewBtn, #more")) hideMenu(); }, true);
document.addEventListener("focusin", (e) => {
  if (state.menuKind === "more" && e.target !== $("more") && !$("menu").contains(e.target)) hideMenu();
});
document.addEventListener("contextmenu", (e) => { if (!e.defaultPrevented && e.target.tagName !== "INPUT") e.preventDefault(); });
function menuFocusableItems() {
  const items = [];
  const walk = (node) => {
    for (const child of node?.children || []) {
      if (typeof child !== "object") continue;
      if (child.tagName === "BUTTON" && !child.disabled && !child.attributes?.disabled) items.push(child);
      else walk(child);
    }
  };
  walk($("menu"));
  return items;
}

document.addEventListener("keydown", (e) => {
  const inInput = e.target.tagName === "INPUT";
  if (e.ctrlKey && e.key.toLowerCase() === "f") {
    e.preventDefault();
    if (state.menuKind === "more") hideMenu();
    if (state.settingsOpen) showSettings(false, false);
    $("search").focus();
    return;
  }
  if (state.menuKind === "more") {
    const items = menuFocusableItems();
    const cur = items.indexOf(document.activeElement);
    if (e.key === "Escape") {
      e.preventDefault?.();
      if (state.moreSub) { state.moreSub = null; renderMoreMenu("docking"); }
      else {
        hideMenu();
        $("more").focus();
      }
    } else if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault?.();
      if (items.length) items[(cur < 0 ? (e.key === "ArrowDown" ? 0 : items.length - 1) : (cur + (e.key === "ArrowDown" ? 1 : -1) + items.length) % items.length)].focus();
    } else if (e.key === "Home" || e.key === "End") {
      e.preventDefault?.();
      if (items.length) items[e.key === "Home" ? 0 : items.length - 1].focus();
    } else if (e.key === "ArrowRight") {
      e.preventDefault?.();
      if (!state.moreSub && document.activeElement?.getAttribute?.("data-action") === "docking") {
        state.moreSub = "docking";
        renderMoreMenu(true);
      }
    } else if (e.key === "ArrowLeft") {
      e.preventDefault?.();
      if (state.moreSub) { state.moreSub = null; renderMoreMenu("docking"); }
    }
    return;
  }
  if (e.key === "Escape") {
    if (!$("menu").hidden) hideMenu();
    else if (state.settingsOpen) showSettings(false);
    else if (!$("tooltip").hidden) hideTooltip();
    else if (!$("monthPicker").hidden) $("dateHeading").click();
    else if (state.query || (inInput && e.target.value)) { $("search").value = ""; state.query = ""; render(true); }
    else send({ type: "hide" });
  } else if (!inInput && !state.settingsOpen && e.key === "ArrowLeft") select(stepDay(state.selected, -1));
  else if (!inInput && !state.settingsOpen && e.key === "ArrowRight") select(stepDay(state.selected, 1));
  else if (!inInput && !state.settingsOpen && e.key.toLowerCase() === "t") $("today").click();
});
$("scroller").addEventListener("scroll", hideTooltip, { passive: true });
addEventListener("blur", () => { hideTooltip(); hideMenu(); unpeekSoon(); });
dark.addEventListener("change", () => render());
addEventListener("resize", () => {
  updateMini();
  render();
  if (!$("menu").hidden && state.menuKind === "more") renderMoreMenu(false);
});

setInterval(() => {
  const now = Date.now(), delayed = now - state.lastTick >= 90000;
  state.lastTick = now;
  if (delayed || (!state.loading && now - state.loadedAt >= FRESH_FOR)) ensure(true, true);
  else render();
}, 60000);

// The first load waits for Windows' first day of the week, so it doesn't fetch one week and then another.
// If the host never answers, it goes ahead with the defaults.
awaitingRegional = !demo;
if (awaitingRegional) {
  setTimeout(() => {
    if (!awaitingRegional) return;
    awaitingRegional = false;
    ensure();
  }, 1000);
}
render(true);
send({ type: "getRegionalSettings" });
send({ type: "getOutlookAvailable" });
send({ type: "getTeamsAvailable" });
if (state.keepOpen) send({ type: "keepOpen", on: true });
ensure();

// ---------- demo data (used when opened outside the app, e.g. for screenshots) ----------
function demoData(start, end) {
  const base = startOfDay(new Date());
  const at = (d, hh, mm) => localIso(new Date(base.getFullYear(), base.getMonth(), base.getDate() + d, hh, mm));
  const ev = (d, s, e, subject, extra) => ({ id: subject + d, subject, start: at(d, ...s), end: at(d, ...e), isAllDay: false,
    isCancelled: false, showAs: "Busy", response: "Accepted", isOrganizer: false, isRecurring: false, webLink: "https://outlook.office.com/calendar/", ...extra });
  const events = [];
  for (let d = -7; d < 35; d++) {
    const dow = addDays(base, d).getDay();
    if (dow === 0 || dow === 6) continue;
    events.push(
      ev(d, [9, 0], [10, 0], "Design review", { location: "https://example.zoom.us/j/123456789", organizer: "Avery Lee", joinUrl: "https://example.zoom.us/j/123456789", category: "Green", isRecurring: true }),
      ev(d, [10, 0], [10, 30], "Team standup", { location: "Microsoft Teams Meeting", organizer: "Chris Park", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo", category: "Olive" }),
      ev(d, [10, 30], [11, 0], "drive", { organizer: "You", category: "Plum", isOrganizer: true }),
      ev(d, [11, 0], [12, 0], "Lunch with a friend", { location: "Sunrise Bagels", category: "Green", isOrganizer: true, sensitivity: "Private" }),
      ev(d, [12, 0], [15, 30], "DRIVE", { category: "Plum", isOrganizer: true }),
      ev(d, [12, 30], [13, 0], "Sync with Morgan", { location: "Microsoft Teams Meeting", organizer: "Morgan Diaz", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo2" }),
      ev(d, [12, 30], [13, 0], "Following up on the roadmap", { organizer: "Sam Rivera", category: "Red", showAs: "Tentative", response: "TentativelyAccepted" }),
      ev(d, [14, 0], [15, 0], "Quarterly planning: customer feedback and roadmap workshop", { organizer: "Jordan Kim", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo3" }),
      ev(d, [16, 0], [16, 45], "1:1", { location: "Microsoft Teams Meeting", organizer: "Taylor Morgan", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo4", category: "Purple", isRecurring: true }),
      ev(d, [8, 0], [9, 0], "Focus time", { isOrganizer: true, isInsightsBlock: true, preview: "Microsoft Viva Insights scheduled this event according to your plan and work week settings." }),
      ev(d, [15, 30], [16, 0], "Take a break", { isOrganizer: true, isInsightsBlock: true, showAs: "Free", preview: "Microsoft Viva Insights scheduled this event according to your plan and work week settings." }));
  }
  events.push({ ...ev(2, [0, 0], [0, 0], "Company holiday", { category: "Orange", showAs: "Free" }), start: at(2, 0, 0), end: at(3, 0, 0), isAllDay: true });
  if (state.extraCalendars.has("demo-personal")) {
    for (let d = -7; d < 35; d++) {
      events.push(ev(d, [7, 0], [8, 0], "Morning run", { calendarId: "demo-personal", organizer: "Personal calendar" }));
      if (addDays(base, d).getDay() === 3) events.push(ev(d, [18, 0], [19, 30], "Kids' swimming", { calendarId: "demo-personal", location: "Community pool" }));
    }
  }
  return { events: events.filter((ev) => new Date(ev.start) < end && new Date(ev.end) > start),
    categories: { Green: "Preset19", Olive: "Preset21", Plum: "Preset24", Red: "Preset15", Purple: "Preset8", Orange: "Preset2" },
    calendars: [{ id: "demo-default", name: "Calendar", isDefault: true }, { id: "demo-personal", name: "Personal (Gmail)", color: "LightTeal", isDefault: false }] };
}
