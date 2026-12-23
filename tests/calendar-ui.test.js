"use strict";

const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { test } = require("node:test");
const { createContext, runInContext } = require("node:vm");

const root = join(__dirname, "..", "src", "OpenCalendarCompanion", "wwwroot");
const source = readFileSync(join(root, "app.js"), "utf8");
const html = readFileSync(join(root, "index.html"), "utf8");
const now = new Date(2026, 11, 4, 8).getTime();

// Only the DOM surface used by the calendar; rendering and event handlers run unchanged.
class Element {
  constructor(tagName = "div", doc = null) {
    this.tagName = tagName.toUpperCase();
    this._doc = doc;
    this.children = [];
    this.attributes = {};
    this.listeners = {};
    this.className = "";
    this.hidden = false;
    this.scrollTop = 0;
    this.scrollLeft = 0;
    this.clientWidth = 400;
    this.style = { setProperty() {} };
    this.classList = { add: (value) => { this.className += " " + value; } };
  }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  set textContent(value) { this.children = [String(value)]; }
  get textContent() { return this.children.map((c) => typeof c === "string" ? c : c.textContent).join(""); }
  setAttribute(name, value) { this.attributes[name] = value; }
  getAttribute(name) { return this.attributes[name] ?? null; }
  addEventListener(name, fn) { this.listeners[name] = fn; }
  getBoundingClientRect() { return { left: 0, right: 400, bottom: 30, width: 220, height: 160 }; }
  querySelector(selector) {
    const attr = /^\[([^=\]]+)="([^"]+)"\]$/.exec(selector);
    const walk = (node) => {
      for (const child of node.children || []) {
        if (typeof child !== "object") continue;
        if (attr ? child.attributes[attr[1]] === attr[2] : child.tagName === selector.toUpperCase()) return child;
        const found = walk(child);
        if (found) return found;
      }
    };
    return walk(this);
  }
  focus() { if (this._doc) this._doc.activeElement = this; }
  click() {
    const event = { target: this, currentTarget: this, stopPropagation() {} };
    this.onclick?.(event);
    this.listeners.click?.(event);
  }
}

// hostAnswers: the real host replies to getRegionalSettings straight away, and the first load waits for it.
function calendar(storage = new Map(), saveError = null, { hostAnswers = true } = {}) {
  const doc = {
    activeElement: null,
    getElementById: (id) => elements.get(id),
    createElement: (tag) => new Element(tag, doc),
    createElementNS: (_, tag) => new Element(tag, doc),
    documentElement: null,
    addEventListener: (name, fn) => { documentListeners[name] = fn; },
  };
  doc.documentElement = new Element("html", doc);
  const elements = new Map([...html.matchAll(/id="([^"]+)"/g)].map((m) => [m[1], new Element("div", doc)]));
  elements.get("menu").hidden = true;
  elements.get("settingsView").hidden = true;
  elements.get("monthPicker").hidden = true;
  const messages = [], errors = [], timers = new Map(), documentListeners = {}, windowListeners = {};
  let onMessage, timerId = 0, currentTime = now;
  const intervals = [];
  const context = createContext({
    document: doc,
    window: { chrome: { webview: {
      postMessage: (message) => messages.push(message),
      addEventListener: (_, fn) => { onMessage = fn; },
    } } },
    location: { search: "" },
    localStorage: {
      getItem: (key) => storage.get(key) ?? null,
      setItem: (key, value) => {
        if (saveError) throw saveError;
        storage.set(key, value);
      },
    },
    Date: class extends Date {
      constructor(...args) { super(...(args.length ? args : [currentTime])); }
      static now() { return currentTime; }
    },
    DOMException, URLSearchParams,
    console: { error: (...args) => errors.push(args) },
    matchMedia: () => ({ matches: false, addEventListener() {} }),
    getComputedStyle: () => ({ getPropertyValue: () => "64" }),
    addEventListener: (name, fn) => { windowListeners[name] = fn; },
    setInterval: (fn) => intervals.push(fn),
    setTimeout: (fn, delay) => { timers.set(++timerId, { fn, delay }); return timerId; },
    clearTimeout: (id) => timers.delete(id),
    innerWidth: 430, innerHeight: 700,
  });
  runInContext(source, context, { filename: "app.js" });
  if (hostAnswers) onMessage({ data: { type: "regional", firstDayOfWeek: 0 } });
  const get = (id) => elements.get(id);
  const findAttr = (root, attr, value) => {
    if (root.attributes?.[attr] === value) return root;
    for (const child of root.children || []) {
      const found = typeof child === "object" && findAttr(child, attr, value);
      if (found) return found;
    }
  };
  const menuButtons = () => {
    const out = [];
    const walk = (node) => {
      if (node.tagName === "BUTTON") out.push(node);
      for (const child of node.children || []) if (typeof child === "object") walk(child);
    };
    walk(get("menu"));
    return out;
  };
  const menuLabel = (button) => button.children.find((c) => typeof c === "object" && c.className === "lbl")?.textContent ?? button.textContent;
  const choose = (menu, label) => {
    get(menu).click();
    const button = menuButtons().find((c) => menuLabel(c) === label);
    assert.ok(button, `Expected menu item: ${label}`);
    button.click();
  };
  const findSetting = (key) => findAttr(get("settingsView"), "data-setting", key);
  const findCal = (id) => findAttr(get("settingsView"), "data-cal-id", id);
  const openSettings = (group) => {
    if (get("settingsView").hidden) choose("more", "Settings");
    if (group) {
      const trigger = findSetting(`exp-${group}`);
      assert.ok(trigger, `Expected settings expander: ${group}`);
      if (trigger.attributes["aria-expanded"] !== "true") trigger.click();
    }
  };
  const clickSetting = (group, key) => {
    openSettings(group);
    const control = findSetting(key);
    assert.ok(control, `Expected setting control: ${key}`);
    control.click();
  };
  return {
    get, doc, choose, menuButtons, menuLabel, findSetting, findCal, openSettings, clickSetting, messages, errors, storage, documentListeners, windowListeners, timers, intervals,
    setViewport: (w, h) => { context.innerWidth = w; context.innerHeight = h; },
    advance: (milliseconds) => { currentTime += milliseconds; },
    tick: () => intervals.forEach((fn) => fn()),
    receive: (data) => onMessage({ data }),
    read: (expression) => runInContext(expression, context),
    reply: async (events, request = messages.filter((m) => m.type === "load").at(-1)) => {
      onMessage({ data: { type: "data", id: request.id, events, categories: {} } });
      await Promise.resolve();
    },
    fail: async (message, request = messages.filter((m) => m.type === "load").at(-1)) => {
      onMessage({ data: { type: "error", id: request.id, message } });
      await Promise.resolve();
    },
    emit: (data) => onMessage({ data }),
    flushTimers: (delay) => {
      for (const [id, timer] of [...timers]) {
        if (timer.delay === delay) { timers.delete(id); timer.fn(); }
      }
    },
    search: (query) => {
      get("search").value = query;
      get("search").listeners.input({ target: get("search") });
      for (const [id, timer] of timers) {
        if (timer.delay === 150) { timers.delete(id); timer.fn(); }
      }
    },
  };
}

function event(subject, start, end, isAllDay = false) {
  return { id: subject, subject, start, end, isAllDay, showAs: "Busy", response: "Accepted" };
}

const allDay = event("Holiday", "2026-12-04T00:00:00", "2026-12-05T00:00:00", true);
const multiDay = event("Conference", "2026-12-03T00:00:00", "2026-12-07T00:00:00", true);
const timed = event("Team meeting", "2026-12-04T09:00:00", "2026-12-04T10:00:00");
const longTimed = event("Long shift", "2026-12-03T09:00:00", "2026-12-05T11:00:00");
const events = [allDay, multiDay, timed, longTimed];
const countClass = (element, name) => element.children.filter((c) => c.className?.split(" ").includes(name)).length;

test("Settings immediately hides and restores all-day events without changing timed events or refetching", async () => {
  const app = calendar();
  await app.reply(events);
  assert.equal(app.get("allDay").textContent, "HolidayConferenceLong shift");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  const upNext = app.get("upNext").textContent;
  assert.match(upNext, /Team meeting/);
  const cachedEvents = app.read("state.events");
  const loads = app.messages.length;
  app.get("scroller").scrollTop = 300;

  app.clickSetting("display", "all-day");
  assert.equal(app.get("allDay").textContent, "Long shift");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.get("upNext").textContent, upNext);
  assert.equal(app.get("scroller").scrollTop, 300);
  assert.equal(app.storage.get("showAllDay"), "false");

  const restarted = calendar(app.storage);
  await restarted.reply(events);
  assert.equal(restarted.get("allDay").textContent, "Long shift");
  app.clickSetting("display", "all-day");
  assert.equal(app.get("allDay").textContent, "HolidayConferenceLong shift");
  assert.equal(app.storage.get("showAllDay"), "true");
  assert.equal(app.read("state.events"), cachedEvents);
  assert.equal(app.messages.length, loads);
  const shownAgain = calendar(app.storage);
  await shownAgain.reply(events);
  assert.equal(shownAgain.get("allDay").textContent, "HolidayConferenceLong shift");
});

test("all-day-only calendars update busy dots and Agenda empty state, then restore multi-day events", async () => {
  const app = calendar();
  await app.reply([allDay, multiDay]);
  assert.equal(countClass(app.get("days"), "busy"), 3);
  app.clickSetting("display", "all-day");
  assert.equal(app.get("allDay").children.length, 0);
  assert.equal(countClass(app.get("days"), "busy"), 0);
  app.findSetting("back").click();
  app.choose("viewBtn", "Agenda");
  assert.equal(app.get("scroller").textContent, "Nothing scheduled yet");

  app.clickSetting("display", "all-day");
  assert.equal(countClass(app.get("days"), "busy"), 3);
  assert.equal(countClass(app.get("scroller").children[0], "ag-day"), 3);
  assert.match(app.get("scroller").textContent, /Holiday/);
  assert.match(app.get("scroller").textContent, /Conference/);
  app.clickSetting("display", "all-day");
  assert.equal(app.get("scroller").textContent, "Nothing scheduled yet");

  app.choose("more", "Refresh");
  await app.reply(events);
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.match(app.get("scroller").textContent, /Long shift/);
  assert.doesNotMatch(app.get("scroller").textContent, /Holiday|Conference/);
  assert.equal(countClass(app.get("days"), "busy"), 3);
});

test("a failed preference save reports the error and leaves visibility unchanged", async () => {
  const app = calendar(new Map(), new DOMException("Storage unavailable", "QuotaExceededError"));
  await app.reply(events);
  app.clickSetting("display", "all-day");
  assert.equal(app.read("state.showAllDay"), true);
  assert.equal(app.get("allDay").textContent, "HolidayConferenceLong shift");
  assert.equal(app.storage.has("showAllDay"), false);
  assert.equal(app.get("toast").hidden, false);
  assert.equal(app.get("toast").textContent, "Couldn't save all-day event visibility.");
  assert.equal(app.errors.length, 1);
});

test("Keep open is remembered and tells the window on startup", () => {
  const app = calendar();
  app.choose("more", "Keep open");
  assert.equal(app.storage.get("keepOpen"), "true");
  assert.equal(app.messages.at(-1).type, "keepOpen");
  assert.equal(app.messages.at(-1).on, true);
  const restarted = calendar(app.storage);
  assert.ok(restarted.messages.some((m) => m.type === "keepOpen" && m.on === true));
});

