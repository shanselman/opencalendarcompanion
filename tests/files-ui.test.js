"use strict";

const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { test } = require("node:test");
const { createContext, runInContext } = require("node:vm");
const root = join(__dirname, "..", "src", "OpenFilesCompanion", "wwwroot");
const source = readFileSync(join(root, "..", "..", "Companion.Core", "menu.js"), "utf8") + "\n" + readFileSync(join(root, "app.js"), "utf8");
const html = readFileSync(join(root, "index.html"), "utf8");

class Element {
  constructor(tag = "div") {
    this.tagName = tag.toUpperCase();
    this.children = []; this.attributes = {}; this.listeners = {};
    this.hidden = false; this.value = ""; this.scrollTop = 0;
  }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  set textContent(value) { this.children = [String(value)]; }
  get textContent() { return this.children.map(c => typeof c === "string" ? c : c.textContent).join(""); }
  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, handler) { this.listeners[name] = handler; }
  contains(target) { return this === target || this.children.some(c => c instanceof Element && c.contains(target)); }
  focus() { this.focused = true; }
  click() { return this.listeners.click?.({ target: this, preventDefault() {} }); }
}
function app(storage = new Map(), saveError = null, hostname = "app.openfilescompanion") {
  const elements = new Map([...html.matchAll(/<([a-z]+)\b([^>]*\bid="([^"]+)"[^>]*)>/gi)].map(m => {
    const element = new Element(m[1]);
    element.hidden = /\bhidden\b/.test(m[2]);
    return [m[3], element];
  }));
  const messages = [], events = {}, timers = new Map();
  let receive, timerId = 0;
  const context = createContext({
    document: {
      getElementById: id => elements.get(id), createElement: tag => new Element(tag),
      createElementNS: (_, tag) => new Element(tag),
      addEventListener: (type, handler) => {
        const previous = events[type];
        events[type] = e => { previous?.(e); handler(e); };
      }
    },
    window: { addEventListener() {}, chrome: { webview: {
      postMessage: m => messages.push(m), addEventListener: (_, handler) => { receive = handler; }
    } } },
    location: { protocol: "https:", hostname, search: "" }, URLSearchParams, console,
    localStorage: {
      getItem: key => storage.get(key) ?? null,
      setItem: (key, value) => { if (saveError) throw saveError; storage.set(key, value); }
    },
    setTimeout: (fn, delay) => { timers.set(++timerId, { fn, delay }); return timerId; },
    clearTimeout: id => timers.delete(id)
  });
  runInContext(source, context);
  const get = id => elements.get(id);
  const flush = delay => {
    for (const [id, t] of [...timers]) if (t.delay === delay) { timers.delete(id); t.fn(); }
  };
  return {
    get, events, messages, storage, flush,
    command: label => get("menu").children.find(item => item.textContent === label),
    read: expression => runInContext(expression, context),
    emit: m => receive({ data: m }),
    search: query => {
      get("query").value = query;
      get("query").listeners.input({ target: get("query") });
      flush(300);
      return messages.filter(m => m.type === "search").at(-1);
    },
    reply: async (page, request = messages.filter(m => m.type === "search").at(-1)) => {
      receive({ data: { type: "data", id: request.id, data: page } });
      await Promise.resolve();
    },
    fail: async (message, request = messages.filter(m => m.type === "search").at(-1)) => {
      receive({ data: { type: "error", id: request.id, message } });
      await Promise.resolve();
    }
  };
}
const file = {
  key: "file-1", name: "Plan.docx", extension: "docx", creator: "Example author",
  modified: "2026-12-05T12:00:00Z", created: "2026-11-01T12:00:00Z",
  location: "Example library", icon: "data:image/png;base64,AA=="
};
const page = (files = [file], next = files.length, more = false) => ({
  groups: [0, 1, 2].map(priority => {
    const matches = files.filter(item => (item.priority ?? 2) === priority);
    return { priority, files: matches, next: priority === 2 ? next : matches.length,
      more: priority === 2 && more };
  }), elapsedMs: 250
});
const groupsPage = groups => ({
  groups: groups.map((files, priority) => ({ priority, files, next: files.length, more: false })),
  elapsedMs: 250
});
const cards = app => app.get("results").children.filter(c => c.tagName === "ARTICLE");
const head = app => cards(app)[0].children[0];
const groupButtons = app => app.get("results").children.filter(c => c.className === "more-btn");

