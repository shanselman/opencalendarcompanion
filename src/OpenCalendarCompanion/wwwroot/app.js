"use strict";

// ---------- host bridge ----------
const host = window.chrome && window.chrome.webview;
const demo = !host || location.search.includes("demo");
const pending = new Map();
let nextId = 1;

function send(msg) { if (host) host.postMessage(msg); }

function load(start, end) {
  if (demo) return Promise.resolve(demoData(start, end));
  const id = nextId++;
  return new Promise((resolve, reject) => {
    const timeout = setTimeout(() => {
      pending.delete(id);
      reject(new Error("Calendar refresh timed out."));
    }, 60000);
    pending.set(id, {
      resolve: (data) => { clearTimeout(timeout); resolve(data); },
      reject: (error) => { clearTimeout(timeout); reject(error); },
    });
    send({ type: "load", id, start: localIso(start), end: localIso(end), calendars: [...state.extraCalendars] });
  });
}

if (host) {
  host.addEventListener("message", (e) => {
    const m = e.data;
    if (m.type === "data" || m.type === "error") {
      const p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      m.type === "data" ? p.resolve(m) : p.reject(Object.assign(new Error(m.message), { userFacing: m.userFacing }));
    } else if (m.type === "refresh") {
      refresh(true);
    } else if (m.type === "shown") {
      onShown();
    } else if (m.type === "resumed") {
      refresh(true);
      state.lastTick = Date.now();
    } else if (m.type === "dock") {
      const wasTop = state.dock.side === "top", wasMini = state.mini;
      state.dock = { side: m.side || "", autoHide: m.autoHide === true, compact: m.compact === true };
      document.body?.classList.toggle("dock-top", state.dock.side === "top");
      updateMini();
      $("dock").setAttribute("aria-pressed", String(!!state.dock.side));
      const label = state.dock.side ? "Undock" : "Dock as sidebar";
      $("dock").title = label;
      $("dock").setAttribute("aria-label", label);
      if (wasTop !== (state.dock.side === "top") || wasMini !== state.mini) render(true);
    } else if (m.type === "theme") {
      state.theme = m.theme;
      document.documentElement.dataset.theme = m.theme;
      updateSnow();
      render();
    } else if (m.type === "teamsAvailable") {
      state.teamsAvailable = m.available === true;
    } else if (m.type === "keepOpenChanged") {
      setKeepOpen(m.on, false);
    }
  });
}