test("sidebar button and Docking submenu follow the host dock state", () => {
  const app = calendar();
  app.get("dock").click();
  assert.equal(app.messages.at(-1).type, "dock");
  assert.equal(app.messages.at(-1).side, "right");
  assert.equal(app.messages.at(-1).autoHide, false);

  app.receive({ type: "dock", side: "left", autoHide: true });
  assert.equal(app.get("dock").attributes["aria-pressed"], "true");
  assert.equal(app.get("dock").attributes["aria-label"], "Undock");
  app.choose("more", "Docking");
  const subLabels = app.menuButtons().map(app.menuLabel);
  assert.deepEqual(subLabels, ["Docking", "Floating popup", "Dock left", "Dock right", "Dock top", "Auto-hide at edge"]);
  app.menuButtons().find((b) => app.menuLabel(b) === "Floating popup").click();
  assert.equal(app.messages.at(-1).type, "dock");
  assert.equal(app.messages.at(-1).side, "");
  assert.equal(app.messages.at(-1).autoHide, true);
});

test("Teams is offered only when installed, and a saved Teams choice falls back to the web", () => {
  const app = calendar(new Map([["appointmentOpener", "teams"]]));
  app.openSettings("app");
  assert.equal(app.findSetting("opener-teams"), undefined);
  app.findSetting("back").click();
  app.get("newEvent").click();
  assert.equal(app.messages.at(-1).opener, "web");
  app.receive({ type: "teamsAvailable", available: true });
  app.clickSetting("app", "opener-teams");
  app.get("newEvent").click();
  assert.equal(app.messages.at(-1).opener, "teams");
});

test("More shows one calendar shortcut named for the selected event app", () => {
  const app = calendar();
  app.receive({ type: "outlookAvailable", available: true });
  app.receive({ type: "teamsAvailable", available: true });
  for (const [opener, label] of [
    ["web", "Open Outlook Web"], ["outlook", "Open Outlook"],
    ["classic", "Open Outlook Classic"], ["teams", "Open Microsoft Teams"],
  ]) {
    app.clickSetting("app", `opener-${opener}`);
    app.findSetting("back").click();
    app.get("more").click();
    const shortcuts = app.menuButtons().filter((b) => app.menuLabel(b).startsWith("Open "));
    assert.deepEqual(shortcuts.map(app.menuLabel), [label]);
    shortcuts[0].click();
    assert.equal(app.messages.at(-1).type, "openCalendar");
    assert.equal(app.messages.at(-1).opener, opener);
    assert.equal(app.get("menu").hidden, true);
  }
});

test("Outlook remembers the choice for existing events and creates events on the web", async () => {
  const app = calendar();
  assert.ok(app.messages.some((m) => m.type === "getOutlookAvailable"));
  app.receive({ type: "outlookAvailable", available: true });
  app.clickSetting("app", "opener-outlook");
  assert.equal(app.findSetting("opener-outlook").attributes["aria-checked"], "true");
  assert.match(app.findSetting("exp-app").textContent, /Outlook · /);
  app.findSetting("back").click();
  app.get("newEvent").click();
  assert.equal(app.messages.at(-1).opener, "web");

  const restarted = calendar(app.storage);
  restarted.receive({ type: "outlookAvailable", available: true });
  await restarted.reply([timed]);
  const item = findClass(restarted.get("scroller"), "event");
  item.click();
  assert.equal(restarted.messages.at(-1).type, "openEvent");
  assert.equal(restarted.messages.at(-1).opener, "outlook");
  assert.equal(restarted.messages.at(-1).id, timed.id);
  item.listeners.contextmenu({ preventDefault() {}, clientX: 0, clientY: 0 });
  restarted.menuButtons().find((b) => b.textContent === "Open in Outlook").click();
  assert.equal(restarted.messages.filter((m) => m.type === "openEvent" && m.opener === "outlook").length, 2);
});

test("a saved Outlook choice falls back to Web for an ID-only event when the app is unavailable", async () => {
  const app = calendar(new Map([["appointmentOpener", "outlook"]]));
  app.receive({ type: "outlookAvailable", available: false });
  app.openSettings("app");
  assert.equal(app.findSetting("opener-outlook"), undefined);
  assert.equal(app.findSetting("opener-web").attributes["aria-checked"], "true");
  app.findSetting("back").click();
  app.choose("more", "Open Outlook Web");
  assert.equal(app.messages.at(-1).opener, "web");
  await app.reply([{ ...timed, webLink: null }]);
  const item = findClass(app.get("scroller"), "event");
  item.click();
  assert.equal(app.messages.at(-1).type, "openEvent");
  assert.equal(app.messages.at(-1).opener, "web");
  assert.equal(app.messages.at(-1).id, timed.id);
  assert.equal(app.storage.get("appointmentOpener"), "outlook");
  app.receive({ type: "outlookAvailable", available: true });
  item.listeners.keydown({ key: "Enter" });
  assert.equal(app.messages.at(-1).opener, "outlook");
});

test("Outlook does not offer to open an event with no mailbox ID or link", async () => {
  const app = calendar(new Map([["appointmentOpener", "outlook"]]));
  app.receive({ type: "outlookAvailable", available: true });
  await app.reply([{ ...timed, id: "", webLink: null }]);
  const item = findClass(app.get("scroller"), "event");
  item.click();
  item.listeners.keydown({ key: "Enter" });
  assert.equal(app.messages.some((m) => m.type === "openEvent"), false);
  assert.equal(app.get("upNext").disabled, true);
  item.listeners.contextmenu({ preventDefault() {}, clientX: 0, clientY: 0 });
  assert.equal(app.get("menu").hidden, true);

  app.clickSetting("app", "opener-classic");
  app.findSetting("back").click();
  assert.equal(app.get("upNext").disabled, false);
  app.get("upNext").click();
  assert.equal(app.messages.at(-1).opener, "classic");
});

test("the Outlook fallback keeps the item link without changing the explicit Web destination", async () => {
  const app = calendar(new Map([["appointmentOpener", "outlook"]]));
  app.receive({ type: "outlookAvailable", available: false });
  const webLink = "https://outlook.office.com/calendar/";
  const outlookLink = webLink + "applink/item/ABC";
  await app.reply([{ ...timed, id: "ABC", webLink, outlookLink }]);
  const item = findClass(app.get("scroller"), "event");
  item.listeners.contextmenu({ preventDefault() {}, clientX: 0, clientY: 0 });
  app.menuButtons().find((b) => b.textContent.startsWith("Open in ")).click();
  assert.equal(app.messages.at(-1).webLink, outlookLink);
  app.clickSetting("app", "opener-web");
  app.findSetting("back").click();
  findClass(app.get("scroller"), "event").click();
  assert.equal(app.messages.at(-1).webLink, webLink);
});

test("search honors toggles while loading and uses the complete cached results when shown again", async () => {
  const app = calendar();
  await app.reply(events);
  app.search("holiday");
  const searchRequest = app.messages.at(-1);
  app.clickSetting("display", "all-day");
  await app.reply(events, searchRequest);
  assert.equal(app.get("scroller").textContent, 'No events match "holiday"');
  const cachedSearch = app.read("state.search.events");
  const loads = app.messages.length;

  app.clickSetting("display", "all-day");
  assert.match(app.get("scroller").textContent, /Holiday/);
  app.clickSetting("display", "all-day");
  assert.equal(app.get("scroller").textContent, 'No events match "holiday"');
  app.findSetting("back").click();
  app.search("team");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  app.search("long");
  assert.match(app.get("scroller").textContent, /Long shift/);
  assert.equal(app.read("state.search.events"), cachedSearch);
  assert.equal(app.messages.length, loads);
});

test("partial results remain usable and the warning follows the active calendar or search", async () => {
  const app = calendar();
  const reply = async (isPartial) => {
    const id = app.messages.filter((m) => m.type === "load").at(-1).id;
    app.receive({ type: "data", id, events, isPartial });
    await Promise.resolve();
  };
  await reply(true);
  const status = app.get("status");
  assert.match(status.textContent, /Some results are missing/);
  assert.equal(countClass(status, "status-spinner"), 0);
  assert.match(app.get("scroller").textContent, /Team meeting/);
  app.search("team");
  await reply(false);
  assert.equal(status.hidden, true);
  app.search("");
  assert.equal(status.hidden, false);
  app.choose("more", "Refresh");
  await reply(false);
  assert.equal(status.hidden, true);
  app.search("team");
  await reply(true);
  assert.match(status.textContent, /Open Outlook/);
  assert.match(app.get("scroller").textContent, /Team meeting/);
  app.search("");
  assert.equal(status.hidden, true);
});

test("search warns about failed calendars while preserving matches and clears the warning after recovery", async () => {
  const app = calendar();
  await app.reply(events);
  const reply = async (failedCalendars) => {
    const id = app.messages.filter((m) => m.type === "load").at(-1).id;
    app.receive({ type: "data", id, events, isPartial: false, failedCalendars });
    await Promise.resolve();
  };
  app.search("missing");
  await reply(["Shared calendar"]);
  assert.equal(app.get("scroller").textContent, 'No events match "missing"');
  assert.equal(app.get("status").hidden, false);
  assert.match(app.get("status").textContent, /Some results are missing/);
  app.search("team");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.get("status").hidden, false);
  app.search("");
  assert.equal(app.get("status").hidden, true);
  app.search("team");
  assert.equal(app.get("status").hidden, false);
  const requestCount = app.messages.length;
  app.choose("more", "Refresh");
  for (const request of app.messages.slice(requestCount).filter((m) => m.type === "load")) {
    await app.reply(events, request);
  }
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.get("status").hidden, true);
});

test("unsupported sign-in guidance is readable without hovering over the status", async () => {
  const app = calendar();
  const id = app.messages.find((m) => m.type === "load").id;
  app.receive({ type: "error", id, userFacing: true, message: "Use Outlook on the web or choose Switch account." });
  await Promise.resolve();
  assert.match(app.get("status").textContent, /Switch account/);
});

test("startup avoids duplicate loads and later refreshes show verification rather than sign-in status", async () => {
  const app = calendar();
  assert.equal(app.messages.filter((m) => m.type === "load").length, 1);
  assert.ok(findClass(app.get("scroller"), "calendar-skeleton"));
  assert.equal(countClass(app.get("status"), "status-spinner"), 1);

  // Popup shown during cold start should not fire a duplicate load.
  app.emit({ type: "shown" });
  assert.equal(app.messages.filter((m) => m.type === "load").length, 1);

  app.flushTimers(1500);
  const status = app.get("status");
  assert.equal(status.hidden, false);
  assert.equal(status.className, "status");
  assert.equal(countClass(status, "status-spinner"), 1);
  assert.match(status.textContent, /Signing in to Microsoft 365…/);

  // An empty calendar still marks initial load complete.
  await app.reply([]);
  assert.equal(status.hidden, true);
  assert.equal(findClass(app.get("scroller"), "calendar-skeleton"), undefined);
  app.choose("more", "Refresh");
  app.flushTimers(1500);
  assert.equal(status.hidden, false);
  assert.match(status.textContent, /Refreshing calendar; Join is disabled/);
  assert.doesNotMatch(status.textContent, /Signing in/);
});