test("download notice survives searches and can be dismissed without clearing other notices", async () => {
  const ui = app();
  const notice = ui.get("download-notice");
  assert.equal(notice.hidden, true);
  ui.emit({ type: "newDownload" });
  ui.search("plan");
  await ui.reply({ ...page(), notice: "Team unavailable" });
  assert.equal(notice.hidden, false);
  ui.get("dismiss-download").click();
  assert.equal(notice.hidden, true);
  assert.match(ui.get("notice").textContent, /Team unavailable/);
  ui.emit({ type: "newDownload" });
  assert.equal(notice.hidden, false);
});

test("new searches use file names rather than indexed contents by default", () => {
  const ui = app();
  const request = ui.search("change safety");
  assert.equal(request.scope, "filename");
});

test("content search reruns the current term, clears paging, and rejects earlier filename replies", async () => {
  const ui = app();
  const filename = ui.search("change safety");
  ui.get("scope-toggle").click();
  const broad = ui.messages.filter(m => m.type === "search").at(-1);
  assert.equal(broad.scope, "all");
  assert.equal(broad.query, "change safety");
  assert.equal(broad.from, undefined);
  await ui.reply(page([{ ...file, name: "Wider result.docx" }]), broad);
  await ui.reply(page(), filename);
  assert.match(ui.get("results").textContent, /Wider result.docx/);
  assert.doesNotMatch(ui.get("results").textContent, /Plan.docx/);
  assert.equal(ui.get("scope-label").textContent, "File names and contents");
  assert.equal(ui.storage.get("filesSearchDefault"), undefined);
  assert.equal(ui.search("different term").scope, "filename");
});

test("saved search scope survives reload, supports a one-search override, and survives account reset", () => {
  const ui = app();
  ui.get("search-default").value = "all";
  ui.get("search-default").listeners.change({ target: ui.get("search-default") });
  assert.equal(ui.storage.get("filesSearchDefault"), "all");
  const restarted = app(ui.storage);
  assert.equal(restarted.search("planning").scope, "all");
  restarted.get("scope-toggle").click();
  assert.equal(restarted.messages.filter(m => m.type === "search").at(-1).scope, "filename");
  assert.equal(restarted.search("another term").scope, "all");
  restarted.emit({ type: "accountReset" });
  assert.equal(restarted.read("state.scope"), "all");
});

test("scope changes keep file-type filters and return pagination to zero", async () => {
  const ui = app();
  ui.search("plan");
  ui.get("filters").children[0].click(); ui.flush(300);
  await ui.reply(page([file], 25, true));
  ui.get("scope-toggle").click();
  const request = ui.messages.filter(m => m.type === "search").at(-1);
  assert.equal(request.from, undefined);
  assert.deepEqual(Array.from(request.extensions), ["doc", "docx", "docm"]);
  assert.equal(ui.read("state.files.length"), 0);
  assert.equal(ui.read("state.groups.every(group => !group.more && group.files.length === 0)"), true);
});

test("filename misses stay empty until content search is requested", async () => {
  const ui = app(new Map(), null, "example.invalid");
  ui.search("planning"); ui.flush(150); await Promise.resolve();
  assert.equal(ui.read("state.files.length"), 0);
  assert.match(ui.get("results").textContent, /Use Search file contents/);
  ui.get("scope-toggle").click(); ui.flush(150); await Promise.resolve();
  assert.equal(ui.read("state.files.length"), 2);
  ui.get("scope-toggle").click(); ui.flush(150); await Promise.resolve();
  assert.equal(ui.read("state.files.length"), 0);
});

