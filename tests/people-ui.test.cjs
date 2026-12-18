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
  replaceChildren(...children) { this.children = children; }
  set textContent(value) { this.children = [String(value)]; }
  get textContent() { return this.children.map((c) => typeof c === "string" ? c : c.textContent).join(""); }
  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, fn) { this.listeners[name] = fn; }
  getBoundingClientRect() { return { width: 220, height: 250 }; }
  querySelector(tag) { return this.children.find((c) => c.tagName === tag.toUpperCase()); }
  focus() { this.focused = true; }
  select() { this.selected = true; }
  click() { this.listeners.click?.({ target: this, currentTarget: this }); }
}

function people() {
  const elements = new Map([...html.matchAll(/id="([^"]+)"/g)].map((m) => [m[1], new Element()]));
  elements.get("settings-view").hidden = true;
  const messages = [];
  let onMessage;
  const context = createContext({
    document: {
      getElementById: (id) => elements.get(id),
      createElement: (tag) => new Element(tag),
      createElementNS: (_, tag) => new Element(tag),
      addEventListener() {},
    },
    window: {
      chrome: { webview: {
        postMessage: (message) => messages.push(message),
        addEventListener: (_, fn) => { onMessage = fn; },
      } },
      addEventListener() {},
    },
    location: { search: "", href: "https://people.local/" },
    localStorage: { getItem: () => null },
    history: { replaceState() {}, pushState() {} },
    console, setTimeout: () => 1, clearTimeout() {},
    innerWidth: 430, innerHeight: 700,
  });
  runInContext(source, context, { filename: "app.js" });
  return {
    get: (id) => elements.get(id),
    messages,
    run: (expression, person) => {
      context.person = person;
      return runInContext(expression, context);
    },
    reply: (id, data) => onMessage({ data: { type: "data", id, data } }),
    replyOrg: async (person) => {
      const request = messages.filter((m) => m.type === "org").at(-1);
      const data = { person, managers: [], peers: [], reports: [] };
      onMessage({ data: { type: "orgProgress", id: request.id, progress: { stage: "person", person } } });
      onMessage({ data: { type: "data", id: request.id, data } });
      await Promise.resolve();
      await Promise.resolve();
    },
    replyOrgError: async (message) => {
      const request = messages.filter((m) => m.type === "org").at(-1);
      onMessage({ data: { type: "error", id: request.id, message } });
      for (let i = 0; i < 4; i++) await Promise.resolve();
    },
  };
}

function descendants(element) {
  return element.children.flatMap((c) => typeof c === "string" ? [] : [c, ...descendants(c)]);
}
function copyButton(element, label) {
  return descendants(element).find((c) => c.attributes["aria-label"] === label);
}
function menu(app, person) {
  app.run("personMenu({ preventDefault() {}, clientX: 20, clientY: 20 }, person)", person);
  return app.get("person-menu").children.filter((c) => c.tagName === "BUTTON");
}

test("keyboard activation of More replaces the contact menu without a mouse press", () => {
  const app = people();
  menu(app, { name: "Example", email: "example@example.com" });
  assert.equal(app.get("person-menu").hidden, false);
  app.get("more").click();
  assert.equal(app.get("menu").hidden, false);
  assert.equal(app.get("person-menu").hidden, true);
});
const person = {
  id: "directory-user", name: "Demo Person",
  email: "demo@example.com", upn: "demo.signin@signin.example.com",
  phones: ["+1 555 0100"],
};
const username = "demo.signin";

test("right-click copies the username without the domain, and preserves Copy email", () => {
  const app = people();
  const items = menu(app, person);
  items.find((c) => c.textContent === "Copy username").click();
  assert.equal(app.messages.at(-1).type, "copy");
  assert.equal(app.messages.at(-1).text, username);
  assert.equal(app.get("toast").textContent, "Username copied");
  assert.equal(app.get("person-menu").hidden, true);
  items.find((c) => c.textContent === "Copy email").click();
  assert.equal(app.messages.at(-1).text, person.email);
  assert.equal(app.get("toast").textContent, "Email copied");
});

test("contact details copy username, email, and phone with distinct confirmations", () => {
  const app = people();
  const facts = app.run("facts(person)", person);
  for (const [label, value, message] of [
    ["username", username, "Username copied"],
    ["email address", person.email, "Email copied"],
    ["phone number", person.phones[0], "Number copied"],
  ]) {
    copyButton(facts, `Copy ${label}`).click();
    assert.equal(app.messages.at(-1).text, value);
    assert.equal(app.get("toast").textContent, message);
  }
});

test("missing usernames do not fall back to email, while usernames without email remain copyable", () => {
  const app = people();
  for (const upn of [null, undefined, ""]) {
    const contact = { ...person, upn };
    assert.ok(!menu(app, contact).some((c) => c.textContent === "Copy username"));
    const facts = app.run("facts(person)", contact);
    const field = facts.children.find((c) => c.children[0].textContent === "Username");
    assert.equal(field.children[1].textContent, "Not available");
    assert.ok(!copyButton(facts, "Copy username"));
  }
  const contact = { ...person, email: null };
  menu(app, contact).find((c) => c.textContent === "Copy username").click();
  assert.equal(app.messages.at(-1).text, username);
  copyButton(app.run("facts(person)", contact), "Copy username").click();
  assert.equal(app.messages.at(-1).text, username);
});

test("opening a contact adds the username when directory details arrive", async () => {
  const app = people();
  const contact = { ...person, upn: null };
  app.run("renderPerson(person)", contact);
  assert.ok(!copyButton(app.get("scroller"), "Copy username"));
  await app.replyOrg(person);
  copyButton(app.get("scroller"), "Copy username").click();
  assert.equal(app.messages.at(-1).text, username);
  const rows = descendants(app.get("scroller")).filter((c) => c.className?.split(" ").includes("person"));
  rows.at(-1).listeners.contextmenu({ preventDefault() {}, clientX: 20, clientY: 20 });
  app.get("person-menu").children.find((c) => c.textContent === "Copy username").click();
  assert.equal(app.messages.at(-1).text, username);
});

test("org lists show direct report counts for managers only", async () => {
  const app = people();
  const view = { person, managers: [{ id: "boss", name: "Boss" }], peers: [{ id: "peer", name: "Peer" }], reports: [] };
  const section = app.run("h('div', null, orgSection(person))", view);
  const counts = app.messages.filter((m) => m.type === "reportCount");
  assert.deepEqual(counts.map((m) => m.user), ["boss", "peer"]);
  app.reply(counts[0].id, 4);
  app.reply(counts[1].id, "");
  await new Promise((resolve) => setImmediate(resolve));
  const badges = descendants(section).filter((c) => c.className === "report-count");
  assert.equal(badges.length, 2);
  assert.equal(badges[0].textContent, "4 reports");
  assert.equal(badges[0].hidden, false);
  assert.equal(badges[1].attributes.hidden, true);
  app.run("h('div', null, orgSection(person))", view);
  assert.equal(app.messages.filter((m) => m.type === "reportCount").length, 2);
});

test("phone numbers are labeled by type, and plain saved numbers still show as Phone", () => {
  const app = people();
  const labels = (phones) => app.run("facts(person)", { ...person, phones }).children
    .filter((c) => c.children[1].children.some((v) => v.className === "copy-value"))
    .filter((c) => !["Email", "Username"].includes(c.children[0].textContent))
    .map((c) => `${c.children[0].textContent}: ${c.children[1].textContent}`);
  assert.deepEqual(labels([{ number: "+1 555 0100", type: "Business" }, { number: "+1 555 0199", type: "Mobile" }, { number: "+1 555 0142", type: "Other" }]),
    ["Work phone: +1 555 0100", "Mobile: +1 555 0199", "Phone: +1 555 0142"]);
  assert.deepEqual(labels(["+1 555 0100"]), ["Phone: +1 555 0100"]);
  const none = app.run("facts(person)", { ...person, phones: [] }).children.find((c) => c.children[0].textContent === "Phone");
  assert.equal(none.children[1].textContent, "Not available");
});

test("an org chart error shows below the contact card instead of over it", async () => {
  const app = people();
  app.run("renderPerson(person)", person);
  await app.replyOrgError("Couldn't reach Microsoft 365. Check your connection, then try again.");
  assert.notEqual(app.get("status").hidden, false);
  const error = descendants(app.get("scroller")).find((c) => c.className === "org-error");
  // What the native side sends is the sentence the person reads, so the page has to show it unchanged:
  // prefixing it with "Couldn't load org chart. " put our words in front of a message that is already one.
  // Which strings the bridge may send at all is decided on the native side and pinned by FriendlyErrorTests.
  assert.match(error.textContent, /^Couldn't reach Microsoft 365\. Check your connection/);
  assert.ok(descendants(app.get("scroller")).some((c) => c.className === "profile-head"));
  const before = app.messages.filter((m) => m.type === "org").length;
  error.children.at(-1).click();
  assert.equal(app.messages.filter((m) => m.type === "org").length, before + 1);
});

test("showing the window puts the cursor in Search, except on a contact card", () => {
  const app = people();
  app.run("onShown()");
  assert.equal(app.get("search").focused, true);
  assert.equal(app.get("search").selected, true);

  const other = people();
  other.run("state.stack.push(person); onShown()", person);
  assert.notEqual(other.get("search").focused, true);
});

test("current meeting card is omitted when there are no other attendees", async () => {
  const app = people();
  const meetingReq = app.messages.find((m) => m.type === "meeting");
  assert.ok(meetingReq);
  app.reply(meetingReq.id, { subject: "Focus time", start: "2026-01-01T09:30:00Z", end: "2026-01-01T10:30:00Z", people: [] });
  await new Promise((resolve) => setImmediate(resolve));
  const slot = app.run("meetingSlot");
  assert.equal(slot.children.length, 0);

  app.run("delete cache.meeting; fillMeetingSlot(meetingSlot)");
  const nextReq = app.messages.filter((m) => m.type === "meeting").at(-1);
  app.reply(nextReq.id, { subject: "Standup", start: "2026-01-01T09:30:00Z", end: "2026-01-01T10:30:00Z", people: [person] });
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(slot.children.length, 1);
  assert.match(slot.children[0].textContent, /In your current meeting/);
  assert.match(slot.children[0].textContent, /Standup/);
});