function snapshot(request) {
  return { type: "snapshot", id: request.id, start: request.start, end: request.end, savedAt: new Date(now - 60000).toISOString(),
    events: [{ ...timed, hasJoin: true }, { ...allDay, isInsightsBlock: true }], categories: {}, calendars: [] };
}

test("Agenda labels missing dates instead of claiming the rest of the fortnight is empty", async () => {
  const app = calendar(new Map([["view", "agenda"]]));
  const request = app.messages.at(-1);
  app.receive({ ...snapshot(request), end: "2026-12-05T00:00:00", events: [] });
  assert.doesNotMatch(app.get("scroller").textContent, /Nothing scheduled/);
  await app.fail("Offline");
  assert.match(app.get("scroller").textContent, /not saved/i);
  app.get("status").querySelector("button").click();
  await app.reply([]);
  assert.equal(app.get("scroller").textContent, "Nothing scheduled yet");
});

test("Day distinguishes the first unsaved date from an empty saved date", async () => {
  const app = calendar();
  app.receive({ ...snapshot(app.messages.at(-1)), end: "2026-12-05T00:00:00" });
  app.get("days").children[6].click();
  assert.ok(findClass(app.get("scroller"), "calendar-skeleton"));
  await app.fail("Offline");
  assert.match(app.get("scroller").textContent, /not saved/i);
  app.get("days").children[5].click();
  assert.match(app.get("scroller").textContent, /Team meeting/);
});

test("first real meetings replace an empty evening position unless the user scrolled", async () => {
  for (const moved of [false, true]) {
    const app = calendar();
    app.advance(12 * 3600000);
    app.receive({ ...snapshot(app.messages.at(-1)), events: [] });
    const scroller = app.get("scroller");
    if (moved) scroller.scrollTop = 250;
    await app.reply([timed]);
    if (moved) assert.equal(scroller.scrollTop, 250);
    else assert.ok(scroller.scrollTop <= 9 * 64 && scroller.scrollTop >= 8 * 64);
  }
});

test("denied search discards the saved calendar and ignores its late refresh", async () => {
  const app = calendar();
  const initial = app.messages.at(-1);
  app.receive(snapshot(initial));
  app.search("team");
  app.receive({ type: "error", id: app.messages.at(-1).id, accessDenied: true, message: "Forbidden" });
  await Promise.resolve();
  app.search("");
  await app.reply([timed], initial);
  assert.equal(app.read("state.events.length"), 0);
  assert.equal(app.get("upNext").hidden, true);
  assert.match(app.get("status").textContent, /Try again/);
});