test("a failed scope save keeps the filename default and reports the error", () => {
  const ui = app(new Map(), new Error("Storage blocked"));
  ui.get("search-default").value = "all";
  ui.get("search-default").listeners.change({ target: ui.get("search-default") });
  assert.equal(ui.read("state.defaultScope"), "filename");
  assert.equal(ui.get("search-default").value, "filename");
  assert.match(ui.get("notice").textContent, /Could not save the search preference/);
});

test("menu closes on outside click and Escape without hiding the popup first", () => {
  const ui = app();
  ui.get("menu-toggle").click();
  assert.equal(ui.get("menu").hidden, false);
  ui.events.mousedown({ target: ui.get("query") });
  assert.equal(ui.get("menu").hidden, true);
  assert.equal(ui.get("menu-toggle").attributes["aria-expanded"], "false");
  ui.get("menu-toggle").click();
  ui.events.keydown({ key: "Escape", preventDefault() {} });
  assert.equal(ui.get("menu").hidden, true);
  assert.equal(ui.messages.some(m => m.type === "hide"), false);
});

test("moving focus from More to Search dismisses the menu", () => {
  const ui = app();
  ui.get("menu-toggle").click();
  ui.events.focusin({ target: ui.command("Settings") });
  assert.equal(ui.get("menu").hidden, false);
  ui.events.focusin({ target: ui.get("query") });
  assert.equal(ui.get("menu").hidden, true);
  assert.equal(ui.get("menu-toggle").attributes["aria-expanded"], "false");
});

test("Settings restores scroll only when the same search results are still displayed", async () => {
  const ui = app();
  ui.search("plan");
  await ui.reply(page());
  const list = ui.get("scroller");
  list.scrollTop = 700;
  ui.emit({ type: "settings" });
  list.scrollTop = 0;
  ui.events.keydown({ key: "Escape" });
  assert.equal(list.scrollTop, 700);

  ui.emit({ type: "settings" });
  ui.get("search-default").listeners.change({ target: { value: "all" } });
  await ui.reply(page());
  ui.events.keydown({ key: "Escape" });
  assert.equal(list.scrollTop, 0);
});

test("diagnostics opens only on activation and closes on a second click, outside click, or Escape", () => {
  const ui = app(), trigger = ui.get("stats-trigger"), panel = ui.get("search-stats");
  ui.events.focusin({ target: trigger });
  assert.equal(panel.hidden, true);
  for (const dismiss of [
    () => trigger.click(),
    () => ui.events.click({ target: ui.get("count") }),
    () => ui.events.keydown({ key: "Escape" })
  ]) {
    trigger.click();
    ui.events.click({ target: panel });
    assert.equal(panel.hidden, false);
    assert.equal(trigger.attributes["aria-expanded"], "true");
    dismiss();
    assert.equal(panel.hidden, true);
    assert.equal(trigger.attributes["aria-expanded"], "false");
  }
  assert.equal(ui.messages.some(m => m.type === "hide"), false);
});