// ---------- dates ----------
const DAY = 86400000;
const startOfDay = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate());
const addDays = (d, n) => new Date(d.getFullYear(), d.getMonth(), d.getDate() + n);
const sameDay = (a, b) => a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
const weekStart = (d) => addDays(startOfDay(d), -((d.getDay() + (state.weekStartsMonday ? 6 : 0)) % 7));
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
const fmt = (opts) => new Intl.DateTimeFormat(undefined, opts);
const fmtHeading = fmt({ weekday: "long", month: "short", day: "numeric" });
const fmtTime = fmt({ hour: "numeric", minute: "2-digit" });
const fmtHour = fmt({ hour: "numeric" });
const fmtDow = fmt({ weekday: "narrow" });
const fmtMonthShort = fmt({ month: "short" });
const fmtMonthYear = fmt({ month: "long", year: "numeric" });
const fmtAgendaDay = fmt({ weekday: "long", month: "long", day: "numeric" });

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
  for (const kid of kids.flat()) if (kid != null && kid !== false) el.append(kid);
  return el;
}
const ICONS = {
  video: "M2 6.5A2.5 2.5 0 0 1 4.5 4h6A2.5 2.5 0 0 1 13 6.5v.38l2.98-1.9A1.3 1.3 0 0 1 18 6.08v7.84a1.3 1.3 0 0 1-2.02 1.1L13 13.12v.38A2.5 2.5 0 0 1 10.5 16h-6A2.5 2.5 0 0 1 2 13.5v-7Z",
  recur: "M14.6 4.9A6.5 6.5 0 0 0 3.6 8.4a.5.5 0 1 0 .98.2A5.5 5.5 0 0 1 13.9 5.6H12a.5.5 0 0 0 0 1h3a.5.5 0 0 0 .5-.5v-3a.5.5 0 0 0-1 0v1.8Zm-9.2 10.2a6.5 6.5 0 0 0 11-3.5.5.5 0 1 0-.98-.2 5.5 5.5 0 0 1-9.32 3H8a.5.5 0 0 0 0-1H5a.5.5 0 0 0-.5.5v3a.5.5 0 0 0 1 0v-1.8Z",
  chevL: "M12.35 15.85a.5.5 0 0 1-.7 0L6.15 10.35a.5.5 0 0 1 0-.7l5.5-5.5a.5.5 0 0 1 .7.7L7.21 10l5.14 5.15a.5.5 0 0 1 0 .7Z",
  chevR: "M7.65 4.15a.5.5 0 0 1 .7 0l5.5 5.5a.5.5 0 0 1 0 .7l-5.5 5.5a.5.5 0 0 1-.7-.7L12.79 10 7.65 4.85a.5.5 0 0 1 0-.7Z",
  lock: "M10 2a3 3 0 0 0-3 3v2H6a2 2 0 0 0-2 2v7a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-1V5a3 3 0 0 0-3-3Zm2 5H8V5a2 2 0 1 1 4 0v2Z",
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
const weekStartsMonday = localStorage.getItem("weekStartsMonday") === "true";
const state = {
  selected: startOfDay(new Date()),
  view: localStorage.getItem("view") === "agenda" ? "agenda" : "day",
  weekStartsMonday,
  showWeekNumbers: weekStartsMonday && localStorage.getItem("showWeekNumbers") === "true",
  opener: ["classic", "teams"].includes(localStorage.getItem("appointmentOpener")) ? localStorage.getItem("appointmentOpener") : "web",
  teamsAvailable: false,
  keepOpen: localStorage.getItem("keepOpen") === "true",
  theme: "system",
  showAllDay: localStorage.getItem("showAllDay") !== "false",
  showFocusTime: localStorage.getItem("showFocusTime") !== "false",
  showWeekends: localStorage.getItem("showWeekends") !== "false",
  range: null,          // { start, end } currently loaded
  events: [],
  isPartial: false,
  categories: {},
  calendars: [],        // every calendar in the mailbox, from the last load
  extraCalendars: new Set(readJson("extraCalendars", [])), // ids of non-default calendars to show
  loadedAt: 0,
  refreshVersion: 0,
  lastTick: Date.now(),
  loading: null,
  error: null,
  query: "",
  search: null,         // { events, loadedAt }
  lastShown: Date.now(),
  dock: { side: "", autoHide: false, compact: false }, // sidebar mode, set by the host
  mini: false, // the compact one-row top bar is showing (not peeking open)
};

function parseEvent(e) {
  return { ...e, s: new Date(e.start), e: new Date(e.end), verifiedAt: Date.now(), version: state.refreshVersion };
}

const FRESH_FOR = 5 * 60000;
function canJoin(ev) {
  return !!state.loadedAt && !state.loading && state.error === null &&
    !ev.isCancelled && ev.response !== "Declined" &&
    ev.version === state.refreshVersion && Date.now() - ev.verifiedAt < FRESH_FOR &&
    Date.now() - state.lastTick < 90000;
}

async function ensure(force = false) {
  const need = { start: weekStart(state.selected), end: addDays(weekStart(state.selected), 15) };
  const r = state.range;
  const covered = r && need.start >= r.start && need.end <= r.end;
  if (!force && covered) return;
  const range = { start: addDays(need.start, -7), end: addDays(need.start, 35) };
  const req = load(range.start, range.end);
  state.loading = req;
  state.refreshVersion++;
  state.search = null;
  state.error = null;
  hideMenu();
  showStatus(state.loadedAt ? "Refreshing calendar; Join is disabled until verified." : null);
  render(false);
  const slow = setTimeout(() => { if (state.loading === req && !state.loadedAt) showStatus("Signing in to Microsoft 365…"); }, 1500);
  try {
    const data = await req;
    if (state.loading !== req) return;
    state.range = range;
    state.events = data.events.map(parseEvent);
    state.isPartial = data.isPartial;
    state.categories = data.categories || {};
    if (Array.isArray(data.calendars) && data.calendars.length) state.calendars = data.calendars;
    state.loadedAt = Date.now();
    const failed = data.failedCalendars || [];
    if (failed.length) toast(`Couldn't load ${failed.join(", ")}.`);
  } catch (err) {
    if (state.loading !== req) return;
    state.error = err.message;
    const message = err.userFacing ? err.message : state.loadedAt ? "Couldn't refresh." : "Couldn't load your calendar.";
    showStatus(message + (state.loadedAt ? " Saved events may be out of date; Join is disabled." : ""), true);
  } finally {
    clearTimeout(slow);
    if (state.loading === req) state.loading = null;
  }
  render(!covered); // first data for this range: scroll to the right place now that events exist
}

function refresh(force) {
  ensure(force);
}

function onShown() {
  if (Date.now() - state.lastShown > 10 * 60000) select(startOfDay(new Date()), false);
  state.lastShown = Date.now();
  if (!state.loading && Date.now() - state.loadedAt > 60000) ensure(true);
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
  if (retry) el.append(" ", h("button", { type: "button", class: "status-action", onclick: () => ensure(true) }, "Try again"));
  el.hidden = false;
}

function select(day, scroll = true) {
  state.selected = startOfDay(day);
  $("monthPicker").hidden = true;
  $("dateHeading").setAttribute("aria-expanded", "false");
  render(scroll);
  ensure();
}

function setWeekStartsMonday(monday) {
  if (state.weekStartsMonday === monday) return;
  state.weekStartsMonday = monday;
  if (!monday) state.showWeekNumbers = false;
  localStorage.setItem("weekStartsMonday", String(monday));
  localStorage.setItem("showWeekNumbers", String(state.showWeekNumbers));
  render(false);
  if (!$("monthPicker").hidden) renderPicker();
  ensure();
}

function toggleWeekNumbers() {
  if (!state.weekStartsMonday) return;
  state.showWeekNumbers = !state.showWeekNumbers;
  localStorage.setItem("showWeekNumbers", String(state.showWeekNumbers));
  renderWeek();
  if (!$("monthPicker").hidden) renderPicker();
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
}

// Viva Insights books focus, break, catch-up and learning time on your own calendar. Their subjects are
// localized, but the body starts with the (untranslated) product name, so match on that instead.
function isInsightsBlock(ev) {
  return !!ev.isOrganizer && !ev.joinUrl && /\bViva Insights\b/.test(String(ev.preview || "").slice(0, 120));
}
function isEventVisible(ev) { return (state.showAllDay || !ev.isAllDay) && (state.showFocusTime || !isInsightsBlock(ev)); }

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
function render(scroll) {
  hideTooltip();
  if (!state.loading && state.error === null) {
    const partial = state.query ? state.search?.isPartial : state.isPartial;
    showStatus(partial ? "Some results are missing. Open Outlook to see the full calendar." : null, false, false);
  }
  renderHeader();
  renderWeek();
  if (state.query) renderSearch();
  else if (state.view === "agenda" && !state.mini) renderAgenda(scroll);
  else renderDay(scroll);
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
    if (ev.joinUrl && height >= 18) {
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

  const scroller = $("scroller");
  const prevScroll = scroller.scrollTop;
  scroller.replaceChildren(grid);
  if (scroll) {
    scroller.scrollTop = Math.max(0, initialHour(items, day)) * hourPx;
  } else {
    scroller.scrollTop = prevScroll;
  }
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
    if (ev.joinUrl && height >= 18 && width >= 60) {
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

  const prevScroll = scroller.scrollLeft;
  scroller.replaceChildren(grid);
  scroller.scrollLeft = scroll ? Math.max(0, initialHour(items, day)) * hourPx : prevScroll;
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

function agendaList(groups, emptyText) {
  const wrap = h("div", { class: "agenda" });
  const today = startOfDay(new Date());
  for (const [day, list] of groups) {
    if (!list.length) continue;
    const label = sameDay(day, today) ? `Today · ${fmtAgendaDay.format(day)}` : fmtAgendaDay.format(day);
    wrap.append(h("div", { class: "ag-day" + (sameDay(day, today) ? " today" : "") }, label));
    for (const ev of list) {
      const time = ev.isAllDay ? "All day" : fmtTime.format(ev.s);
      wrap.append(attachTooltip(h("div", { class: ["ag-item", ...statusClasses(ev)].join(" "), role: "button", tabindex: 0, style: colorVars(ev),
        onclick: () => openEvent(ev), oncontextmenu: (e) => eventMenu(e, ev), onkeydown: (e) => { if (e.key === "Enter") openEvent(ev); } },
        h("div", { class: "ag-time" }, time, ev.isAllDay ? null : h("div", { class: "sub" }, fmtTime.format(ev.e))),
        h("div", { class: "ag-bar" }),
        h("div", { class: "ag-body" }, h("div", { class: "t" }, sensitivityIcon(ev), ev.subject),
          details(ev).length ? h("div", { class: "sub" }, details(ev).join(" · ")) : null),
        ev.joinUrl ? joinButton(ev) : null), ev));
    }
  }
  if (!wrap.children.length) wrap.append(h("div", { class: "empty" }, emptyText));
  return wrap;
}

function renderAgenda(scroll) {
  $("allDay").replaceChildren();
  const groups = [];
  for (let i = 0; i < 14; i++) {
    const d = addDays(state.selected, i);
    groups.push([d, eventsOn(d).sort((a, b) => b.isAllDay - a.isAllDay || a.s - b.s)]);
  }
  const scroller = $("scroller"), prev = scroller.scrollTop;
  scroller.replaceChildren(agendaList(groups, "Nothing scheduled yet"));
  scroller.scrollTop = scroll ? 0 : prev;
}

async function renderSearch() {
  $("allDay").replaceChildren();
  if (!state.search) {
    const today = startOfDay(new Date());
    const search = state.search = { events: null };
    const version = state.refreshVersion;
    try {
      const data = await load(addDays(today, -30), addDays(today, 90));
      if (state.search !== search) return;
      search.events = data.events.map((e) => ({ ...parseEvent(e), version }));
      search.isPartial = data.isPartial;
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
  const el = $("upNext"), ev = state.query ? null : upcoming();
  if (!ev || ev.s - new Date() > 4 * 3600000) { el.hidden = true; return; }
  const started = ev.s <= new Date();
  el.replaceChildren(h("span", { class: "label" }, started ? "Now" : "Up next"),
    h("span", { class: "subject" }, ev.subject),
    ...(started ? [] : [h("span", { class: "when" }, `Starts in ${duration(ev.s - new Date())}`)]));
  el.onclick = () => (ev.joinUrl ? join(ev) : openEvent(ev));
  el.disabled = !!ev.joinUrl && !canJoin(ev);
  el.setAttribute("aria-label", `${ev.joinUrl ? "Join" : "Open"} ${ev.subject}`);
  attachTooltip(el, ev);
  el.hidden = false;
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
// Teams is offered only when its desktop app is installed; otherwise a saved Teams choice opens the web.
const eventOpener = () => state.opener === "teams" && !state.teamsAvailable ? "web" : state.opener;
function openEvent(ev) {
  const opener = eventOpener();
  if (opener === "web" && !ev.webLink) return;
  send({ type: "openEvent", opener, id: ev.id, subject: ev.subject, start: ev.start, end: ev.end, isAllDay: ev.isAllDay, webLink: ev.webLink });
}
function setOpener(opener) {
  state.opener = opener;
  localStorage.setItem("appointmentOpener", opener);
}
function setKeepOpen(on, notifyHost = true) {
  state.keepOpen = on;
  try { localStorage.setItem("keepOpen", String(on)); }
  catch (err) { console.error(err); toast("Couldn't save Keep open setting."); }
  if (notifyHost) send({ type: "keepOpen", on });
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
}

function toggleCalendar(id) {
  const next = new Set(state.extraCalendars);
  next.has(id) ? next.delete(id) : next.add(id);
  try { localStorage.setItem("extraCalendars", JSON.stringify([...next])); }
  catch (err) { console.error(err); toast("Couldn't save calendar selection."); return; }
  state.extraCalendars = next;
  ensure(true);
}
function calendarsMenu(x, y) {
  showMenu(x, y, state.calendars.map((c) => c.isDefault
    ? [`${c.name} (default)`, null, { role: "menuitemcheckbox", "aria-checked": "true" }]
    : [c.name, () => toggleCalendar(c.id),
      { role: "menuitemcheckbox", "aria-checked": String(state.extraCalendars.has(c.id)) }]));
}
function themeMenu(x, y) {
  showMenu(x, y, [
    ["system", "Match Windows"], ["light", "Light"], ["dark", "Dark"],
    ["christmas", "Christmas"], ["pride", "Pride"],
  ].map(([t, label]) =>
    [label, () => send({ type: "theme", theme: t }), { role: "menuitemradio", "aria-checked": String(state.theme === t) }]));
}

function toast(text) {
  const el = $("toast");
  el.textContent = text;
  el.hidden = false;
  clearTimeout(toast.t);
  toast.t = setTimeout(() => (el.hidden = true), 2000);
}

function showMenu(x, y, items) {
  hideTooltip();
  const el = $("menu");
  el.replaceChildren(...items.filter(Boolean).map((it) => it === "-" ? h("hr") :
    h("button", { role: "menuitem", ...it[2], disabled: !it[1],
      onclick: it[1] && (() => { hideMenu(); it[1](); }) }, it[0])));
  el.hidden = false;
  el.scrollTop = 0;
  el.style.left = "0px";
  el.style.top = "0px";
  const r = el.getBoundingClientRect();
  el.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 4)) + "px";
  el.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 4)) + "px";
  el.querySelector("button")?.focus();
}
function hideMenu() { $("menu").hidden = true; }

function eventMenu(e, ev) {
  e.preventDefault();
  if (needsPeek()) { const { clientX, clientY } = e; peek(() => eventMenu({ preventDefault() {}, clientX, clientY }, ev)); return; }
  showMenu(e.clientX, e.clientY, [
    ev.joinUrl && ["Join", canJoin(ev) ? () => join(ev) : null],
    ev.joinUrl && ["Copy meeting link", canJoin(ev) ? () => {
      if (!canJoin(ev)) { toast("Refresh your calendar successfully before copying this meeting link."); return; }
      send({ type: "copy", text: ev.joinUrl }); toast("Join link copied");
    } : null],
    (ev.webLink || eventOpener() !== "web") && [eventOpener() === "teams" ? "Open in Teams" : "Open in Outlook", () => openEvent(ev)],
    ev.organizerEmail && !ev.isOrganizer && ["Email organizer", () => send({ type: "mail", to: ev.organizerEmail, subject: ev.subject })],
  ]);
}

// ---------- wiring ----------
$("today").onclick = () => { $("search").value = ""; state.query = ""; select(new Date()); };
$("prevWeek").onclick = () => select(addDays(state.selected, -7));
$("nextWeek").onclick = () => select(addDays(state.selected, 7));
$("newEvent").onclick = () => send({ type: "newEvent", opener: eventOpener() });
const setDock = (side, autoHide = state.dock.autoHide) => send({ type: "dock", side, autoHide });

// Compact top bar: one row while collapsed. Menus and the month picker need room, so the host briefly
// "peeks" the bar open over other windows and it folds back when the mouse leaves.
function updateMini() {
  state.mini = state.dock.side === "top" && state.dock.compact && innerHeight < 100;
  document.body?.classList.toggle("top-mini", state.mini);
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
    if (!$("monthPicker").hidden) $("dateHeading").click();
    send({ type: "peek", on: false });
  }, 600);
}
document.documentElement.addEventListener("mouseleave", unpeekSoon);
document.documentElement.addEventListener("mouseenter", () => clearTimeout(unpeekTimer));
$("dock").onclick = () => setDock(state.dock.side ? "" : "right");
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
  const setView = (v) => { state.view = v; localStorage.setItem("view", v); render(true); };
  showMenu(r.left, r.bottom + 4, [["Day", () => setView("day")], ["Agenda", () => setView("agenda")]]);
};
$("more").onclick = (e) => {
  if (needsPeek()) { peek(() => $("more").click()); return; }
  if (!$("menu").hidden) { hideMenu(); return; }
  const r = e.currentTarget.getBoundingClientRect();
  showMenu(r.right - 220, r.bottom + 4, [
    ["Refresh", () => refresh(true)],
    ["Open Outlook Web", () => send({ type: "open", url: "https://outlook.office.com/calendar/" })],
    "-",
    ["Dock left", () => setDock("left"), { role: "menuitemradio", "aria-checked": String(state.dock.side === "left") }],
    ["Dock right", () => setDock("right"), { role: "menuitemradio", "aria-checked": String(state.dock.side === "right") }],
    ["Dock top", () => setDock("top"), { role: "menuitemradio", "aria-checked": String(state.dock.side === "top") }],
    state.dock.side === "top" && ["Compact top bar", () => send({ type: "dockCompact", on: !state.dock.compact }),
      { role: "menuitemcheckbox", "aria-checked": String(state.dock.compact) }],
    ["Auto-hide", () => setDock(state.dock.side || "right", !state.dock.autoHide),
      { role: "menuitemcheckbox", "aria-checked": String(state.dock.autoHide) }],
    state.dock.side && ["Undock", () => setDock("")],
    "-",
    ["Keep open", toggleKeepOpen, { role: "menuitemcheckbox", "aria-checked": String(state.keepOpen) }],
    host && ["System tray and app options…", () => send({ type: "appOptions" })],
    ["Show all-day events", toggleAllDay, { role: "menuitemcheckbox", "aria-checked": String(state.showAllDay) }],
    ["Show focus and break time", toggleFocusTime, { role: "menuitemcheckbox", "aria-checked": String(state.showFocusTime) }],
    state.calendars.length > 1 && ["Calendars…", () => calendarsMenu(r.right - 220, r.bottom + 4)],
    ["Start week on Sunday", () => setWeekStartsMonday(false),
      { role: "menuitemradio", "aria-checked": String(!state.weekStartsMonday) }],
    ["Start week on Monday", () => setWeekStartsMonday(true),
      { role: "menuitemradio", "aria-checked": String(state.weekStartsMonday) }],
    [state.weekStartsMonday ? "Show ISO week numbers" : "ISO week numbers require Monday",
      state.weekStartsMonday ? toggleWeekNumbers : null,
      { role: "menuitemcheckbox", "aria-checked": String(state.showWeekNumbers) }],
    ["Show weekends", toggleWeekends, { role: "menuitemcheckbox", "aria-checked": String(state.showWeekends) }],
    "-",
    ["Open in Outlook Web", () => setOpener("web"),
      { role: "menuitemradio", "aria-checked": String(eventOpener() === "web") }],
    ["Open in Outlook Classic", () => setOpener("classic"),
      { role: "menuitemradio", "aria-checked": String(eventOpener() === "classic") }],
    state.teamsAvailable && ["Open in Teams", () => setOpener("teams"),
      { role: "menuitemradio", "aria-checked": String(eventOpener() === "teams") }],
    "-",
    ["Theme…", () => themeMenu(r.right - 220, r.bottom + 4)],
    ["Check for updates…", () => send({ type: "checkUpdates" })],
    ["About…", () => send({ type: "open", url: "https://github.com/shanselman/opencalendarcompanion" })],
  ]);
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
document.addEventListener("contextmenu", (e) => { if (!e.defaultPrevented && e.target.tagName !== "INPUT") e.preventDefault(); });
document.addEventListener("keydown", (e) => {
  const inInput = e.target.tagName === "INPUT";
  if (e.key === "Escape") {
    if (!$("menu").hidden) hideMenu();
    else if (!$("tooltip").hidden) hideTooltip();
    else if (!$("monthPicker").hidden) $("dateHeading").click();
    else if (state.query || (inInput && e.target.value)) { $("search").value = ""; state.query = ""; render(true); }
    else send({ type: "hide" });
  } else if (!inInput && e.key === "ArrowLeft") select(stepDay(state.selected, -1));
  else if (!inInput && e.key === "ArrowRight") select(stepDay(state.selected, 1));
  else if (!inInput && e.key.toLowerCase() === "t") $("today").click();
  else if (e.ctrlKey && e.key.toLowerCase() === "f") { e.preventDefault(); $("search").focus(); }
});
$("scroller").addEventListener("scroll", hideTooltip, { passive: true });
addEventListener("blur", () => { hideTooltip(); hideMenu(); unpeekSoon(); });
dark.addEventListener("change", () => render());
addEventListener("resize", () => { updateMini(); render(); });

setInterval(() => {
  const now = Date.now(), delayed = now - state.lastTick >= 90000;
  state.lastTick = now;
  if (delayed || (!state.loading && now - state.loadedAt >= FRESH_FOR)) refresh(true);
  else render();
}, 60000);

render(true);
send({ type: "getTeamsAvailable" });
if (state.keepOpen) send({ type: "keepOpen", on: true });
ensure();

// ---------- demo data (used when opened outside the app, e.g. for screenshots) ----------
function demoData(start) {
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
      ev(d, [8, 0], [9, 0], "Focus time", { isOrganizer: true, preview: "Microsoft Viva Insights scheduled this event according to your plan and work week settings." }),
      ev(d, [15, 30], [16, 0], "Take a break", { isOrganizer: true, showAs: "Free", preview: "Microsoft Viva Insights scheduled this event according to your plan and work week settings." }));
  }
  events.push({ ...ev(2, [0, 0], [0, 0], "Company holiday", { category: "Orange", showAs: "Free" }), start: at(2, 0, 0), end: at(3, 0, 0), isAllDay: true });
  if (state.extraCalendars.has("demo-personal")) {
    for (let d = -7; d < 35; d++) {
      events.push(ev(d, [7, 0], [8, 0], "Morning run", { calendarId: "demo-personal", organizer: "Personal calendar" }));
      if (addDays(base, d).getDay() === 3) events.push(ev(d, [18, 0], [19, 30], "Kids' swimming", { calendarId: "demo-personal", location: "Community pool" }));
    }
  }
  return { events, categories: { Green: "Preset19", Olive: "Preset21", Plum: "Preset24", Red: "Preset15", Purple: "Preset8", Orange: "Preset2" },
    calendars: [{ id: "demo-default", name: "Calendar", isDefault: true }, { id: "demo-personal", name: "Personal (Gmail)", color: "LightTeal", isDefault: false }] };
}