test("a failed switch offers a retry without reopening the previous account", async () => {
  const app = calendar();
  await app.reply([timed]);
  app.emit({ type: "accountReset" });
  app.emit({ type: "accountSwitchFailed" });
  assert.match(app.get("status").textContent, /Couldn't switch accounts/);
  assert.equal(countClass(app.get("status"), "status-spinner"), 0);
  app.get("status").querySelector("button").click();
  assert.equal(app.messages.at(-1).type, "retrySwitchAccount");
  app.emit({ type: "accountReset" });
  app.emit({ type: "refresh" });
  assert.equal(app.messages.at(-1).type, "retrySwitchAccount");
  app.emit({ type: "refresh", accountSwitched: true });
  await app.reply([allDay]);
  assert.equal(app.get("status").hidden, true);
  assert.equal(app.get("allDay").textContent, "Holiday");
});

test("only a complete calendar list removes obsolete selections from future requests", async () => {
  const app = calendar(new Map([["extraCalendars", '["removed","shared"]']]));
  const calendars = [{ id: "main", isDefault: true }, { id: "shared" }];
  for (const response of [{ calendars: [] }, { calendars, isPartial: true }, { calendars, failedCalendars: ["shared"] }, { calendars }]) {
    const request = app.messages.at(-1);
    assert.deepEqual([...request.calendars], ["removed", "shared"]);
    app.receive({ type: "data", id: request.id, events: [], ...response });
    await Promise.resolve();
    app.emit({ type: "refresh" });
  }
  assert.deepEqual([...app.messages.at(-1).calendars], ["shared"]);
  assert.deepEqual(JSON.parse(app.storage.get("extraCalendars")), ["shared"]);
});

for (const view of ["day", "agenda"]) {
  test(`${view} displays the snapshot without verifying it and preserves scroll through a failed refresh and retry`, async () => {
    const app = calendar(new Map([["view", view], ["showFocusTime", "false"]]));
    const request = app.messages.find((m) => m.type === "load");
    assert.equal(request.purpose, "startup");
    app.receive(snapshot(request));
    app.flushTimers(1500);
    const status = app.get("status"), scroller = app.get("scroller");
    assert.match(status.textContent, /Refreshing.*Updated/);
    assert.equal(countClass(status, "status-spinner"), 1);
    assert.match(scroller.textContent, /Team meeting/);
    assert.doesNotMatch(scroller.textContent + app.get("allDay").textContent, /Holiday/);
    assert.equal(app.read("state.verifiedRange"), null);
    assert.equal(findClass(scroller, "join").attributes.disabled, true);
    assert.equal(app.get("upNext").disabled, true);
    app.read("eventMenu({ preventDefault() {}, clientX: 0, clientY: 0 }, state.events[0])");
    assert.equal(app.menuButtons().find((b) => b.textContent === "Copy meeting link").attributes.disabled, true);
    scroller.scrollTop = 125;
    await app.fail("Offline");
    assert.match(status.textContent, /out of date/);
    assert.match(scroller.textContent, /Team meeting/);
    status.querySelector("button").click();
    assert.match(status.textContent, /Updated/);
    await app.reply([{ ...timed, subject: "Moved meeting", joinUrl: "https://teams.microsoft.com/l/meetup-join/new" }]);
    assert.equal(status.hidden, true);
    assert.doesNotMatch(scroller.textContent, /Team meeting/);
    assert.match(scroller.textContent, /Moved meeting/);
    assert.equal(scroller.scrollTop, 125);
    assert.equal(findClass(scroller, "join").attributes.disabled, undefined);
  });
}

test("a calendar access denial removes saved events even after the UI timed out", async () => {
  for (const timedOut of [false, true]) {
    const app = calendar();
    const request = app.messages.at(-1);
    app.receive(snapshot(request));
    if (timedOut) {
      app.flushTimers(60000);
      await Promise.resolve();
      assert.match(app.get("scroller").textContent, /Team meeting/);
    }
    app.receive({ type: "error", id: request.id, accessDenied: true, message: "Forbidden" });
    await Promise.resolve();
    assert.equal(app.read("state.events.length"), 0);
    assert.equal(app.get("upNext").hidden, true);
    assert.match(app.get("status").textContent, /Couldn't load your calendar.*Try again/);
  }
});

test("switching accounts clears the snapshot and ignores outstanding calendar and search replies", async () => {
  const app = calendar(new Map([["extraCalendars", '["shared"]']]));
  const first = app.messages.at(-1);
  app.receive(snapshot(first));
  app.search("team");
  const search = app.messages.at(-1);
  assert.equal(search.purpose, "search");
  app.emit({ type: "accountReset" });
  app.emit({ type: "shown" });
  assert.equal(app.messages.at(-1), search);
  assert.equal(app.get("upNext").hidden, true);
  assert.equal(app.get("allDay").textContent, "");
  app.emit({ type: "refresh", accountSwitched: true });
  const next = app.messages.at(-1);
  assert.deepEqual([...next.calendars], []);
  app.receive(snapshot(first));
  await app.reply([timed], first);
  await app.reply([timed], search);
  await app.reply([], next);
  assert.doesNotMatch(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.read("state.search"), null);
  assert.equal(app.read("state.events.length"), 0);
});

test("a superseded startup snapshot cannot replace the selected week", async () => {
  const app = calendar();
  const first = app.messages.at(-1);
  app.get("nextWeek").click();
  await app.reply([]);
  app.receive(snapshot(first));
  await app.reply([timed], first);
  assert.equal(app.read("state.events.length"), 0);
  assert.equal(app.get("status").hidden, true);
});

test("a superseded search denial cannot clear a newer view", async () => {
  const app = calendar();
  await app.reply([timed]);
  app.search("team");
  const search = app.messages.at(-1);
  app.search("");
  app.emit({ type: "refresh" });
  await app.reply([allDay]);
  app.receive({ type: "error", id: search.id, accessDenied: true, message: "Forbidden" });
  await Promise.resolve();
  assert.equal(app.get("allDay").textContent, "Holiday");
  assert.equal(app.get("status").hidden, true);
});

test("Day loads the visible week on startup and only today on wake, with selected calendars", async () => {
  const app = calendar(new Map([["extraCalendars", '["shared"]']]));
  const loads = () => app.messages.filter((m) => m.type === "load");
  const tomorrow = { ...event("Tomorrow's meeting", "2026-12-05T09:00:00", "2026-12-05T10:00:00"),
    joinUrl: "https://teams.microsoft.com/l/meetup-join/tomorrow" };
  assert.equal(loads()[0].start, "2026-11-29T00:00:00");
  assert.equal(loads()[0].end, "2026-12-06T00:00:00");
  await app.reply([timed, tomorrow]);
  app.get("days").children[0].click();
  assert.equal(loads().length, 1, "Selecting a day in the loaded week should not reload");
  app.get("days").children[5].click();
  app.emit({ type: "resumed" });
  assert.equal(loads()[1].start, "2026-12-04T00:00:00");
  assert.equal(loads()[1].end, "2026-12-05T00:00:00");
  assert.deepEqual([...loads()[1].calendars], ["shared"]);
  app.get("days").children[5].click();
  assert.equal(loads().length, 2, "Today's verification is already in flight");
  const next = { ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/next" };
  await app.reply([next]);
  app.get("upNext").click();
  assert.equal(app.messages.at(-1).url, next.joinUrl);
  app.get("days").children[5].click();
  assert.equal(loads().length, 2, "Returning to the verified day should not reload");
  assert.equal(app.read("canJoin(state.events.find((ev) => ev.id === \"Tomorrow's meeting\"))"), false);
  app.get("days").children[6].click();
  assert.equal(loads()[2].start, "2026-11-29T00:00:00");
  assert.match(app.get("scroller").textContent, /Tomorrow's meeting/);
  assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, true);
  await app.reply([tomorrow]);
  assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, undefined);
});

test("switching to Agenda loads the full 14 days from the selected date", async () => {
  const app = calendar();
  await app.reply([timed]);
  app.choose("viewBtn", "Agenda");
  const request = app.messages.filter((m) => m.type === "load").at(-1);
  assert.equal(request.start, "2026-11-29T00:00:00");
  assert.equal(request.end, "2026-12-18T00:00:00");
  await app.reply([event("Last agenda day", "2026-12-17T09:00:00", "2026-12-17T10:00:00")]);
  assert.match(app.get("scroller").textContent, /Last agenda day/);
});

test("agenda shows response and availability independently without inventing unknown statuses", async () => {
  const app = calendar();
  await app.reply([]);
  app.choose("viewBtn", "Agenda");
  const cases = [
    ["Accepted", { response: "Accepted", showAs: "Busy" }, "Response: Accepted · Show as: Busy"],
    ["Tentative", { response: "TentativelyAccepted", showAs: "Free" }, "Response: Tentatively accepted · Show as: Free"],
    ["Awaiting", { response: "NotResponded", showAs: "Tentative" }, "Response: Not responded · Show as: Tentative"],
    ["Declined", { response: "Declined", showAs: "Oof" }, "Response: Declined · Show as: Out of office"],
    ["Organizer", { isOrganizer: true, response: "Accepted", showAs: "WorkingElsewhere" }, "Show as: Working elsewhere"],
    ["No response", { response: "None", showAs: "Free", isAllDay: true }, "Show as: Free"],
    ["Unknown", { response: "Unknown", showAs: "Unknown" }, null],
    ["Missing", { response: null, showAs: null }, null],
  ];
  await app.reply(cases.map(([subject, extra]) => ({ ...timed, id: subject, subject, ...extra })));
  const rows = app.get("scroller").children[0].children.filter((child) => child.className?.split(" ").includes("ag-item"));
  for (const [subject, , expected] of cases) {
    const row = rows.find((item) => findClass(item, "t").textContent === subject);
    assert.ok(row, `Missing agenda item: ${subject}`);
    assert.equal(findClass(row, "ag-status")?.textContent ?? null, expected, subject);
  }
});

test("navigation preserves Up Next on nearby weeks and ignores superseded loads", async () => {
  const app = calendar();
  const meeting = { ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/current" };
  const loads = () => app.messages.filter((m) => m.type === "load");
  await app.reply([meeting]);
  app.get("nextWeek").click();
  const next = loads().at(-1);
  assert.equal(next.start, "2026-12-04T00:00:00");
  assert.equal(next.end, "2026-12-13T00:00:00");
  await app.reply([meeting]);
  assert.equal(app.get("upNext").disabled, false);

  app.get("nextWeek").click();
  const pending = loads().at(-1);
  app.get("prevWeek").click();
  const back = loads().at(-1);
  assert.notEqual(back.id, pending.id);
  await app.reply([meeting], back);
  await app.reply([], pending);
  assert.equal(app.get("upNext").hidden, false);
  assert.equal(app.get("upNext").disabled, false);
});

test("load failure shows an error pill with a Try again button that clears stale error on retry", async () => {
  const app = calendar();
  await app.fail("");

  const status = app.get("status");
  assert.equal(status.hidden, false);
  assert.equal(status.className, "status is-error");
  assert.equal(countClass(status, "status-spinner"), 0);
  assert.equal(status.textContent, "Couldn't load your calendar. Try again");
  const retry = status.querySelector("button");
  assert.ok(retry, "Expected Try again button");
  assert.equal(retry.attributes.type, "button");
  assert.equal(retry.textContent, "Try again");

  const beforeRetry = app.messages.length;
  retry.click();
  assert.equal(app.messages.length, beforeRetry + 1);
  assert.equal(status.textContent, "Loading calendar…");
  assert.equal(status.className, "status");

  // Reopening after a settled failed load retries once state.loading is cleared.
  await app.fail("HTTP 503");
  const beforeShown = app.messages.length;
  app.emit({ type: "shown" });
  assert.equal(app.messages.length, beforeShown + 1);
  assert.equal(status.textContent, "Loading calendar…");

  await app.reply(events);
  assert.equal(status.hidden, true);
});


test("dragging the header asks the host to move the window even before Keep open is on", () => {
  const app = calendar();
  const down = app.get("top").listeners.mousedown;
  const before = app.messages.length;
  down({ button: 2, target: { closest: () => null } });
  down({ button: 0, target: { closest: () => ({}) } });
  assert.equal(app.messages.length, before);
  down({ button: 0, target: { closest: () => null } });
  assert.equal(app.messages.at(-1).type, "drag");
});

test("a completed native drag checks Keep open without repeating the host request", () => {
  const app = calendar();
  const before = app.messages.length;
  app.receive({ type: "keepOpenChanged", on: true });
  assert.equal(app.storage.get("keepOpen"), "true");
  assert.equal(app.messages.length, before);
  app.get("more").click();
  const item = app.get("menu").children.find((c) => c.textContent === "Keep open");
  assert.equal(item.attributes["aria-checked"], "true");
});

test("menus close when the title bar is pressed, the window loses focus, or the button is clicked again", () => {
  const app = calendar();
  const menu = app.get("menu");
  menu.contains = (target) => target === menu;
  app.get("more").click();
  app.documentListeners.mousedown({ target: { closest: () => null } });
  assert.equal(menu.hidden, true);
  app.get("viewBtn").click();
  app.windowListeners.blur();
  assert.equal(menu.hidden, true);
  app.get("more").click();
  app.get("more").click();
  assert.equal(menu.hidden, true);
});

function findClass(element, name) {
  if (element.className?.split(" ").includes(name)) return element;
  for (const child of element.children || []) {
    const found = typeof child === "object" && findClass(child, name);
    if (found) return found;
  }
}

for (const change of ["moved", "cancelled", "removed"]) {
  test(`wake, failed refresh, and retry never offer the old Join link for a ${change} meeting`, async () => {
    const app = calendar();
    const old = { ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/old" };
    await app.reply([old]);
    const oldButton = findClass(app.get("scroller"), "join");
    const oldUpNext = app.get("upNext").onclick;
    oldButton.click();
    assert.equal(app.messages.at(-1).url, old.joinUrl);
    app.read("eventMenu({ preventDefault() {}, clientX: 0, clientY: 0 }, state.events[0])");
    const oldCopy = app.get("menu").children.find((c) => c.textContent === "Copy meeting link");
    const joins = () => app.messages.filter((m) => m.type === "join").length;
    const before = joins();

    app.advance(70 * 60000);
    app.emit({ type: "resumed" });
    assert.match(app.get("status").textContent, /Refreshing calendar/);
    assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, true);
    assert.equal(app.get("upNext").disabled, true);
    oldButton.click();
    oldUpNext();
    oldCopy.click();
    assert.equal(joins(), before);
    assert.equal(app.messages.filter((m) => m.type === "copy").length, 0);

    await app.fail("Network unavailable");
    assert.match(app.get("scroller").textContent, /Team meeting/);
    assert.match(app.get("status").textContent, /Couldn't refresh.*out of date; Join is disabled/);
    assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, true);
    app.read("eventMenu({ preventDefault() {}, clientX: 0, clientY: 0 }, state.events[0])");
    const menu = app.get("menu");
    assert.equal(menu.children.find((c) => c.textContent === "Join").attributes.disabled, true);
    assert.equal(menu.children.find((c) => c.textContent === "Copy meeting link").attributes.disabled, true);
    oldButton.click();
    assert.equal(joins(), before);

    app.get("status").querySelector("button").click();
    assert.match(app.get("status").textContent, /Refreshing calendar/);
    const updated = change === "moved"
      ? { ...old, start: "2026-12-04T10:30:00", end: "2026-12-04T11:30:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/new" }
      : { ...old, isCancelled: true };
    await app.reply(change === "removed" ? [] : [updated]);
    assert.equal(app.get("status").hidden, true);
    oldButton.click();
    oldUpNext();
    assert.equal(joins(), before, "Detached handlers must not reuse links from a previous refresh");
    const button = findClass(app.get("scroller"), "join");
    if (change === "moved") {
      assert.equal(button.attributes.disabled, undefined);
      button.click();
      assert.equal(app.messages.at(-1).url, updated.joinUrl);
    } else if (change === "cancelled") {
      assert.equal(button.attributes.disabled, true);
      assert.equal(app.get("upNext").hidden, true);
    } else {
      assert.equal(button, undefined);
      assert.equal(app.get("upNext").hidden, true);
    }
  });
}

test("a delayed timer catches wake even without a native resume notification", async () => {
  const app = calendar();
  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/old" }]);
  const before = app.messages.filter((m) => m.type === "load").length;
  app.advance(2 * 60000);
  app.tick();
  assert.equal(app.messages.filter((m) => m.type === "load").length, before + 1);
  assert.equal(app.get("upNext").disabled, true);
  assert.match(app.get("status").textContent, /Refreshing calendar/);
});

test("clicking a stale Join before the wake timer runs refreshes instead of joining", async () => {
  const app = calendar();
  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/old" }]);
  const button = findClass(app.get("scroller"), "join");
  app.advance(2 * 60000);
  button.click();
  assert.equal(app.messages.filter((m) => m.type === "join").length, 0);
  assert.match(app.get("status").textContent, /Refreshing calendar/);
});

test("a hung refresh times out visibly and ignores its eventual late response", async () => {
  const app = calendar();
  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/old" }]);
  app.emit({ type: "resumed" });
  const hung = app.messages.filter((m) => m.type === "load").at(-1);
  app.flushTimers(60000);
  await Promise.resolve();
  assert.match(app.get("status").textContent, /Couldn't refresh.*Join is disabled/);
  assert.equal(app.read("state.loading"), null);
  assert.equal(app.read("pending.size"), 0);
  await app.reply([], hung);
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.get("status").hidden, false);
});

test("wake supersedes an in-flight pre-sleep refresh and ignores its late success", async () => {
  const app = calendar();
  await app.reply([timed]);
  app.choose("more", "Refresh");
  const beforeSleep = app.messages.filter((m) => m.type === "load").at(-1);
  app.emit({ type: "resumed" });
  await app.fail("Offline");
  await app.reply([], beforeSleep);
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.match(app.get("status").textContent, /Couldn't refresh/);
});

test("an invalidated search cannot replace newer search results after refresh", async () => {
  const app = calendar();
  await app.reply(events);
  app.search("team");
  const oldSearch = app.messages.filter((m) => m.type === "load").at(-1);
  app.emit({ type: "resumed" });
  const requests = app.messages.filter((m) => m.type === "load");
  const refresh = requests.at(-2), search = requests.at(-1);
  await app.reply([{ ...timed, subject: "Team rescheduled" }], search);
  await app.reply([], oldSearch);
  await app.reply(events, refresh);
  assert.match(app.get("scroller").textContent, /Team rescheduled/);
});

test("regular timer ticks refresh at the five-minute freshness boundary, not earlier", async () => {
  const app = calendar();
  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/current" }]);
  for (let minute = 1; minute < 5; minute++) {
    app.advance(60000);
    app.tick();
    assert.equal(app.messages.filter((m) => m.type === "load").length, 1);
    assert.equal(app.get("upNext").disabled, false);
  }
  app.advance(60000);
  app.tick();
  const loads = app.messages.filter((m) => m.type === "load");
  assert.equal(loads.length, 2);
  assert.equal(loads[1].start, "2026-12-04T00:00:00");
  assert.equal(loads[1].end, "2026-12-05T00:00:00");
  assert.equal(app.get("upNext").disabled, true);
});

test("search failure offers an explicit retry without a request loop", async () => {
  const app = calendar();
  await app.reply(events);
  app.search("team");
  const before = app.messages.length;
  await app.fail("Offline");
  assert.match(app.get("scroller").textContent, /Couldn't search your calendar.*Try again/);
  assert.equal(app.messages.length, before);
  findClass(app.get("scroller"), "status-action").click();
  assert.ok(app.messages.length > before);
});

test("the popup opens app options without a tray icon", () => {
  const app = calendar();
  app.choose("more", "System tray and app options…");
  assert.equal(app.messages.at(-1).type, "appOptions");
  assert.equal(app.get("menu").hidden, true);
});

test("Check for updates in the three-dot menu requests an update check and closes the menu", () => {
  const app = calendar();
  app.choose("more", "Check for updates…");
  assert.equal(app.messages.at(-1).type, "checkUpdates");
  assert.equal(app.get("menu").hidden, true);
});

test("flushing a queued wake notification right before shown triggers one refresh and disables Join until verified", async () => {
  const app = calendar();
  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/old" }]);
  const before = app.messages.filter((m) => m.type === "load").length;

  // Even when less than 60s elapsed since the last load, a deferred resumed event forces a single refresh.
  app.advance(20 * 1000);
  app.emit({ type: "resumed" });
  app.emit({ type: "shown" });
  assert.equal(app.messages.filter((m) => m.type === "load").length, before + 1);
  assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, true);
  assert.equal(app.get("upNext").disabled, true);

  await app.reply([{ ...timed, joinUrl: "https://teams.microsoft.com/l/meetup-join/new" }]);
  assert.equal(findClass(app.get("scroller"), "join").attributes.disabled, undefined);
  assert.equal(app.get("upNext").disabled, false);
});

test("App & appearance offers all five themes and sends the selected theme", () => {
  const app = calendar();
  app.openSettings("app");
  const tiles = ["system", "light", "dark", "christmas", "pride"].map((id) => app.findSetting(`theme-${id}`));
  assert.deepEqual(tiles.map((t) => t.textContent), ["Match Windows", "Light", "Dark", "Christmas", "Pride"]);
  assert.equal(tiles[0].attributes["aria-pressed"], "true");
  tiles[2].click();
  assert.equal(app.messages.at(-1).type, "theme");
  assert.equal(app.messages.at(-1).theme, "dark");
});

test("three-dot menu lists its actions, drills into Docking, and steps back on Escape or Back", () => {
  const app = calendar();
  app.get("more").click();
  assert.deepEqual(app.menuButtons().map(app.menuLabel),
    ["Refresh", "Open Outlook Web", "Keep open", "Docking", "Settings", "System tray and app options…", "Check for updates…", "About…"]);

  app.menuButtons().find((b) => app.menuLabel(b) === "Docking").click();
  assert.deepEqual(app.menuButtons().map(app.menuLabel),
    ["Docking", "Floating popup", "Dock left", "Dock right", "Dock top"]);

  app.documentListeners.keydown({ key: "Escape", target: { tagName: "BUTTON" } });
  assert.equal(app.get("menu").hidden, false);
  assert.equal(app.menuLabel(app.menuButtons()[0]), "Refresh");

  app.menuButtons().find((b) => app.menuLabel(b) === "Docking").click();
  app.receive({ type: "dock", side: "top", autoHide: false, compact: false });
  assert.ok(app.menuButtons().some((b) => app.menuLabel(b) === "Compact top bar"));
  app.menuButtons()[0].click(); // Back button
  assert.equal(app.menuLabel(app.menuButtons()[0]), "Refresh");
});

test("Settings opens collapsed from menu or tray, supports independent expanders, and closes on Escape", async () => {
  const app = calendar();
  await app.reply(events);

  // Tray settings message opens Settings with all cards collapsed and hides Calendars when <= 1 calendar.
  app.receive({ type: "settings" });
  assert.equal(app.get("settingsView").hidden, false);
  assert.equal(app.findSetting("exp-calendars"), undefined);
  for (const id of ["display", "window", "app"]) {
    assert.equal(app.findSetting(`exp-${id}`).attributes["aria-expanded"], "false");
  }
  assert.equal(app.findSetting("collapse-all"), undefined);

  // Expanders open independently and Collapse all collapses them.
  app.findSetting("exp-display").click();
  app.findSetting("exp-window").click();
  assert.equal(app.findSetting("exp-display").attributes["aria-expanded"], "true");
  assert.equal(app.findSetting("exp-window").attributes["aria-expanded"], "true");
  app.findSetting("collapse-all").click();
  assert.equal(app.findSetting("exp-display").attributes["aria-expanded"], "false");
  assert.equal(app.findSetting("exp-window").attributes["aria-expanded"], "false");

  // Multi-calendar mailbox exposes the Calendars expander and keeps it open while toggling.
  app.choose("more", "Refresh");
  const req = app.messages.filter((m) => m.type === "load").at(-1);
  app.receive({
    type: "data", id: req.id, events, categories: {},
    calendars: [
      { id: "main", name: "Calendar", isDefault: true },
      { id: "personal", name: "Personal (Gmail)", color: "LightTeal", isDefault: false },
    ],
  });
  await Promise.resolve();
  app.findSetting("exp-calendars").click();
  assert.equal(app.findCal("main").attributes.disabled, true);
  assert.equal(app.findCal("personal").attributes["aria-checked"], "false");
  app.findCal("personal").click();
  assert.equal(app.get("settingsView").hidden, false);
  assert.equal(app.findCal("personal").attributes["aria-checked"], "true");
  assert.deepEqual(JSON.parse(app.storage.get("extraCalendars")), ["personal"]);

  // Escape returns to calendar without hiding the popup and restores focus to More.
  const beforeEsc = app.messages.filter((m) => m.type === "hide").length;
  app.documentListeners.keydown({ key: "Escape", target: { tagName: "BUTTON" } });
  assert.equal(app.get("settingsView").hidden, true);
  assert.equal(app.doc.activeElement, app.get("more"));
  assert.equal(app.messages.filter((m) => m.type === "hide").length, beforeEsc);
});

test("opening and closing Settings restores the calendar scroll position after display:none resets it", async () => {
  const app = calendar();
  await app.reply(events);
  app.get("scroller").scrollTop = 480;

  app.openSettings("display");
  // Simulate Chromium resetting scrollTop to 0 while main is display:none.
  app.get("scroller").scrollTop = 0;
  // Calling Settings a second time while already open must not overwrite the saved scroll with 0.
  app.receive({ type: "settings" });
  app.findSetting("back").click();

  assert.equal(app.get("settingsView").hidden, true);
  assert.equal(app.get("scroller").scrollTop, 480);
});

test("peeking at More and folding the compact bar preserve horizontal timeline scroll", async () => {
  const app = calendar();
  await app.reply(events);
  app.setViewport(1200, 48);
  app.receive({ type: "dock", side: "top", compact: true });
  const scroller = app.get("scroller");
  scroller.scrollLeft = 1500;
  app.get("more").click();
  app.setViewport(1200, 440);
  app.windowListeners.resize();
  app.flushTimers(30);
  assert.equal(app.get("menu").hidden, false);
  assert.equal(scroller.scrollLeft, 1500);

  app.doc.documentElement.listeners.mouseleave();
  app.flushTimers(600);
  app.setViewport(1200, 48);
  app.windowListeners.resize();
  assert.equal(app.get("menu").hidden, true);
  assert.equal(scroller.scrollLeft, 1500);
});

test("shrinking to compact top bar closes Settings and menus, and leaving compact cancels peeking", () => {
  const app = calendar();
  app.receive({ type: "dock", side: "top", autoHide: false, compact: false });
  app.openSettings("window");
  app.findSetting("dock-compact").click();
  assert.equal(app.messages.at(-1).type, "dockCompact");
  assert.equal(app.messages.at(-1).on, true);

  // Host shrinks window to 48 px compact bar: Settings must close so it isn't trapped in a 48 px bar.
  app.setViewport(1200, 48);
  app.receive({ type: "dock", side: "top", autoHide: false, compact: true });
  assert.equal(app.get("settingsView").hidden, true);
  assert.equal(app.get("menu").hidden, true);

  // Peeking open from compact bar, opening Settings, then docking right must cancel peeking.
  app.get("more").click();
  assert.equal(app.read("state.peeking"), true);
  app.setViewport(1200, 440);
  app.windowListeners.resize();
  app.flushTimers(30);
  app.menuButtons().find((b) => app.menuLabel(b) === "Settings").click();
  assert.equal(app.get("settingsView").hidden, false);
  app.clickSetting("window", "dock-right");
  app.setViewport(420, 700);
  app.receive({ type: "dock", side: "right", autoHide: false, compact: false });
  assert.equal(app.read("state.peeking"), false);

  app.doc.documentElement.listeners.mouseleave();
  app.flushTimers(600);
  assert.equal(app.get("settingsView").hidden, false);
});

test("in-place menu toggles keep keyboard focus and re-anchor to the More button", () => {
  const app = calendar();
  app.get("more").click();
  const keepOpen = app.menuButtons().find((b) => app.menuLabel(b) === "Keep open");
  keepOpen.focus();
  keepOpen.click();
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "keep-open");

  app.menuButtons().find((b) => app.menuLabel(b) === "Docking").click();
  app.receive({ type: "dock", side: "top", autoHide: false, compact: false });
  // Simulate #more moving horizontally after switching dock layout.
  app.get("more").getBoundingClientRect = () => ({ left: 280, right: 312, bottom: 40, width: 32, height: 32 });
  const autoHide = app.menuButtons().find((b) => app.menuLabel(b) === "Auto-hide at edge");
  autoHide.focus();
  autoHide.click();
  app.receive({ type: "dock", side: "top", autoHide: true, compact: false });
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "dock-autohide");
  assert.equal(app.get("menu").style.left, "68px");
  assert.equal(app.get("menu").style.top, "44px");
});

test("60-second ticks and resize events do not rebuild Settings DOM nodes", async () => {
  const app = calendar();
  await app.reply(events);
  app.openSettings("display");
  const firstChildBefore = app.get("settingsView").children[0];
  const switchBefore = app.findSetting("all-day");

  app.advance(60000);
  app.tick();
  app.windowListeners.resize();

  assert.equal(app.get("settingsView").children[0], firstChildBefore);
  assert.equal(app.findSetting("all-day"), switchBefore);
});

test("moving focus out of More dismisses it without taking arrow keys from Search", () => {
  const app = calendar();
  app.get("more").click();
  const search = app.get("search");
  app.get("menu").contains = (target) => app.menuButtons().includes(target);
  app.documentListeners.focusin({ target: app.doc.activeElement });
  assert.equal(app.get("menu").hidden, false);
  search.focus();
  app.documentListeners.focusin({ target: search });
  assert.equal(app.get("menu").hidden, true);
  app.documentListeners.keydown({ key: "ArrowDown", target: search });
  assert.equal(app.doc.activeElement, search);
});

test("menu keyboard navigation handles Up/Down/Right/Left/Escape/Ctrl+F without moving the calendar date", () => {
  const app = calendar();
  const initialDay = app.read("state.selected.getTime()");
  app.get("more").click();
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "refresh");

  // ArrowDown moves to Open Outlook Web -> Keep open -> Docking
  for (let i = 0; i < 3; i++) app.documentListeners.keydown({ key: "ArrowDown", target: { tagName: "BUTTON" }, preventDefault() {} });
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "docking");

  // ArrowRight opens Docking submenu instead of advancing the selected calendar day.
  app.documentListeners.keydown({ key: "ArrowRight", target: { tagName: "BUTTON" }, preventDefault() {} });
  assert.equal(app.read("state.selected.getTime()"), initialDay);
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "dock-back");

  // ArrowLeft returns to root menu with focus on Docking.
  app.documentListeners.keydown({ key: "ArrowLeft", target: { tagName: "BUTTON" }, preventDefault() {} });
  assert.equal(app.doc.activeElement.getAttribute("data-action"), "docking");

  // Ctrl+F closes the open menu and focuses Search.
  app.documentListeners.keydown({ key: "f", ctrlKey: true, target: { tagName: "BUTTON" }, preventDefault() {} });
  assert.equal(app.get("menu").hidden, true);
  assert.equal(app.doc.activeElement, app.get("search"));

  // Escape on root menu restores focus to More.
  app.get("more").click();
  app.documentListeners.keydown({ key: "Escape", target: { tagName: "BUTTON" }, preventDefault() {} });
  assert.equal(app.get("menu").hidden, true);
  assert.equal(app.doc.activeElement, app.get("more"));
});