test("reset search restores launch filters and saved settings without running a new search", async () => {
  const ui = app(new Map([["filesSearchDefault", "all"], ["filesOpenDefault", "web"]]));
  ui.search("plan");
  ui.get("filters").children[0].click();
  ui.get("show-types").click();
  ui.get("extension").value = ".txt";
  ui.get("extension-form").listeners.submit({ preventDefault() {} });
  ui.get("scope-toggle").click();
  await ui.reply(page([file], 1, true));
  groupButtons(ui)[0].click();
  const pendingPage = ui.messages.at(-1);
  ui.get("group-filters").children[0].click();
  ui.get("filters").children[1].click(); // Leaves a debounced search pending.
  ui.get("extension").value = ".csv";
  ui.get("scroller").scrollTop = 100;
  ui.get("reset-search").click();
  ui.flush(300);
  assert.equal(ui.messages.at(-1).type, "reset");
  await ui.reply({ priority: 2, files: [file], next: 2, more: false, elapsedMs: 10 }, pendingPage);
  assert.equal(ui.get("query").value, "");
  assert.equal(ui.get("custom-types").hidden, true);
  assert.equal(ui.get("extension").value, "");
  assert.equal(ui.get("scroller").scrollTop, 0);
  assert.equal(ui.read("state.extensions.length"), 0);
  assert.equal(ui.get("group-filters").children.every(b => b.attributes["aria-pressed"] === "true"), true);
  assert.equal(cards(ui).length, 0);
  assert.equal(groupButtons(ui).length, 0);
  assert.equal(ui.get("count").textContent, "Ready to search");
  assert.equal(ui.get("scope-label").textContent, "File names and contents");
  assert.equal(ui.get("preference").value, "web");
  assert.equal(ui.search("next").scope, "all");
});

test("only five named type filters remain and selecting Word starts a filtered search", () => {
  const ui = app();
  assert.deepEqual(ui.get("filters").children.map(b => b.textContent), ["Word", "Excel", "PowerPoint", "PDF", "Images"]);
  ui.get("filters").children[0].click();
  ui.flush(300);
  assert.deepEqual(Array.from(ui.messages.at(-1).extensions), ["doc", "docx", "docm"]);
});

test("Other adds custom extensions alongside named filters and keeps them visible for removal", () => {
  const ui = app(), other = ui.get("show-types"), panel = ui.get("custom-types");
  ui.get("filters").children[0].click();
  other.click();
  assert.equal(panel.hidden, false);
  assert.equal(other.attributes["aria-expanded"], "true");
  ui.get("extension").value = ".CSV";
  ui.get("extension-form").listeners.submit({ preventDefault() {} });
  ui.flush(300);
  assert.deepEqual(Array.from(ui.messages.at(-1).extensions), ["doc", "docx", "docm", "csv"]);
  ui.events.keydown({ key: "Escape" });
  assert.equal(panel.hidden, true);
  assert.equal(other.attributes["aria-expanded"], "false");
  assert.equal(other.textContent, "Other (1)");
  assert.equal(ui.messages.some(m => m.type === "hide"), false);
  other.click();
  ui.get("custom-filters").children[0].click();
  ui.flush(300);
  assert.equal(other.textContent, "Other");
  assert.deepEqual(Array.from(ui.messages.at(-1).extensions), ["doc", "docx", "docm"]);
});

test("Other can remove a single extension from an unselected named family", () => {
  const ui = app();
  ui.get("show-types").click();
  ui.get("extension").value = "xlsx";
  ui.get("extension-form").listeners.submit({ preventDefault() {} });
  const chip = ui.get("custom-filters").children[0];
  assert.equal(chip.textContent, ".xlsx");
  chip.click();
  assert.equal(ui.read("state.extensions.length"), 0);
});

test("Settings owns the saved default while each file keeps one-click overrides", async () => {
  const ui = app();
  assert.equal(ui.get("settings-view").hidden, true);
  ui.emit({ type: "settings" });
  assert.equal(ui.get("settings-view").hidden, false);
  assert.equal(ui.get("search-view").hidden, true);
  assert.equal(ui.get("search-footer").hidden, true);
  ui.get("preference").value = "web";
  ui.get("preference").listeners.change({ target: ui.get("preference") });
  assert.equal(ui.storage.get("filesOpenDefault"), "web");
  ui.get("settings-view").children[0].children[0].click();
  assert.equal(ui.get("search-footer").hidden, false);
  ui.search("*"); await ui.reply(page());
  head(ui).children[1].children[0].click();
  assert.equal(ui.messages.at(-1).action, "web");
  cards(ui)[0].children[1].children[0].click();
  assert.equal(ui.messages.at(-1).action, "desktop");
  assert.equal(app(ui.storage).read("state.preference"), "web");
});

