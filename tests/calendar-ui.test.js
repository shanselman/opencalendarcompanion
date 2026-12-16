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

function calendar(storage = new Map(), saveError = null) {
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
    get, doc, choose, menuButtons, menuLabel, findSetting, findCal, openSettings, clickSetting, messages, errors, storage, documentListeners, windowListeners,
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
  app.choose("more", "Refresh");
  app.flushTimers(1500);
  assert.equal(status.hidden, false);
  assert.match(status.textContent, /Refreshing calendar; Join is disabled/);
  assert.doesNotMatch(status.textContent, /Signing in/);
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
  assert.equal(status.hidden, true);
  assert.equal(status.className, "status");

  // Reopening after a settled failed load retries once state.loading is cleared.
  await app.fail("HTTP 503");
  const beforeShown = app.messages.length;
  app.emit({ type: "shown" });
  assert.equal(app.messages.length, beforeShown + 1);
  assert.equal(status.hidden, true);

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