test("compact top bar closes Settings even when dock message arrives before resize, and tray Settings cancels pending unpeek", () => {
  const app = calendar();
  // Dock message arrives while viewport is still 220 px tall, then resize shrinks to 48 px.
  app.setViewport(1200, 220);
  app.receive({ type: "dock", side: "top", autoHide: false, compact: false });
  app.openSettings("window");
  app.receive({ type: "dock", side: "top", autoHide: false, compact: true });
  assert.equal(app.get("settingsView").hidden, false);
  app.setViewport(1200, 48);
  app.windowListeners.resize();
  assert.equal(app.get("settingsView").hidden, true);

  // Peeking compact bar blurs (scheduling unpeekTimer), then tray Settings arrives while still expanded.
  app.get("more").click();
  app.setViewport(1200, 440);
  app.windowListeners.resize();
  app.flushTimers(30);
  app.windowListeners.blur();
  app.receive({ type: "settings" });
  app.flushTimers(600);
  assert.equal(app.get("settingsView").hidden, false);

  // Native resize back to 48 px without a dock message also closes Settings cleanly.
  app.setViewport(1200, 48);
  app.windowListeners.resize();
  assert.equal(app.get("settingsView").hidden, true);
});

test("open More menu repositions on resize, and opener radiogroup supports roving tabindex and arrow keys", () => {
  const app = calendar();
  app.get("more").click();
  app.menuButtons().find((b) => app.menuLabel(b) === "Docking").click();
  app.setViewport(420, 700);
  app.get("more").getBoundingClientRect = () => ({ left: 376, right: 408, bottom: 42, width: 32, height: 32 });
  app.windowListeners.resize();
  assert.equal(app.get("menu").style.left, "164px");

  // Opener radiogroup: single Tab stop + ArrowDown switches from Web to Classic and moves focus.
  app.receive({ type: "settings" });
  app.openSettings("app");
  assert.equal(app.findSetting("opener-web").attributes.tabindex, "0");
  assert.equal(app.findSetting("opener-classic").attributes.tabindex, "-1");
  const radioGroup = app.findSetting("opener-web");
  assert.ok(radioGroup);
  // Find parent radiogroup and dispatch ArrowDown
  const findRole = (node, role) => {
    if (node.attributes?.role === role) return node;
    for (const c of node.children || []) { const f = typeof c === "object" && findRole(c, role); if (f) return f; }
  };
  const rg = findRole(app.get("settingsView"), "radiogroup");
  rg.listeners.keydown({ key: "ArrowDown", preventDefault() {} });
  assert.equal(app.read("state.opener"), "classic");
  assert.equal(app.findSetting("opener-classic").attributes.tabindex, "0");
  assert.equal(app.doc.activeElement.getAttribute("data-setting"), "opener-classic");

  // Collapse all moves focus to the first expander instead of dropping focus.
  app.findSetting("collapse-all").click();
  assert.equal(app.doc.activeElement.getAttribute("data-setting"), "exp-display");
});