test("real file-type images render and Share is not misrepresented as an action", async () => {
  const ui = app();
  ui.search("*"); await ui.reply(page());
  const image = head(ui).children[0];
  assert.equal(image.tagName, "IMG");
  assert.equal(image.attributes.src, file.icon);
  assert.deepEqual(cards(ui)[0].children[1].children.map(b => b.textContent), ["Desktop", "Web", "Copy link"]);
  assert.match(ui.get("stats").textContent, /Service time0.25 seconds/);
  assert.doesNotMatch(ui.get("status").textContent, /seconds|Relevance|prototype/i);
});

test("stale search and account replies cannot replace current files", async () => {
  const ui = app();
  const old = ui.search("old");
  const latest = ui.search("new");
  await ui.reply(page([{ ...file, key: "new", name: "New.docx" }]), latest);
  await ui.reply(page(), old);
  assert.match(ui.get("results").textContent, /New.docx/);
  assert.doesNotMatch(ui.get("results").textContent, /Plan.docx/);
  const beforeReset = ui.search("account");
  ui.emit({ type: "accountReset" });
  await ui.reply(page(), beforeReset);
  assert.equal(ui.read("state.files.length"), 0);
});

test("pagination preserves server order and consumed positions without duplicating files", async () => {
  const ui = app();
  const personal = { ...file, priority: 0 };
  const team = { ...file, key: "team-1", name: "Team.docx", priority: 1 };
  const other = { ...file, key: "other-1", name: "Other.docx", priority: 2 };
  ui.search("*");
  await ui.reply({ groups: [
    { priority: 0, files: [personal], next: 5, more: true },
    { priority: 1, files: [team], next: 1, more: false },
    { priority: 2, files: [other], next: 1, more: false }
  ], elapsedMs: 250 });
  assert.equal(groupButtons(ui).length, 1);
  groupButtons(ui)[0].click();
  assert.equal(ui.messages.at(-1).priority, 0);
  assert.equal(ui.messages.at(-1).from, 5);
  await ui.reply({ priority: 0, files: [
    { ...personal, key: "mine-2", name: "Older.docx" },
    { ...personal, name: "Duplicate after index update.docx", priority: 2 }
  ], next: 7, more: false, elapsedMs: 120 });
  assert.deepEqual(Array.from(ui.read("state.groups.map(group => group.next)")), [7, 1, 1]);
  assert.deepEqual(Array.from(ui.read("state.groups[0].files.map(file => file.name)")), ["Plan.docx", "Older.docx"]);
  assert.equal(ui.read("state.groups[0].more"), false);
  assert.equal(ui.read("state.groups[1].files.length"), 1);
  assert.equal(ui.events.scroll, undefined);
});

test("newest first merges loaded groups, respects filters and paging, and saves the order", async () => {
  const ui = app();
  ui.search("*");
  const mine = { ...file, priority: 0, key: "mine", name: "Mine", modified: "" };
  await ui.reply(page([mine, file], 5, true));
  const names = () => cards(ui).map(card => card.children[0].children[1].children[0].textContent);
  assert.deepEqual(names(), ["Mine", file.name]);
  const sort = value => ui.get("sort-order").listeners.change({ target: { value } });
  sort("newest");
  assert.deepEqual(names(), [file.name, "Mine"]);
  assert.equal(app(ui.storage).get("sort-order").value, "newest");
  groupButtons(ui)[0].click();
  assert.equal(ui.messages.at(-1).from, 5);
  assert.equal(ui.messages.at(-1).priority, 2);
  await ui.reply({ priority: 2, files: [{ ...file, key: "next", name: "Next", modified: "2026-11-20" }], next: 6, more: false });
  assert.deepEqual(names(), [file.name, "Next", "Mine"]);
  ui.get("group-filters").children[2].click();
  assert.deepEqual(names(), ["Mine"]);
  ui.get("group-filters").children[2].click();
  sort("grouped");
  assert.deepEqual(names(), ["Mine", file.name, "Next"]);
});

