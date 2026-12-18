"use strict";

const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { test } = require("node:test");
const { createContext, runInContext } = require("node:vm");

const root = join(__dirname, "..", "src", "OpenPeopleCompanion", "wwwroot");
const source = readFileSync(join(root, "..", "..", "Companion.Core", "menu.js"), "utf8") + "\n" + readFileSync(join(root, "app.js"), "utf8");
const html = readFileSync(join(root, "index.html"), "utf8");

class Element {
  constructor(tag = "div") {
    this.tagName = tag.toUpperCase();
    this.children = [];
    this.attributes = {};
    this.listeners = {};
    this.dataset = {};
    this.style = { setProperty() {} };
    this.classList = { toggle() {} };
  }
  append(...children) { this.children.push(...children); }
  contains(target) { return target === this || this.children.some(child => child instanceof Element && child.contains(target)); }
  replaceChildren(...children) { this.children = children; }
  set textContent(value) { this.children = [String(value)]; }
  get textContent() { return this.children.map((c) => typeof c === "string" ? c : c.textContent).join(""); }
  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, fn) { this.listeners[name] = fn; }
  getBoundingClientRect() { return { right: 400, bottom: 30, width: 220, height: 160 }; }
  querySelector(tag) { return this.children.find((c) => c.tagName === tag.toUpperCase()); }
  focus() {}
  click() {
    const event = { target: this, currentTarget: this };
    this.onclick?.(event);
    this.listeners.click?.(event);
  }
}