test("Calendars summarizes selections and keeps focus on the same calendar after a refresh", async () => {
  const app = calendar();
  await app.reply(events);
  app.openSettings();
  app.choose("more", "Refresh");
  const r1 = app.messages.filter((m) => m.type === "load").at(-1);
  app.receive({
    type: "data", id: r1.id, events, categories: {},
    calendars: [
      { id: "main", name: "Calendar", isDefault: true },
      { id: "family", name: "Family", isDefault: false },
      { id: "personal", name: "Personal", isDefault: false },
    ],
  });
  await Promise.resolve();
  assert.match(app.findSetting("exp-calendars").textContent, /1 of 3 selected/);

  app.findSetting("exp-calendars").click();
  app.findCal("family").focus();
  // Reorder calendars on a background refresh: focus must remain on Family (by id), not move to Personal.
  app.emit({ type: "refresh" });
  const r2 = app.messages.filter((m) => m.type === "load").at(-1);
  app.receive({
    type: "data", id: r2.id, events, categories: {},
    calendars: [
      { id: "main", name: "Calendar", isDefault: true },
      { id: "personal", name: "Personal", isDefault: false },
      { id: "family", name: "Family", isDefault: false },
    ],
  });
  await Promise.resolve();
  assert.equal(app.doc.activeElement.getAttribute("data-cal-id"), "family");

});

// ---------- clock & meeting countdown ----------
const clockText = (app) => findClass(app.get("clock"), "clock-digits")?.textContent || "";
const clockOn = (extra = {}) => new Map([["clock", JSON.stringify({ on: true, hours: "24", ...extra })]]);
async function withClock(events = [], options = {}, saveError = null) {
  const app = calendar(clockOn(options), saveError);
  await app.reply(events);
  return app;
}
function advanceMinutes(app, minutes) {
  app.advance(minutes * 60000);
  app.tick();
}
function changeInput(input, value) {
  input.value = value;
  input.listeners.change({ target: input });
}
const meeting = (subject, start, end, extra = {}) => ({ ...event(subject, start, end), ...extra });
const nine = meeting("Design review", "2026-12-04T09:00:00", "2026-12-04T09:30:00", { webLink: "https://outlook.office.com/calendar/item/nine" });

for (const reason of ["account reset", "access denial"]) {
  test(`${reason} removes the countdown and ignores late meetings`, async () => {
    const soon = { ...nine, start: "2026-12-04T08:04:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo" };
    const app = await withClock([soon]);
    const clock = app.get("clock");
    assert.match(clock.textContent, /Design review/);
    app.emit({ type: "refresh" });
    const pending = app.messages.at(-1);
    if (reason === "account reset") app.emit({ type: "accountReset" });
    else app.receive({ type: "error", id: pending.id, accessDenied: true, message: "Forbidden" });
    await app.reply([soon], pending);
    assert.doesNotMatch(clock.textContent, /Design review/);
    assert.equal(clock.querySelector("button"), undefined);
  });
}

test("editing clock thresholds keeps both stages ordered and their hints current without losing focus", async () => {
  const app = await withClock([], { soonAt: 3, nowAt: 5 });
  assert.equal(app.read("state.clock.nowAt"), 3, "invalid saved thresholds are repaired");
  app.openSettings("clock");
  const soon = app.findSetting("clock-soonAt"), now = app.findSetting("clock-nowAt");
  const hints = () => app.get("settingsView").textContent;
  now.focus();
  changeInput(now, "8");
  assert.equal(soon.value, "8");
  assert.equal(app.findSetting("clock-nowAt"), now);
  assert.equal(app.doc.activeElement, now);
  assert.match(hints(), /NowFrom 8 min to go/);
  changeInput(soon, "2");
  assert.equal(now.value, "2");
  assert.match(hints(), /NowFrom 2 min to go/);
  const saved = JSON.parse(app.storage.get("clock"));
  assert.equal(saved.soonAt, 2);
  assert.equal(saved.nowAt, 2);
});

test("clock color and time hints update in place, including the hidden clock's LED palette", async () => {
  const app = await withClock();
  app.read('getComputedStyle = el => ({ getPropertyValue: () => el.className.includes("led") ? "#ffb900" : "#8a5100" })');
  app.openSettings("clock");
  assert.equal(app.findSetting("clock-soonColor").getAttribute("value"), "#8a5100");
  app.clickSetting("clock", "clock-display-led");
  const color = app.findSetting("clock-soonColor"), soon = app.findSetting("clock-soonAt");
  assert.equal(color.getAttribute("value"), "#ffb900");
  changeInput(soon, "9");
  assert.match(app.get("settingsView").textContent, /SoonFrom 9 min to go · Theme color/);
  changeInput(color, "#a13344");
  assert.equal(app.findSetting("clock-soonColor"), color);
  assert.match(app.get("settingsView").textContent, /SoonFrom 9 min to go · Custom color/);
});

test("the clock leaves Up Next visible until enabled and remembers closing the panel", async () => {
  const app = calendar();
  const next = { ...nine, start: "2026-12-04T08:04:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo" };
  await app.reply([next]);
  assert.equal(app.get("clock").hidden, true);
  assert.equal(app.read("clockTimer"), 0);
  assert.equal(app.get("upNext").hidden, false);
  app.clickSetting("clock", "clock-on");
  app.findSetting("back").click();
  assert.equal(app.get("clock").hidden, false);
  assert.match(app.get("clock").className, /stage-soon/);
  assert.doesNotMatch(app.get("clock").className, /flash/);
  assert.equal(app.get("upNext").hidden, true);

  app.get("disableClock").click();
  assert.equal(app.get("clock").hidden, true);
  assert.equal(app.read("clockTimer"), 0);
  assert.equal(app.get("clock").textContent, "");
  assert.equal(app.get("upNext").hidden, false);
  assert.equal(app.get("upNext").disabled, false);
  assert.equal(app.messages.some((m) => m.type === "join"), false);
  assert.equal(app.doc.activeElement, app.get("more"));
  assert.equal(JSON.parse(app.storage.get("clock")).on, false);

  const restarted = calendar(app.storage);
  await restarted.reply([]);
  assert.equal(restarted.get("clock").hidden, true);
  restarted.clickSetting("clock", "clock-on");
  assert.ok(restarted.findSetting("clock-hours-24"));
  restarted.findSetting("back").click();
  assert.equal(restarted.get("clock").hidden, false);
  assert.equal(JSON.parse(app.storage.get("clock")).on, true);
});

test("closing the clock preserves custom settings and respects earlier off choices", async () => {
  const app = await withClock([], { before: 15, size: "large" });
  app.get("disableClock").click();
  const saved = JSON.parse(app.storage.get("clock"));
  assert.equal(saved.before, 15);
  assert.equal(saved.size, "large");
  assert.equal(saved.on, false);

  const earlier = calendar(new Map([["clock", '{"before":15}']]));
  await earlier.reply([]);
  assert.equal(earlier.get("clock").hidden, true);
  assert.equal(earlier.read("state.clock.before"), 15);
});