test("all group filters start selected and hide only the chosen group", async () => {
  const ui = app();
  ui.search("*");
  await ui.reply(groupsPage([
    [{ ...file, priority: 0 }],
    [{ ...file, key: "circle", name: "Team.docx", priority: 1 }],
    [{ ...file, key: "other", name: "Other.docx", priority: 2 }]
  ]));
  const filters = ui.get("group-filters").children;
  assert.deepEqual(filters.map(button => button.textContent), ["You", "Team & collaborators", "Other files"]);
  assert.deepEqual(filters.map(button => button.attributes["aria-pressed"]), ["true", "true", "true"]);
  filters[0].click();
  assert.deepEqual(cards(ui).map(card => card.attributes["data-priority"]), [1, 2]);
  assert.deepEqual(ui.get("results").children.filter(c => c.tagName === "H2").map(c => c.textContent),
    ["Edited by your team and collaborators", "Other files"]);
  assert.equal(ui.messages.filter(message => message.type === "search").length, 1);
  filters[0].click();
  assert.deepEqual(cards(ui).map(card => card.attributes["data-priority"]), [0, 1, 2]);
  filters[0].click(); filters[1].click(); filters[2].click();
  assert.match(ui.get("results").textContent, /Select a result group to show files/);
  filters.forEach(filter => filter.click());
  assert.equal(cards(ui).length, 3);
});

test("duplicate files from adjacent groups keep their first group and render once", async () => {
  const ui = app();
  const personal = { ...file, priority: 0 };
  ui.search("*");
  await ui.reply(groupsPage([
    [personal],
    [{ ...personal, name: "Reclassified.docx", priority: 1 }],
    []
  ]));
  assert.equal(cards(ui).length, 1);
  assert.equal(cards(ui)[0].attributes["data-priority"], 0);
  assert.deepEqual(Array.from(ui.read("state.groups.map(group => group.files.length)")), [1, 0, 0]);
});

test("a failed group page stays local and retries from the same position", async () => {
  const ui = app();
  ui.search("*");
  await ui.reply({ groups: [
    { priority: 0, files: [{ ...file, priority: 0 }], next: 5, more: true },
    { priority: 1, files: [], next: 0, more: false },
    { priority: 2, files: [{ ...file, key: "other", priority: 2 }], next: 1, more: false }
  ], elapsedMs: 250 });
  groupButtons(ui)[0].click();
  await ui.fail("Microsoft is limiting requests.");
  assert.match(ui.get("results").textContent, /Microsoft is limiting requests/);
  assert.equal(cards(ui).length, 2);
  ui.get("results").children.find(node => node.className === "group-error")
    .children.find(node => node.textContent === "Try again").click();
  assert.equal(ui.messages.at(-1).priority, 0);
  assert.equal(ui.messages.at(-1).from, 5);
  await ui.reply({ priority: 0, files: [{ ...file, key: "mine-2", priority: 0 }],
    next: 6, more: false, elapsedMs: 150 });
  assert.doesNotMatch(ui.get("results").textContent, /Microsoft is limiting requests/);
  assert.equal(ui.read("state.groups[0].next"), 6);
});

test("unavailable relationship signals remain visible without hiding the returned files", async () => {
  const ui = app();
  ui.search("*");
  await ui.reply({ ...page(), notice: "Team priority is unavailable (HTTP 403). Other search groups still work." });
  assert.equal(ui.get("notice").hidden, false);
  assert.match(ui.get("notice").textContent, /Team priority is unavailable/);
  assert.equal(cards(ui).length, 1);
});