function people(storage = new Map(), saveError = null) {
  const elements = new Map([...html.matchAll(/id="([^"]+)"/g)].map((m) => [m[1], new Element()]));
  elements.get("menu").hidden = true;
  elements.get("settings-view").hidden = true;
  elements.get("person-menu").hidden = true;
  const messages = [], errors = [], documentListeners = {}, windowListeners = {};
  let onMessage;
  const context = createContext({
    document: {
      getElementById: (id) => elements.get(id),
      createElement: (tag) => new Element(tag),
      createElementNS: (_, tag) => new Element(tag),
      addEventListener: (name, fn) => {
        const prev = documentListeners[name];
        documentListeners[name] = e => { prev?.(e); fn(e); };
      },
    },
    window: {
      chrome: { webview: {
        postMessage: (message) => messages.push(message),
        addEventListener: (_, fn) => { onMessage = fn; },
      } },
      addEventListener: (name, fn) => {
        const prev = windowListeners[name];
        windowListeners[name] = e => { prev?.(e); fn(e); };
      },
    },
    location: { search: "", href: "https://people.local/" },
    localStorage: {
      getItem: (key) => storage.get(key) ?? null,
      setItem: (key, value) => {
        if (saveError) throw saveError;
        storage.set(key, value);
      },
    },
    history: { replaceState() {}, pushState() {} },
    console: { error: (error) => errors.push(error), warn() {} },
    setTimeout: () => 1, clearTimeout() {},
    innerWidth: 430, innerHeight: 700,
  });
  runInContext(source, context, { filename: "app.js" });
  const get = (id) => elements.get(id);
  const keepOpenItem = () => {
    get("more").click();
    const item = get("menu").children.find((child) => child.textContent === "Keep open");
    assert.ok(item, "Expected Keep open menu item");
    return item;
  };
  return { get, messages, errors, storage, keepOpenItem, documentListeners, windowListeners, receive: (data) => onMessage({ data }) };
}

test("More blocks contact history shortcuts while open", () => {
  const app = people();
  app.get("more").click();
  for (const key of ["ArrowLeft", "ArrowRight"]) {
    let prevented = false;
    app.documentListeners.keydown({ key, altKey: true, target: app.get("menu"), preventDefault() { prevented = true; } });
    assert.equal(prevented, true);
    assert.equal(app.get("menu").hidden, false);
  }
});

test("tray and More open collapsed People settings with host-backed theme and placement", () => {
  const app = people();
  app.receive({ type: "settings" });
  const pane = app.get("settings-view");
  assert.equal(app.get("people-view").hidden, true);
  const [, placement, appearance] = pane.children;
  placement.open = appearance.open = true;
  app.documentListeners.keydown({ key: "Escape", target: pane, preventDefault() {} });
  assert.equal(app.get("people-view").hidden, false);
  app.get("more").click();
  app.get("menu").children.find(el => el.textContent === "Settings").click();
  assert.equal(pane.hidden, false);
  assert.equal(placement.open, false);
  assert.equal(appearance.open, false);
  const dark = appearance.children[1].children[0].children.find(el => el.textContent === "Dark");
  dark.click();
  assert.deepEqual({ ...app.messages.at(-1) }, { type: "theme", theme: "dark" });
  app.receive({ type: "theme", theme: "dark" });
  assert.equal(dark.attributes["aria-pressed"], "true");
});

test("the menu closes when the title bar is pressed, the window loses focus, or … is clicked again", () => {
  const app = people();
  const menu = app.get("menu");
  menu.contains = (target) => target === menu;
  const outside = { closest: () => null };

  app.keepOpenItem();
  app.documentListeners.mousedown({ target: outside });
  assert.equal(menu.hidden, true);

  app.keepOpenItem();
  app.windowListeners.blur();
  assert.equal(menu.hidden, true);

  app.keepOpenItem();
  app.get("more").click();
  assert.equal(menu.hidden, true);
});

test("Keep open toggles the host and is restored on startup", () => {
  const app = people();
  const item = app.keepOpenItem();
  assert.equal(item.attributes.role, "menuitemcheckbox");
  assert.equal(item.attributes["aria-checked"], "false");
  item.click();
  assert.equal(app.storage.get("keepOpen"), "true");
  assert.equal(app.messages.at(-1).type, "keepOpen");
  assert.equal(app.messages.at(-1).on, true);

  const restarted = people(app.storage);
  assert.ok(restarted.messages.some((m) => m.type === "keepOpen" && m.on === true));
  const checked = restarted.keepOpenItem();
  assert.equal(checked.attributes["aria-checked"], "true");
  checked.click();
  assert.equal(restarted.storage.get("keepOpen"), "false");
  assert.equal(restarted.messages.at(-1).on, false);
});

test("only a primary-button drag on the title bar requests a window move", () => {
  const app = people();
  const down = app.get("top").listeners.mousedown;
  const before = app.messages.length;
  down({ button: 2, target: { closest: () => null } });
  down({ button: 0, target: { closest: () => ({}) } });
  assert.equal(app.messages.length, before);
  down({ button: 0, target: { closest: () => null } });
  assert.equal(app.messages.at(-1).type, "drag");
});

test("a completed native drag updates the saved menu state without repeating the host request", () => {
  const app = people();
  const before = app.messages.length;
  app.receive({ type: "keepOpenChanged", on: true });
  assert.equal(app.storage.get("keepOpen"), "true");
  assert.equal(app.keepOpenItem().attributes["aria-checked"], "true");
  assert.equal(app.messages.length, before);
});

test("a preference save failure is reported while Keep open works for this session", () => {
  const app = people(new Map(), new Error("Storage unavailable"));
  app.keepOpenItem().click();
  assert.equal(app.messages.at(-1).type, "keepOpen");
  assert.equal(app.messages.at(-1).on, true);
  assert.equal(app.errors.length, 1);
  assert.equal(app.get("toast").textContent, "Couldn't save Keep open setting.");
});

test("the popup opens app options without a tray icon", () => {
  const app = people();
  app.get("more").click();
  app.get("menu").children.find((child) => child.textContent === "System tray and app options…").click();
  assert.equal(app.messages.at(-1).type, "appOptions");
  assert.equal(app.get("menu").hidden, true);
});

test("Check for updates in the three-dot menu requests an update check and closes the menu", () => {
  const app = people();
  app.get("more").click();
  const item = app.get("menu").children.find((child) => child.textContent === "Check for updates…");
  assert.ok(item, "Expected Check for updates… menu item");
  item.click();
  assert.equal(app.messages.at(-1).type, "checkUpdates");
  assert.equal(app.get("menu").hidden, true);
});