test("a failed close keeps the clock running and reports the save failure", async () => {
  const app = calendar(clockOn(), new Error("quota"));
  await app.reply([]);
  app.get("disableClock").click();
  assert.equal(app.get("clock").hidden, false);
  assert.ok(app.read("clockTimer"));
  assert.match(app.get("toast").textContent, /Couldn't save clock settings/);
});

test("the clock counts down to the next accepted meeting, changing stage and hiding Up Next", async () => {
  const app = await withClock([nine], { soonFlash: true, nowFlash: true });
  assert.match(clockText(app), /^0?8:00$/);
  assert.equal(app.get("upNext").hidden, false);

  advanceMinutes(app, 52);
  assert.equal(clockText(app), "−8min");
  assert.match(app.get("clock").className, /stage-normal/);
  assert.equal(app.get("upNext").hidden, true);

  advanceMinutes(app, 4);
  assert.equal(clockText(app), "−4min");
  assert.match(app.get("clock").className, /stage-soon/);
  assert.match(app.get("clock").className, /flash/);

  advanceMinutes(app, 3.5);
  assert.equal(clockText(app), "−0:30");
  assert.match(app.get("clock").className, /stage-now/);
  assert.match(app.get("clock").className, /flash/);
  assert.match(findClass(app.get("clock"), "clock-meta").textContent, /Design review/);

  app.get("clock").querySelector("button").click();
  assert.equal(app.messages.at(-1).webLink, nine.webLink);
});

test("after the start the clock counts minutes late, or minutes left, then returns to the time", async () => {
  const late = await withClock([nine]);
  advanceMinutes(late, 62);
  assert.equal(clockText(late), "+2min");
  assert.match(late.get("clock").className, /stage-now/);
  advanceMinutes(late, 4);
  assert.match(clockText(late), /^0?9:06$/);

  const left = await withClock([nine], { after: "until" });
  advanceMinutes(left, 62);
  assert.equal(clockText(left), "28min left");
  assert.match(left.get("clock").className, /stage-normal/);
  advanceMinutes(left, 25);
  assert.equal(clockText(left), "3min left");
  assert.match(left.get("clock").className, /stage-soon/);
});

test("the next meeting's countdown wins over one already running", async () => {
  const app = await withClock([meeting("Standup", "2026-12-04T08:30:00", "2026-12-04T09:00:00"), nine]);
  advanceMinutes(app, 32);
  assert.equal(clockText(app), "+2min");
  advanceMinutes(app, 25);
  assert.equal(clockText(app), "−3min");
  assert.match(findClass(app.get("clock"), "clock-meta").textContent, /Design review/);
});

test("only the meetings the clock settings include are counted", async () => {
  const tentative = meeting("Maybe", "2026-12-04T08:05:00", "2026-12-04T08:30:00", { response: "TentativelyAccepted" });
  const mine = meeting("My sync", "2026-12-04T08:05:00", "2026-12-04T08:30:00", { isOrganizer: true, response: "Organizer" });
  const focus = meeting("Focus time", "2026-12-04T08:05:00", "2026-12-04T08:30:00",
    { isOrganizer: true, isInsightsBlock: true });

  const byDefault = await withClock([tentative, focus]);
  assert.match(clockText(byDefault), /^0?8:00$/);
  const organizer = await withClock([mine]);
  assert.equal(clockText(organizer), "−5min");
  const acceptedOnly = await withClock([mine], { include: "accepted" });
  assert.match(clockText(acceptedOnly), /^0?8:00$/);
  const all = await withClock([tentative], { include: "tentative" });
  assert.equal(clockText(all), "−5min");
});

test("saved clock settings that no longer fit fall back one by one", async () => {
  const app = calendar(new Map([["clock", JSON.stringify({ on: true, before: 500, after: "later", nowColor: "red", soonColor: "#ABCDEF" })]]));
  await app.reply([]);
  const clock = app.read("state.clock");
  assert.equal(clock.before, 60);
  assert.equal(clock.after, "since");
  assert.equal(clock.nowColor, "", "an unreadable color falls back to the theme's shade");
  assert.equal(clock.soonColor, "#abcdef");
});

test("numbers save quietly, clamped, without rebuilding Settings under the pointer", async () => {
  const app = await withClock();
  app.openSettings("clock");
  const input = app.findSetting("clock-before");
  const before = app.get("settingsView").children[0];
  changeInput(input, "90");
  assert.equal(input.value, "60");
  assert.equal(JSON.parse(app.storage.get("clock")).before, 60);
  assert.equal(app.get("settingsView").children[0], before);

  app.clickSetting("clock", "clock-reset");
  assert.equal(JSON.parse(app.storage.get("clock")).before, 60, "reset touches only colors and flashing");
});

test("the clock follows the theme unless LED is chosen, and a custom color wins over the theme's shade", async () => {
  const colors = [];
  const app = calendar(clockOn({ after: "until" }));
  app.get("clock").style.setProperty = (name, value) => colors.push([name, value]);
  await app.reply([{ ...nine, joinUrl: "https://teams.microsoft.com/l/meetup-join/nine" }]);
  assert.doesNotMatch(app.get("clock").className, /\bled\b/);
  assert.deepEqual(colors.at(-1), ["--clock-color", "var(--clock-normal)"]);

  advanceMinutes(app, 55);
  assert.match(findClass(app.get("clock"), "clock-meta").textContent, /Design review.*Join/);

  const led = calendar(clockOn({ display: "led", normalColor: "#123456" }));
  led.get("clock").style.setProperty = (name, value) => colors.push([name, value]);
  await led.reply([]);
  assert.match(led.get("clock").className, /\bled\b/);
  assert.deepEqual(colors.at(-1), ["--clock-color", "#123456"]);
});

test("after a refresh the countdown joins the refreshed meeting and shows its new subject and link", async () => {
  const soon = meeting("Sprint review", "2026-12-04T08:05:00", "2026-12-04T08:30:00");
  const app = await withClock([soon]);
  const face = app.get("clock").querySelector("button");
  assert.equal(findClass(face, "clock-join").hidden, true);

  app.emit({ type: "refresh" });
  await app.reply([{ ...soon, subject: "Sprint review (moved room)", joinUrl: "https://teams.microsoft.com/l/meetup-join/sprint" }]);
  assert.equal(app.get("clock").querySelector("button"), face, "same meeting and phase keep the same face");
  assert.match(findClass(face, "clock-meta").textContent, /moved room/);
  assert.equal(findClass(face, "clock-join").hidden, false);

  face.click();
  assert.equal(app.messages.at(-1).type, "join");
  assert.equal(app.messages.at(-1).url, "https://teams.microsoft.com/l/meetup-join/sprint");
});

test("an emptied minutes field keeps the saved value instead of turning the countdown off", async () => {
  const app = await withClock([], { before: 15 });
  app.openSettings("clock");
  const input = app.findSetting("clock-before");
  changeInput(input, "");
  assert.equal(input.value, "15");
  assert.equal(app.read("state.clock.before"), 15);
});

test("the clock saves its on/off choice and only customized options", async () => {
  const app = await withClock();
  app.clickSetting("clock", "clock-seconds");
  assert.equal(app.storage.get("clock"), JSON.stringify({ on: true, hours: "24", seconds: true }));
});

test("a clock setting that can't be saved puts the field back and keeps the old value", async () => {
  const app = await withClock([], {}, new Error("quota"));
  app.openSettings("clock");
  const input = app.findSetting("clock-soonAt");
  changeInput(input, "8");
  assert.equal(input.value, "5");
  assert.equal(app.read("state.clock.soonAt"), 5);
  assert.match(app.get("toast").textContent, /Couldn't save clock settings/);
});

test("browsing a distant week keeps the countdown and separately verifies today's Join", async () => {
  const soon = { ...nine, start: "2026-12-04T08:05:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/old" };
  const app = await withClock([soon]);
  const loads = () => app.messages.filter((m) => m.type === "load");
  const face = app.get("clock").querySelector("button");
  app.get("nextWeek").click();
  await app.reply([soon]);
  assert.equal(loads().length, 2, "the nearby week already includes today");
  app.get("nextWeek").click();
  assert.equal(clockText(app), "−5min");
  assert.equal(face.disabled, true);
  await app.reply([meeting("Away", "2026-12-18T10:00:00", "2026-12-18T11:00:00")]);
  assert.equal(loads().length, 4);
  assert.equal(loads().at(-1).start, "2026-12-04T00:00:00");
  assert.equal(loads().at(-1).end, "2026-12-05T00:00:00");
  app.windowListeners.resize();
  assert.equal(loads().length, 4, "renders share the in-flight request");
  face.click();
  assert.equal(app.messages.some((m) => m.type === "join"), false);
  const updated = { ...soon, joinUrl: "https://teams.microsoft.com/l/meetup-join/current" };
  await app.reply([updated]);
  assert.equal(face.disabled, false);
  face.click();
  assert.equal(app.messages.at(-1).url, updated.joinUrl);
  assert.match(app.get("scroller").textContent, /Away/);
  assert.equal(app.get("upNext").hidden, true);

  app.emit({ type: "resumed" });
  assert.equal(face.disabled, true);
  await app.reply([]);
  await app.reply([]);
  assert.match(clockText(app), /^0?8:00$/);
  face.click();
  assert.equal(app.messages.filter((m) => m.type === "join").length, 1);
});

test("the separate clock load warns once for incomplete results without affecting verified Join", async () => {
  const app = await withClock();
  const loads = () => app.messages.filter((m) => m.type === "load");
  const next = { ...nine, start: "2026-12-04T08:03:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/today" };
  const replyToday = async (flags) => {
    const request = loads().at(-1);
    assert.equal(request.start, "2026-12-04T00:00:00");
    app.receive({ type: "data", id: request.id, events: [next], ...flags });
    await Promise.resolve();
    assert.equal(loads().at(-1), request);
  };
  app.get("nextWeek").click();
  app.get("nextWeek").click();
  await app.reply([]);
  await replyToday({ isPartial: true });
  assert.match(app.get("toast").textContent, /countdown/i);
  assert.equal(app.get("toast").hidden, false);
  assert.equal(app.get("status").hidden, true, "the selected week's status is independent");
  const face = app.get("clock").querySelector("button");
  assert.equal(face.disabled, false);
  face.click();
  assert.equal(app.messages.at(-1).url, next.joinUrl);

  app.flushTimers(2000);
  app.windowListeners.resize();
  assert.equal(app.get("toast").hidden, true);
  for (const flags of [{ isPartial: true }, {}, { failedCalendars: ["Shared"] }]) {
    app.emit({ type: "refresh" });
    await app.reply([]);
    await replyToday(flags);
    assert.equal(app.get("toast").hidden, !flags.failedCalendars, "warn again only after recovery");
  }
  assert.equal(loads().length, 10, "no additional requests for incomplete results");
});

test("a superseded partial clock response cannot warn about the current calendar", async () => {
  const app = await withClock();
  app.get("nextWeek").click();
  app.get("nextWeek").click();
  await app.reply([]);
  const stale = app.messages.at(-1);
  app.get("today").click();
  await app.reply([]);
  app.receive({ type: "data", id: stale.id, events: [], isPartial: true, failedCalendars: ["Shared"] });
  await Promise.resolve();
  assert.equal(app.get("toast").textContent, "");
});

test("a failed or superseded clock refresh cannot replace a newer calendar response", async () => {
  const app = await withClock([]);
  const lastLoad = () => app.messages.filter((m) => m.type === "load").at(-1);
  app.get("nextWeek").click();
  app.get("nextWeek").click();
  await app.reply([]);
  const failed = lastLoad();
  await app.fail("Offline", failed);
  app.windowListeners.resize();
  assert.equal(lastLoad(), failed, "no retry loop on render");
  assert.match(app.get("toast").textContent, /countdown/);
  app.emit({ type: "refresh" });
  await app.reply([]);
  const stale = lastLoad();
  app.get("today").click();
  await app.reply([{ ...nine, start: "2026-12-04T08:04:00" }]);
  await app.reply([], stale);
  assert.equal(clockText(app), "−4min");
});

test("a disabled countdown never adds a request for today when browsing distant weeks", async () => {
  for (const options of [{ on: false }, { before: 0, after: "off" }]) {
    const app = await withClock([], options);
    app.get("nextWeek").click();
    app.get("nextWeek").click();
    await app.reply([]);
    assert.equal(app.messages.filter((m) => m.type === "load").length, 3);
  }
});

test("a click acts on the meeting on screen even if another has just taken over the countdown", async () => {
  const running = meeting("Workshop", "2026-12-04T07:30:00", "2026-12-04T09:00:00", { webLink: "https://outlook.office.com/calendar/item/workshop" });
  const app = await withClock([running, nine], { after: "until" });
  app.advance(49 * 60000 + 59000);
  app.tick();
  assert.match(findClass(app.get("clock"), "clock-meta").textContent, /Workshop/);
  app.advance(2000); // Design review enters its ten-minute window before the next render
  app.get("clock").querySelector("button").click();
  assert.equal(app.messages.at(-1).webLink, running.webLink);
});

test("the clock wakes on the minute, on the second only while seconds show, and not at all when off", async () => {
  // The clock aims 5 ms past a second or minute boundary; no other timer in the app ends in 5.
  const wakeups = (app) => [...app.timers.values()].map((t) => t.delay).filter((d) => d % 1000 === 5);
  const off = await withClock([nine], { on: false });
  assert.deepEqual(wakeups(off), []);
  assert.equal(off.intervals.length, 1, "only the calendar's own minute timer");

  const minutes = await withClock([nine]);
  assert.deepEqual(wakeups(minutes), [60005]);
  minutes.advance(30000);
  minutes.windowListeners.resize();
  assert.deepEqual(wakeups(minutes), [30005], "aligned to the next whole minute, one timer at a time");

  const seconds = await withClock([nine], { seconds: true });
  assert.deepEqual(wakeups(seconds), [1005]);

  const lastMinute = await withClock([meeting("Standup", "2026-12-04T08:01:00", "2026-12-04T08:15:00")]);
  assert.equal(clockText(lastMinute), "−1min");
  assert.deepEqual(wakeups(lastMinute), [1005], "seconds start as the last minute does");
  lastMinute.advance(1000);
  lastMinute.flushTimers(1005);
  assert.equal(clockText(lastMinute), "−0:59");
});

// Follow only the clock's own scheduled wakeups, including its 5 ms boundary margin.
function fireClock(app, expected) {
  const timer = app.timers.get(app.read("clockTimer"));
  assert.equal(timer.delay, expected);
  app.advance(timer.delay);
  app.flushTimers(timer.delay);
}

test("a half-minute start wakes the clock for entry, stage changes and the last minute", async () => {
  const app = await withClock([meeting("Standup", "2026-12-04T08:10:30", "2026-12-04T08:40:30")]);
  assert.match(clockText(app), /^0?8:00$/);
  fireClock(app, 30005);
  assert.equal(clockText(app), "−10min");
  for (let minute = 1; minute <= 9; minute++) {
    fireClock(app, 30000); // wall clock
    fireClock(app, 30000); // meeting
    if (minute === 5) assert.match(app.get("clock").className, /stage-soon/);
  }
  assert.match(app.get("clock").className, /stage-now/);
  assert.equal(clockText(app), "−1:00");
  fireClock(app, 1000);
  assert.equal(clockText(app), "−0:59");
});

test("meeting-relative wakeups cover a start without a countdown, elapsed time and expiry", async () => {
  const app = await withClock([meeting("Standup", "2026-12-04T08:00:17", "2026-12-04T08:10:17")],
    { before: 0, afterMinutes: 2 });
  fireClock(app, 17005);
  assert.equal(clockText(app), "+0:00");
  for (let second = 1; second <= 60; second++) fireClock(app, 1000);
  assert.equal(clockText(app), "+1min");
  fireClock(app, 43000);
  fireClock(app, 17000);
  assert.match(clockText(app), /^0?8:02$/);
});

test("Until end follows the end time even when its seconds differ from the start", async () => {
  const running = meeting("Handoff", "2026-12-04T07:45:15", "2026-12-04T08:01:42");
  const app = await withClock([running], { after: "until" });
  assert.equal(clockText(app), "2min left");
  fireClock(app, 42005);
  assert.match(app.get("clock").className, /stage-now/);
  fireClock(app, 1000);
  assert.equal(clockText(app), "0:59left");
});

test("an upcoming countdown replaces a running meeting at its exact entry time", async () => {
  const running = meeting("Workshop", "2026-12-04T07:30:00", "2026-12-04T08:30:00");
  const next = meeting("Review", "2026-12-04T08:10:12", "2026-12-04T08:40:00");
  const app = await withClock([running, next], { after: "until" });
  assert.equal(clockText(app), "30min left");
  fireClock(app, 12005);
  assert.equal(clockText(app), "−10min");
});

test("an unverified countdown cannot join during refresh, after failure, or after removal", async () => {
  const app = calendar(clockOn());
  const next = { ...nine, start: "2026-12-04T08:03:00", joinUrl: "https://teams.microsoft.com/l/meetup-join/demo" };
  await app.reply([next]);
  const face = app.get("clock").querySelector("button");
  assert.equal(face.disabled, false);
  app.emit({ type: "refresh" });
  assert.equal(face.disabled, true);
  face.click();
  await app.fail("Offline");
  assert.equal(face.disabled, true);
  face.click();
  app.emit({ type: "refresh" });
  await app.reply([]);
  assert.equal(app.get("clock").querySelector("button"), undefined);
  face.click();
  assert.equal(app.messages.some((m) => m.type === "join"), false);
});

test("tomorrow's cached invitation cannot replace a verified Join after a today-only refresh", async () => {
  const running = meeting("Handoff", "2026-12-04T23:55:00", "2026-12-05T00:00:00",
    { joinUrl: "https://teams.microsoft.com/l/meetup-join/handoff" });
  const next = meeting("Night shift", "2026-12-05T00:05:00", "2026-12-05T00:30:00",
    { joinUrl: "https://teams.microsoft.com/l/meetup-join/night" });
  const app = calendar(clockOn());
  app.advance((15 * 60 + 55) * 60000); // 23:55, both meetings are inside the countdown window
  await app.reply([running, next]);
  assert.match(app.get("clock").textContent, /Night shift/);
  app.emit({ type: "resumed" });
  assert.equal(app.messages.at(-1).end, "2026-12-05T00:00:00");
  await app.reply([running]);
  const face = app.get("clock").querySelector("button");
  assert.match(face.textContent, /Handoff/);
  assert.equal(face.disabled, false);
  face.click();
  assert.equal(app.messages.at(-1).url, running.joinUrl);
});

test("Settings and the compact top bar stop clock wakeups and restore them when visible", async () => {
  const app = await withClock([nine], { seconds: true });
  const ticking = () => [...app.timers.values()].some((t) => t.delay === 1005);
  assert.ok(ticking());
  app.openSettings("clock");
  assert.ok(!ticking());
  app.tick();
  assert.ok(!ticking(), "a calendar tick must not rearm the hidden clock");
  app.clickSetting("clock", "back");
  assert.ok(ticking());
  app.setViewport(1280, 48);
  app.emit({ type: "dock", side: "top", compact: true });
  assert.ok(!ticking());
  app.setViewport(1280, 440);
  app.windowListeners.resize();
  assert.ok(ticking());
});

test("a short top dock makes room for Up Next without changing the saved clock size", async () => {
  const app = await withClock([{ ...nine, start: "2026-12-04T08:03:00" }], { size: "large" });
  app.setViewport(1280, 220);
  app.emit({ type: "dock", side: "top" });
  assert.match(app.get("clock").className, /compact/);
  assert.equal(app.get("upNext").hidden, true);
  app.setViewport(1280, 180);
  app.windowListeners.resize();
  assert.equal(app.get("clock").hidden, true);
  assert.equal(app.get("upNext").hidden, false);
  app.setViewport(1280, 280);
  app.windowListeners.resize();
  assert.match(app.get("clock").className, /large/);
});

test("a countdown shows sensitivity and dismisses its tooltip when the meeting starts", async () => {
  const app = await withClock([{ ...nine, start: "2026-12-04T08:00:01", sensitivity: "Private" }], { after: "off" });
  const face = app.get("clock").querySelector("button");
  assert.ok(face.querySelector('[aria-label="Private"]'));
  assert.match(face.getAttribute("aria-label"), /Private/);
  app.get("tooltip").dataset = {};
  face.isConnected = true;
  face.closest = () => null;
  face.removeAttribute = (name) => { delete face.attributes[name]; };
  face.listeners.mouseover({ target: face });
  app.flushTimers(350);
  assert.equal(app.get("tooltip").hidden, false);
  app.advance(1000);
  app.flushTimers(1005);
  assert.equal(app.get("tooltip").hidden, true);
  assert.equal(face.getAttribute("aria-describedby"), null);
});

const loads = (app) => app.messages.filter((m) => m.type === "load");
const windows = (firstDayOfWeek, localeName = "en-US") => ({ type: "regional", localeName, firstDayOfWeek, uses24HourClock: false });

test("startup requests one range, the one that matches Windows' first day of the week", () => {
  // "now" is Friday 4 December 2026.
  for (const [firstDay, start] of [[0, "2026-11-29"], [1, "2026-11-30"], [3, "2026-12-02"], [6, "2026-11-28"]]) {
    for (const view of ["day", "agenda"]) {
      const app = calendar(new Map([["view", view]]), null, { hostAnswers: false });
      assert.equal(loads(app).length, 0, "nothing is requested before the week is known");
      assert.ok(app.messages.some((m) => m.type === "getRegionalSettings"));
      app.emit(windows(firstDay));
      app.flushTimers(1000);
      assert.equal(loads(app).length, 1, `${view}, first day ${firstDay}`);
      assert.equal(loads(app)[0].start.slice(0, 10), start);
      assert.equal(loads(app)[0].purpose, "startup");
    }
  }
});

test("startup shows placeholders while it waits for Windows' settings", () => {
  const app = calendar(new Map(), null, { hostAnswers: false });
  assert.equal(app.get("scroller").children[0].className, "calendar-skeleton");
});

test("startup loads with the defaults if the settings never arrive, and catches up if they do", () => {
  const app = calendar(new Map(), null, { hostAnswers: false });
  app.flushTimers(1000);
  assert.equal(loads(app).length, 1);
  assert.equal(loads(app)[0].start.slice(0, 10), "2026-11-29");
  app.emit(windows(1));
  assert.equal(loads(app).length, 2);
  assert.equal(loads(app)[1].start.slice(0, 10), "2026-11-30");
});

test("dates are Gregorian in every locale, matching the day numbers on the grid", () => {
  const selected = new Date(now);
  for (const locale of ["fa-IR", "th-TH", "ps-AF", "en-US"]) {
    const app = calendar();
    app.emit(windows(0, locale));
    app.get("dateHeading").click();
    const format = (options) => new Intl.DateTimeFormat(locale, { calendar: "gregory", ...options }).format(selected);
    const picker = app.get("monthPicker");
    assert.ok(picker.textContent.includes(format({ month: "long", year: "numeric" })), `${locale} month heading`);
    const [day] = (function find(node) {
      if (node.className?.split(" ").includes("sel")) return [node];
      return (node.children || []).filter((c) => typeof c === "object").flatMap(find);
    })(picker);
    assert.equal(day.textContent, "4");
    assert.equal(day.getAttribute("aria-label"), format({ weekday: "long", month: "long", day: "numeric" }), `${locale} day label`);
    assert.equal(app.get("dateText").textContent, format({ weekday: "long", month: "short", day: "numeric" }), `${locale} date heading`);
  }
});