test("fictional results load five per group and use the matching Show more control", async () => {
  const ui = app(new Map(), null, "example.invalid");
  ui.search("*"); ui.flush(150); await Promise.resolve();
  assert.deepEqual(Array.from(ui.read("state.groups.map(group => group.files.length)")), [5, 5, 5]);
  assert.deepEqual(Array.from(ui.read("state.groups.map(group => group.more)")), [true, true, true]);
  assert.equal(ui.read("state.files.length"), 15);
  assert.equal(groupButtons(ui).length, 3);
  assert.equal(ui.events.scroll, undefined);
  groupButtons(ui)[0].click(); ui.flush(150); await Promise.resolve();
  assert.deepEqual(Array.from(ui.read("state.groups.map(group => group.files.length)")), [6, 5, 5]);
  assert.equal(ui.read("state.files.length"), 16);
});

test("storage failures and service errors remain visible instead of pretending to succeed", async () => {
  const ui = app(new Map(), new Error("Storage blocked"));
  ui.get("preference").value = "web";
  ui.get("preference").listeners.change({ target: ui.get("preference") });
  assert.match(ui.get("notice").textContent, /Could not save.*Storage blocked/);
  assert.equal(ui.read("state.preference"), "desktop");
  ui.search("*"); await ui.fail("Microsoft is limiting requests.");
  assert.equal(ui.get("error").hidden, false);
  assert.equal(ui.read("state.files.length"), 0);
});

test("browser demos cannot send native requests through another host's WebView2 bridge", async () => {
  const ui = app(new Map(), null, "example.invalid");
  ui.get("search-all").click(); ui.flush(150);
  await Promise.resolve();
  assert.equal(ui.read("state.mode"), "demo");
  assert.equal(ui.read("state.files.length"), 15);
  assert.equal(ui.messages.length, 0);
});

test("app options are reachable without a tray icon and disabled outside Windows", () => {
  const ui = app();
  ui.command("System tray and app options…").click();
  assert.equal(ui.messages.at(-1).type, "appOptions");
  const demo = app(new Map(), null, "example.invalid");
  assert.equal(demo.command("System tray and app options…").disabled, true);
});

test("Check for updates in the three-dot menu works with a host and is disabled in browser demo", () => {
  const ui = app();
  assert.equal(ui.command("Check for updates…").disabled, false);
  ui.command("Check for updates…").click();
  assert.equal(ui.messages.at(-1).type, "checkUpdates");

  const demo = app(new Map(), null, "example.invalid");
  assert.equal(demo.command("Check for updates…").disabled, true);
  demo.command("Check for updates…").click();
  assert.equal(demo.messages.length, 0);
});

test("host keepOpenChanged updates the switch without echoing back, and next click turns it off", () => {
  const ui = app();
  const initialCount = ui.messages.length;
  ui.emit({ type: "keepOpenChanged", on: true });
  assert.equal(ui.command("Keep open").attributes["aria-checked"], "true");
  assert.equal(ui.messages.length, initialCount);
  ui.command("Keep open").click();
  assert.equal(ui.command("Keep open").attributes["aria-checked"], "false");
  assert.deepEqual({ ...ui.messages.at(-1) }, { type: "keepOpen", on: false });
});

test("Docking uses the current side for auto-hide and Escape returns to More", () => {
  const ui = app();
  ui.get("menu-toggle").click();
  ui.command("DockingPopup").click();
  assert.equal(ui.command("Auto-hide at edge").hidden, true);
  ui.command("Dock right").click();
  assert.deepEqual({ ...ui.messages.at(-1) }, { type: "dock", side: "right", autoHide: false });
  ui.emit({ type: "dock", side: "right", autoHide: false });
  assert.equal(ui.command("Auto-hide at edge").hidden, false);
  ui.command("Auto-hide at edge").click();
  assert.deepEqual({ ...ui.messages.at(-1) }, { type: "dock", side: "right", autoHide: true });
  ui.events.keydown({ key: "Escape", preventDefault() {} });
  assert.equal(ui.get("menu").hidden, false);
  assert.equal(ui.command("Settings").hidden, false);
});
