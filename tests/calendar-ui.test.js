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
  constructor(tagName = "div") {
    this.tagName = tagName.toUpperCase();
    this.children = [];
    this.attributes = {};
    this.listeners = {};
    this.className = "";
    this.hidden = false;
    this.scrollTop = 0;
    this.clientWidth = 400;
    this.style = { setProperty() {} };
    this.classList = { add: (value) => { this.className += " " + value; } };
  }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  set textContent(value) { this.children = [String(value)]; }
  get textContent() { return this.children.map((c) => typeof c === "string" ? c : c.textContent).join(""); }
  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, fn) { this.listeners[name] = fn; }
  getBoundingClientRect() { return { left: 0, right: 400, bottom: 30, width: 220, height: 160 }; }
  querySelector(tag) { return this.children.find((c) => c.tagName === tag.toUpperCase()); }
  focus() {}
  click() {
    const event = { target: this, currentTarget: this, stopPropagation() {} };
    this.onclick?.(event);
    this.listeners.click?.(event);
  }
}

function calendar(storage = new Map(), saveError = null) {
  const elements = new Map([...html.matchAll(/id="([^"]+)"/g)].map((m) => [m[1], new Element()]));
  elements.get("menu").hidden = true;
  const messages = [], errors = [], timers = new Map(), documentListeners = {}, windowListeners = {};
  let onMessage, timerId = 0, currentTime = now;
  const intervals = [];
  const context = createContext({
    document: {
      getElementById: (id) => elements.get(id),
      createElement: (tag) => new Element(tag),
      createElementNS: (_, tag) => new Element(tag),
      documentElement: new Element("html"),
      addEventListener: (name, fn) => { documentListeners[name] = fn; },
    },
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
  const choose = (menu, label) => {
    get(menu).click();
    const button = get("menu").children.find((c) => c.textContent === label);
    assert.ok(button, `Expected menu item: ${label}`);
    button.click();
  };
  return {
    get, choose, messages, errors, storage, documentListeners, windowListeners,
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

test("More options immediately hides and restores all-day events without changing timed events or refetching", async () => {
  const app = calendar();
  await app.reply(events);
  assert.equal(app.get("allDay").textContent, "HolidayConferenceLong shift");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  const upNext = app.get("upNext").textContent;
  assert.match(upNext, /Team meeting/);
  const cachedEvents = app.read("state.events");
  const loads = app.messages.length;
  app.get("scroller").scrollTop = 300;

  app.choose("more", "Show all-day events");
  assert.equal(app.get("allDay").textContent, "Long shift");
  assert.match(app.get("scroller").textContent, /Team meeting/);
  assert.equal(app.get("upNext").textContent, upNext);
  assert.equal(app.get("scroller").scrollTop, 300);
  assert.equal(app.storage.get("showAllDay"), "false");

  const restarted = calendar(app.storage);
  await restarted.reply(events);
  assert.equal(restarted.get("allDay").textContent, "Long shift");
  app.choose("more", "Show all-day events");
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
  app.choose("more", "Show all-day events");
  assert.equal(app.get("allDay").children.length, 0);
  assert.equal(countClass(app.get("days"), "busy"), 0);
  app.choose("viewBtn", "Agenda");
  assert.equal(app.get("scroller").textContent, "Nothing scheduled yet");

  app.choose("more", "Show all-day events");
  assert.equal(countClass(app.get("days"), "busy"), 3);
  assert.equal(countClass(app.get("scroller").children[0], "ag-day"), 3);
  assert.match(app.get("scroller").textContent, /Holiday/);
  assert.match(app.get("scroller").textContent, /Conference/);
  app.choose("more", "Show all-day events");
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
  app.choose("more", "Show all-day events");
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

test("sidebar button and menu follow the host dock state", () => {
  const app = calendar();
  app.get("dock").click();
  assert.equal(app.messages.at(-1).type, "dock");
  assert.equal(app.messages.at(-1).side, "right");
  assert.equal(app.messages.at(-1).autoHide, false);

  app.receive({ type: "dock", side: "left", autoHide: true });
  assert.equal(app.get("dock").attributes["aria-pressed"], "true");
  assert.equal(app.get("dock").attributes["aria-label"], "Undock");
  app.choose("more", "Undock");
  assert.equal(app.messages.at(-1).type, "dock");
  assert.equal(app.messages.at(-1).side, "");
  assert.equal(app.messages.at(-1).autoHide, true);
});

test("Teams is offered only when installed, and a saved Teams choice falls back to the web", () => {
  const app = calendar(new Map([["appointmentOpener", "teams"]]));
  app.get("more").click();
  assert.ok(!app.get("menu").children.some((c) => c.textContent === "Open in Teams"));
  app.get("more").click();
  app.get("newEvent").click();
  assert.equal(app.messages.at(-1).opener, "web");
  app.read("state.teamsAvailable = true");
  app.choose("more", "Open in Teams");
  app.get("newEvent").click();
  assert.equal(app.messages.at(-1).opener, "teams");
});

test("search honors toggles while loading and uses the complete cached results when shown again", async () => {
  const app = calendar();
  await app.reply(events);
  app.search("holiday");
  const searchRequest = app.messages.at(-1);
  app.choose("more", "Show all-day events");
  await app.reply(events, searchRequest);
  assert.equal(app.get("scroller").textContent, 'No events match "holiday"');
  const cachedSearch = app.read("state.search.events");
  const loads = app.messages.length;

  app.choose("more", "Show all-day events");
  assert.match(app.get("scroller").textContent, /Holiday/);
  app.choose("more", "Show all-day events");
  assert.equal(app.get("scroller").textContent, 'No events match "holiday"');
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
  assert.equal(app.messages.filter((m) => m.type === "load").length, 2);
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

test("Theme submenu opens all five themes and sends the selected theme", () => {
  const app = calendar();
  app.get("more").click();
  assert.ok(!app.get("menu").children.some((c) => c.textContent === "Dark"));
  app.get("menu").children.find((c) => c.textContent === "Theme…").click();
  const items = app.get("menu").children;
  assert.deepEqual(items.map((c) => c.textContent), ["Match Windows", "Light", "Dark", "Christmas", "Pride"]);
  assert.equal(items[0].attributes["aria-checked"], "true");
  items.find((c) => c.textContent === "Dark").click();
  assert.equal(app.messages.at(-1).type, "theme");
  assert.equal(app.messages.at(-1).theme, "dark");
  assert.equal(app.get("menu").hidden, true);
});
