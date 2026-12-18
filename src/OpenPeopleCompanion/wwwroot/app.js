"use strict";

// ---------- host bridge ----------
const host = window.chrome && window.chrome.webview;
const demo = !host || location.search.includes("demo");
const pending = new Map();
let nextId = 1;

function send(msg) { if (host) host.postMessage(msg); }

// Asks the app for data: search, org, recent or photo. Resolves with the reply's data.
function request(type, payload, onProgress) {
  if (demo) return Promise.resolve(demoReply(type, payload || {}));
  const id = nextId++;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject, onProgress });
    send({ type, id, ...payload });
  });
}

if (host) {
  host.addEventListener("message", (e) => {
    const m = e.data;
    if (m.type === "orgProgress") {
      pending.get(m.id)?.onProgress?.(m.progress);
    } else if (m.type === "data" || m.type === "error") {
      const p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      m.type === "data" ? p.resolve(m.data) : p.reject(new Error(m.message));
    } else if (m.type === "refresh") {
      refresh();
    } else if (m.type === "shown") {
      onShown();
    } else if (m.type === "keepOpenChanged") {
      setKeepOpen(m.on, false);
    } else options.message(m);
  });
}

// ---------- helpers ----------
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
const $ = (id) => document.getElementById(id);
const svg = (d) => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 20 20"); s.innerHTML = d; return s; };
const ICONS = {
  back: '<path d="M12.35 15.85a.5.5 0 0 1-.7 0l-5.5-5.5a.5.5 0 0 1 0-.7l5.5-5.5a.5.5 0 0 1 .7.7L7.21 10l5.14 5.15a.5.5 0 0 1 0 .7Z"/>',
  chat: '<path d="M10 2a8 8 0 1 1-3.61 15.14l-.12-.07-3.65.92a.5.5 0 0 1-.62-.45v-.08l.01-.08.92-3.64-.06-.11A7.95 7.95 0 0 1 2.05 10.5L2 10a8 8 0 0 1 8-8Zm0 1a7 7 0 0 0-6.1 10.42.5.5 0 0 1 .06.28l-.02.1-.75 3.01 3.02-.75a.5.5 0 0 1 .19-.01l.1.03.09.04A7 7 0 1 0 10 3Z"/>',
  call: '<path d="m6.99 2.07.9-.27a2 2 0 0 1 2.38 1.08l.71 1.58a2 2 0 0 1-.46 2.28l-1.32 1.23a.5.5 0 0 0-.15.31c-.04.35.2 1.03.74 1.98.4.68.76 1.16 1.08 1.44.22.2.34.24.4.22l1.75-.53a2 2 0 0 1 2.21.73l1.01 1.4a2 2 0 0 1-.24 2.63l-.7.66a3 3 0 0 1-2.9.68c-2.07-.64-3.98-2.53-5.72-5.55C3.14 8.94 2.5 6.34 3.03 4.2a3 3 0 0 1 1.91-2.13Z"/>',
  mail: '<path d="M15.5 4A2.5 2.5 0 0 1 18 6.5v8a2.5 2.5 0 0 1-2.5 2.5h-11A2.5 2.5 0 0 1 2 14.5v-8A2.5 2.5 0 0 1 4.5 4h11ZM17 7.96l-6.75 3.97a.5.5 0 0 1-.42.04l-.08-.04L3 7.96v6.54c0 .83.67 1.5 1.5 1.5h11c.83 0 1.5-.67 1.5-1.5V7.96ZM15.5 5h-11C3.67 5 3 5.67 3 6.5v.3l7 4.12 7-4.12v-.3c0-.83-.67-1.5-1.5-1.5Z"/>',
  copy: '<path d="M6 3.5A1.5 1.5 0 0 1 7.5 2h9A1.5 1.5 0 0 1 18 3.5v10a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 6 13.5v-10Zm1.5-.5a.5.5 0 0 0-.5.5v10c0 .28.22.5.5.5h9a.5.5 0 0 0 .5-.5v-10a.5.5 0 0 0-.5-.5h-9ZM4 5H3.5A1.5 1.5 0 0 0 2 6.5v10A1.5 1.5 0 0 0 3.5 18h9a1.5 1.5 0 0 0 1.5-1.5V16h-1v.5a.5.5 0 0 1-.5.5h-9a.5.5 0 0 1-.5-.5v-10a.5.5 0 0 1 .5-.5H4V5Z"/>',
  meet: '<path d="M14.5 3A2.5 2.5 0 0 1 17 5.5v9a2.5 2.5 0 0 1-2.5 2.5h-9A2.5 2.5 0 0 1 3 14.5v-9A2.5 2.5 0 0 1 5.5 3h9ZM16 7H4v7.5c0 .83.67 1.5 1.5 1.5h9c.83 0 1.5-.67 1.5-1.5V7Zm-6 1.5c.28 0 .5.22.5.5v1.5H12a.5.5 0 0 1 0 1h-1.5V13a.5.5 0 0 1-1 0v-1.5H8a.5.5 0 0 1 0-1h1.5V9c0-.28.22-.5.5-.5Z"/>',
  star: '<path d="M9.1 2.9a1 1 0 0 1 1.8 0l1.93 3.91 4.31.63a1 1 0 0 1 .56 1.7l-3.12 3.05.73 4.3a1 1 0 0 1-1.45 1.05L10 15.51l-3.86 2.03a1 1 0 0 1-1.45-1.05l.74-4.3L2.3 9.14a1 1 0 0 1 .56-1.7l4.31-.63L9.1 2.9Z"/>',
};
const icon = (name) => svg(ICONS[name]);

function toast(text) {
  const el = $("toast");
  el.textContent = text;
  el.hidden = false;
  clearTimeout(toast.t);
  toast.t = setTimeout(() => (el.hidden = true), 2000);
}

function showMenu(x, y, items) {
  options.close();
  const el = $("person-menu");
  el.replaceChildren(...items.filter(Boolean).map((it) => it === "-" ? h("hr") :
    h("button", { role: "menuitem", ...it[2], onclick: () => { hideMenu(); it[1](); } }, it[0])));
  el.hidden = false;
  const r = el.getBoundingClientRect();
  el.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 4)) + "px";
  el.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 4)) + "px";
  el.querySelector("button")?.focus();
}
function hideMenu() { $("person-menu").hidden = true; }

function showStatus(text, retry) {
  const el = $("status");
  el.replaceChildren();
  if (!text) { el.hidden = true; return; }
  el.append(text);
  if (retry) el.append(" ", h("a", { onclick: retry }, "Try again"));
  el.hidden = false;
}

// ---------- state ----------
const state = {
  tab: ["top", "favorites", "recent", "org"].includes(localStorage.getItem("tab")) ? localStorage.getItem("tab") : "top",
  query: "",
  stack: [],          // people opened from a list; the last one is shown
  lastShown: Date.now(),
  keepOpen: localStorage.getItem("keepOpen") === "true",
};
const navigation = new Map();
let nextNavigationId = 0;
function saveNavigation(replace = false) {
  const id = ++nextNavigationId;
  navigation.set(id, { tab: state.tab, query: state.query, stack: [...state.stack] });
  history[replace ? "replaceState" : "pushState"]({ peopleNav: id }, "", location.href);
}
window.addEventListener("popstate", (e) => {
  const previous = navigation.get(e.state?.peopleNav);
  state.tab = previous?.tab || state.tab;
  state.query = previous?.query || "";
  state.stack = previous ? [...previous.stack] : [];
  $("search").value = state.query;
  localStorage.setItem("tab", state.tab);
  if (!previous) saveNavigation(true);
  render();
});
let cache = {};       // promises keyed by what they load
const photos = new Map();
const reportCounts = new Map();
const orgCache = new Map();
const prefetchQueue = [];
const queuedPrefetch = new Set();
let activePrefetch = 0;
let hoverPrefetchTimer;
const ORG_TTL = 5 * 60000;

function cached(key, load) {
  if (!cache[key]) cache[key] = load().catch((err) => { delete cache[key]; throw err; });
  return cache[key];
}
const keyOf = (p) => p.id || p.upn || p.email;
const me = () => org({ id: "me" });
function org(p, full = false, onProgress) {
  const key = keyOf(p);
  if (!key) return Promise.reject(new Error("This person has no directory identifier."));
  const cacheKey = `${key.toLowerCase()}:${full ? "full" : "short"}`;
  let entry = orgCache.get(cacheKey);
  if (entry?.updatedAt && Date.now() - entry.updatedAt > ORG_TTL) { orgCache.delete(cacheKey); entry = null; }
  if (!entry) {
    entry = { view: { person: p, managers: [], peers: [], reports: [] }, listeners: new Set(), updatedAt: 0 };
    orgCache.set(cacheKey, entry);
    entry.promise = request("org", { key, full }, (part) => {
      if (part.stage === "person") entry.view.person = part.person;
      else entry.view[part.stage] = part.people;
      for (const listener of entry.listeners) listener(entry.view);
    }).then((view) => {
      entry.view = view;
      entry.updatedAt = Date.now();
      for (const listener of entry.listeners) listener(view);
      return view;
    }, (err) => {
      if (orgCache.get(cacheKey) === entry) orgCache.delete(cacheKey);
      throw err;
    });
  }
  if (onProgress) {
    entry.listeners.add(onProgress);
    onProgress(entry.view);
    entry.promise.then(() => entry.listeners.delete(onProgress), () => entry.listeners.delete(onProgress));
  }
  return entry.promise;
}

function drainPrefetch() {
  while (activePrefetch < 2 && prefetchQueue.length) {
    const p = prefetchQueue.shift();
    queuedPrefetch.delete(keyOf(p).toLowerCase());
    activePrefetch++;
    org(p).then(() => { activePrefetch--; drainPrefetch(); },
      (err) => { console.warn("Org prefetch failed:", err); activePrefetch--; drainPrefetch(); });
  }
}
function prefetchOrg(p) {
  const key = keyOf(p)?.toLowerCase();
  const entry = orgCache.get(`${key}:short`);
  if (!key || queuedPrefetch.has(key) || (entry && (!entry.updatedAt || Date.now() - entry.updatedAt < ORG_TTL))) return;
  if (prefetchQueue.length >= 2) return;
  queuedPrefetch.add(key);
  prefetchQueue.push(p);
  drainPrefetch();
}

function refresh() {
  cache = {};
  orgCache.clear();
  prefetchQueue.length = 0;
  queuedPrefetch.clear();
  clearTimeout(hoverPrefetchTimer);
  photos.clear();
  reportCounts.clear();
  send({ type: "reset" });
  render();
}

function onShown() {
  if (Date.now() - state.lastShown > 10 * 60000) { delete cache.top; delete cache.recent; render(); }
  else if (meetingSlot) fillMeetingSlot(meetingSlot);
  state.lastShown = Date.now();
  // Leave focus alone on a contact card so Backspace and Esc still go back.
  if ($("settings-view").hidden && !state.stack.length) { $("search").focus(); $("search").select(); }
}

// ---------- current meeting (top of the Top tab) ----------
let meetingSlot = null, meetingTimer;
function currentMeeting() {
  if (!cache.meeting || Date.now() - cache.meeting.at > 60000) {
    cache.meeting = { at: Date.now(), promise: request("meeting").then((m) => m?.people?.length ? m : null,
      (err) => { console.warn("Current meeting lookup failed:", err); return null; }) };
  }
  return cache.meeting.promise;
}
function fillMeetingSlot(slot) {
  meetingSlot = slot;
  clearTimeout(meetingTimer);
  currentMeeting().then((m) => {
    if (meetingSlot !== slot) return;
    slot.replaceChildren(...(m ? [meetingCard(m)] : []));
    // Hide the card, or show the next meeting, as soon as this one ends.
    if (m) meetingTimer = setTimeout(() => { delete cache.meeting; fillMeetingSlot(slot); },
      Math.max(5000, Date.parse(m.end) - Date.now() + 1000));
  });
}
function meetingCard(m) {
  const shown = m.people.slice(0, 3), others = m.people.length - 2;
  const names = m.people.slice(0, 2).map((p) => p.name).join(", ") + (others > 0 ? `, plus ${others} other${others === 1 ? "" : "s"}` : "");
  return h("button", { class: "meeting-card", onclick: () => openMeeting(m), title: m.subject },
    h("div", { class: "meeting-faces" }, shown.map((p) => avatar(p)),
      m.people.length > 3 && h("div", { class: "avatar more-faces", "aria-hidden": "true" }, `+${m.people.length - 3}`)),
    h("div", { class: "info" },
      h("div", { class: "name" }, "In your current meeting"),
      h("div", { class: "sub" }, m.subject),
      h("div", { class: "sub" }, names)));
}
function openMeeting(m) {
  state.stack.push({ meeting: m });
  saveNavigation();
  render();
  $("scroller").scrollTop = 0;
}
function renderMeeting(m) {
  const back = h("button", { class: "back", onclick: goBack }, icon("back"), state.stack.length > 1 ? "Back" : "All people");
  return show(async () => [back, h("div", { class: "meeting-title" }, `${m.subject} (${m.people.length})`), list(m.people, "", true)]);
}

// ---------- favorites (kept in this app's WebView storage) ----------
function favorites() { try { return JSON.parse(localStorage.getItem("favorites")) || []; } catch { return []; } }
const isFavorite = (p) => !!p.email && favorites().some((f) => f.email.toLowerCase() === p.email.toLowerCase());
function toggleFavorite(p) {
  if (!p.email) return;
  const list = favorites().filter((f) => f.email.toLowerCase() !== p.email.toLowerCase());
  const adding = list.length === favorites().length;
  if (adding) list.push(p);
  localStorage.setItem("favorites", JSON.stringify(list.sort((a, b) => a.name.localeCompare(b.name))));
  toast(adding ? "Added to favorites" : "Removed from favorites");
  render();
}

// ---------- avatars ----------
function initials(name) {
  const parts = name.replace(/\(.*?\)|\[.*?\]/g, "").trim().split(/\s+/).filter(Boolean);
  return ((parts[0]?.[0] || "") + (parts.length > 1 ? parts[parts.length - 1][0] : "")).toUpperCase() || "?";
}
const AVATAR_COLORS = ["#c50f1f", "#a74109", "#986f0b", "#0b6a0b", "#038387", "#005b70", "#0078d4", "#4f6bed", "#5c2e91", "#8764b8", "#881798", "#c239b3", "#498205", "#5d5a58"];
function avatarColor(s) { let n = 0; for (const c of s) n = (n * 31 + c.charCodeAt(0)) >>> 0; return AVATAR_COLORS[n % AVATAR_COLORS.length]; }

function avatar(p, size) {
  const el = h("div", { class: "avatar" + (size ? " " + size : ""), style: { "--c": avatarColor(p.email || p.name) }, "aria-hidden": "true" }, initials(p.name));
  if (p.email) {
    const key = p.email.toLowerCase();
    if (!photos.has(key)) photos.set(key, request("photo", { email: p.email }).catch(() => ""));
    photos.get(key).then((src) => { if (src) el.replaceChildren(h("img", { src, alt: "" })); });
  }
  return el;
}

// Fills in how many direct reports someone has, so managers stand out in org lists.
function reportBadge(p) {
  const el = h("span", { class: "report-count", hidden: true });
  const key = p.id?.toLowerCase();
  if (!key) return el;
  if (!reportCounts.has(key)) reportCounts.set(key, request("reportCount", { user: p.id }).catch(() => ""));
  reportCounts.get(key).then((n) => {
    if (!(n > 0)) return;
    el.textContent = `${n} report${n === 1 ? "" : "s"}`;
    el.title = `${n} direct report${n === 1 ? "" : "s"}`;
    el.hidden = false;
  });
  return el;
}

// ---------- rendering ----------
const subtitle = (p) => [p.title, p.department].filter(Boolean).join(" · ") || p.email || "";

function personRow(p, opts = {}) {
  return h("div", {
    class: "person" + (opts.current ? " current" : ""), style: opts.depth != null ? { "--depth": opts.depth } : null,
    oncontextmenu: (e) => personMenu(e, p),
  }, h("button", { class: "person-main", title: p.email || p.name, onclick: () => openPerson(p),
    onpointerenter: () => { if (opts.quickActions) hoverPrefetchTimer = setTimeout(() => prefetchOrg(p), 350); },
    onpointerleave: () => clearTimeout(hoverPrefetchTimer),
    onfocus: () => { if (opts.quickActions) prefetchOrg(p); } },
    avatar(p, opts.small ? "small" : ""), h("div", { class: "info" },
      h("div", { class: "name" }, p.name), h("div", { class: "sub" }, subtitle(p))),
    opts.reports && reportBadge(p)),
  opts.quickActions && p.email && h("div", { class: "quick-actions" },
    h("button", { title: `Chat with ${p.name} in Teams`, "aria-label": `Chat with ${p.name} in Teams`,
      onclick: () => chat(p) }, icon("chat")),
    h("button", { title: `Copy ${p.name}'s email`, "aria-label": `Copy ${p.name}'s email`,
      onclick: () => copyEmail(p) }, icon("copy"))));
}

function list(people, empty, quickActions = false) {
  return people.length ? people.map((p) => personRow(p, { quickActions })) : [h("div", { class: "empty" }, empty)];
}

// Shows a few people and a "Show all" link for long lists, such as big teams.
function collapsible(title, people, limit) {
  const box = h("div");
  const draw = (all) => box.replaceChildren(h("div", { class: "section" }, `${title} (${people.length})`),
    ...(all ? people : people.slice(0, limit)).map((p) => personRow(p, { reports: true })),
    ...(!all && people.length > limit ? [h("button", { class: "more-btn", onclick: () => draw(true) }, "Show all")] : []));
  draw(people.length <= limit + 2);
  return box;
}

function orgSection(view, showFullChain) {
  const depth = view.managers.length;
  return [
    depth > 0 && h("div", { class: "section" }, "Reports to"),
    showFullChain && h("button", { class: "more-btn", onclick: showFullChain }, "Show full org chain"),
    h("div", { class: "chain" },
      view.managers.map((m, i) => personRow(m, { depth: i, small: true, reports: true })),
      personRow(view.person, { depth, current: true })),
    view.reports.length > 0 && collapsible("Direct reports", view.reports, 10),
    view.peers.length > 0 && collapsible("Works with", view.peers, 6),
  ];
}

let renderToken = 0;
async function show(build) {
  const token = ++renderToken;
  const scroller = $("scroller");
  showStatus("");
  const slow = setTimeout(() => token === renderToken && showStatus("Loading…"), 250);
  try {
    const kids = await build();
    if (token !== renderToken) return;
    scroller.replaceChildren(...kids.flat().filter(Boolean));
    showStatus("");
  } catch (err) {
    if (token !== renderToken) return;
    scroller.replaceChildren();
    showStatus(friendly(err), () => render());
  } finally { clearTimeout(slow); }
}

function friendly(err, what = "people") {
  const m = String(err && err.message || err);
  if (/sign.?in/i.test(m)) return "Choose Sign in under System tray and app options to see people.";
  // The native side sends exactly one sentence written for a person, so it is the whole message; prefixing
  // it used to wrap "Couldn't reach Microsoft 365." inside "Couldn't load people. ". `what` still speaks in
  // the one case where nothing else does - a rejection with no message at all.
  return m || `Couldn't load ${what}.`;
}

function render() {
  meetingSlot = null;
  clearTimeout(meetingTimer);
  $("scroller").classList.toggle("profile-view", state.stack.length > 0);
  for (const b of $("tabs").children) b.setAttribute("aria-selected", String(!state.stack.length && !state.query && b.dataset.tab === state.tab));
  if (state.stack.length) {
    const top = state.stack[state.stack.length - 1];
    return top.meeting ? renderMeeting(top.meeting) : renderPerson(top);
  }
  if (state.query) {
    const q = state.query;
    return show(async () => list(await cached("search:" + q.toLowerCase(), () => request("search", { q, size: 25 })), "No people found.", true));
  }
  switch (state.tab) {
    case "favorites": return show(async () => list(favorites(), "No favorites yet. Open someone and tap the star."));
    case "recent": return show(async () => {
      const mine = await me();
      return list(await cached("recent", () => request("recent", { me: mine.person.email || "" })), "Nobody from your recent meetings.");
    });
    case "org": return show(async () => {
      const view = await me();
      return orgSection(view, view.hasMoreManagers ? () => show(async () => orgSection(await org({ id: "me" }, true))) : null);
    });
    default: return show(async () => {
      const slot = h("div", { class: "meeting-slot" });
      fillMeetingSlot(slot);
      const people = await cached("top", () => request("search", { q: "", size: 30 }));
      people.slice(0, 2).forEach(prefetchOrg);
      return [slot, list(people, "No people yet.")];
    });
  }
}

function renderPerson(p) {
  const back = h("button", { class: "back", onclick: goBack }, icon("back"), state.stack.length > 1 ? "Back" : "All people");
  // Show the card right away; the org chart walk can take a few seconds.
  const token = ++renderToken;
  const head = h("div", { class: "profile-head" }, card(p), facts(p));
  const slot = h("div", null);
  let displayed = { person: p, managers: [], peers: [], reports: [] };
  showStatus("");
  $("scroller").replaceChildren(back, head, slot);
  const fail = (err) => {
    if (token !== renderToken) return;
    slot.querySelector(".org-loading")?.remove();
    slot.append(h("div", { class: "org-error" }, friendly(err, "org chart"), " ",
      h("a", { onclick: () => renderPerson(p) }, "Try again")));
  };
  const update = (view, loading = true) => {
    if (token !== renderToken) return;
    displayed = view;
    if (view.person !== p && head.dataset.loaded !== "true") {
      const person = { ...p, ...Object.fromEntries(Object.entries(view.person).filter(([, v]) => v != null && v.length !== 0)) };
      head.replaceChildren(...[card(person), facts(person)].flat().filter(Boolean));
      head.dataset.loaded = "true";
    }
    const showFullChain = view.hasMoreManagers && !loading ? () => {
        org(p, true, (next) => update({
          ...next,
          managers: next.managers.length >= displayed.managers.length ? next.managers : displayed.managers,
          peers: displayed.peers,
          reports: displayed.reports,
        }, true)).then((next) => update(next, false), fail);
      } : null;
    slot.replaceChildren(...[...orgSection(view, showFullChain).flat(),
      loading ? h("div", { class: "org-loading" }, "Loading org chart…") : null].filter(Boolean));
  };
  org(p, false, (view) => update(view)).then((view) => update(view, false), fail);
}

function card(p) {
  const fav = isFavorite(p);
  const action = (name, label, fn, on) => h("button", { class: "action" + (on ? " on" : ""), onclick: fn, title: label }, icon(name), label);
  return [
    h("div", { class: "card" }, avatar(p, "big"),
      h("div", { class: "card-meta" }, h("div", { class: "name selectable" }, p.name),
        p.title && h("div", { class: "sub selectable" }, p.title),
        p.department && h("div", { class: "sub selectable" }, p.department))),
    p.email && h("div", { class: "actions" },
      action("chat", "Chat", () => chat(p)),
      action("call", "Call", () => call(p)),
      action("mail", "Email", () => send({ type: "mail", to: p.email, subject: "" })),
      action("meet", "Meet", () => meet(p)),
      action("star", fav ? "Favorite" : "Add", () => toggleFavorite(p), fav)),
  ];
}

// The sign-in name (UPN) without the domain, e.g. "dana" from "dana@contoso.com".
const usernameOf = (p) => (p.upn || "").split("@")[0];
// Favorites saved before phone types existed store plain numbers, which show as "Phone".
const PHONE_LABELS = { Business: "Work phone", Mobile: "Mobile", Home: "Home phone" };

function facts(p) {
  const field = (label, content) => h("div", { class: "fact" },
    h("div", { class: "k" }, label), h("div", { class: "v" }, content));
  const copyable = (value, label, message) => h("div", { class: "copy-value" },
    h("span", { class: "contact-text selectable", title: value }, value),
    h("button", { class: "copy-field", title: `Copy ${label}`, "aria-label": `Copy ${label}`,
      onclick: () => copyText(value, message) }, icon("copy")));
  const username = usernameOf(p);
  const phones = (p.phones || []).map((n) => typeof n === "string" ? { number: n } : n).filter((n) => n.number);
  return h("div", { class: "facts" },
    field("Email", p.email ? copyable(p.email, "email address", "Email copied") : "Not available"),
    field("Username", username ? copyable(username, "username", "Username copied") : "Not available"),
    phones.length ? phones.map((n) => field(PHONE_LABELS[n.type] || "Phone", copyable(n.number, "phone number", "Number copied")))
      : field("Phone", "Not available"),
    field("Office", h("span", { class: "contact-text selectable", title: p.office || "" }, p.office || "Not available")),
    field("Company", h("span", { class: "contact-text selectable", title: p.company || "" }, p.company || "Not available")));
}

// ---------- actions (deep links into Teams and Outlook) ----------
const users = (p) => encodeURIComponent(p.email);
function copyText(value, message) { send({ type: "copy", text: value }); toast(message); }
function copyEmail(p) { copyText(p.email, "Email copied"); }
function chat(p) { send({ type: "join", url: `https://teams.microsoft.com/l/chat/0/0?users=${users(p)}` }); }
function call(p) { send({ type: "join", url: `https://teams.microsoft.com/l/call/0/0?users=${users(p)}` }); }
function meet(p) { send({ type: "open", url: `https://outlook.office.com/calendar/deeplink/compose?to=${users(p)}` }); }

function personMenu(e, p) {
  e.preventDefault();
  showMenu(e.clientX, e.clientY, [
    ["Open", () => openPerson(p)],
    p.email && ["Chat in Teams", () => chat(p)],
    p.email && ["Call in Teams", () => call(p)],
    p.email && ["Send email", () => send({ type: "mail", to: p.email, subject: "" })],
    p.email && ["Schedule a meeting", () => meet(p)],
    "-",
    p.email && ["Copy email", () => copyEmail(p)],
    usernameOf(p) && ["Copy username", () => copyText(usernameOf(p), "Username copied")],
    p.email && [isFavorite(p) ? "Remove from favorites" : "Add to favorites", () => toggleFavorite(p)],
  ]);
}

function openPerson(p) {
  const top = state.stack[state.stack.length - 1];
  if (top && !top.meeting && keyOf(top) === keyOf(p)) return;
  state.stack.push(p);
  saveNavigation();
  render();
  $("scroller").scrollTop = 0;
}
function goBack() { if (state.stack.length) history.back(); }

function setKeepOpen(on, notifyHost = true) {
  state.keepOpen = on;
  try { localStorage.setItem("keepOpen", String(on)); }
  catch (err) { console.error(err); toast("Couldn't save Keep open setting."); }
  if (notifyHost) send({ type: "keepOpen", on });
  options.sync();
}

// ---------- wiring ----------
$("top").addEventListener("mousedown", (e) => {
  if (e.button === 0 && !e.target.closest("button")) send({ type: "drag" });
});
for (const b of $("tabs").children) b.onclick = () => {
  const wasPerson = state.stack.length > 0;
  state.tab = b.dataset.tab;
  localStorage.setItem("tab", state.tab);
  state.stack = [];
  state.query = "";
  $("search").value = "";
  saveNavigation(!wasPerson);
  render();
};

const options = companionMenu({
  trigger: $("more"), content: [$("people-view")], dismissOverlays: hideMenu,
  keepOpen: () => state.keepOpen, toggleKeepOpen: () => setKeepOpen(!state.keepOpen),
  actions: [
    ["refresh", h("button", { onclick: () => { options.close(); refresh(); } }, "Refresh")],
    ["open", h("button", { disabled: !host, onclick: () => {
      options.close();
      send({ type: "open", url: "https://outlook.office.com/people/" });
    } }, "Open Outlook People")],
  ],
});

let searchTimer;
$("search").addEventListener("input", (e) => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => {
    const wasPerson = state.stack.length > 0;
    state.query = e.target.value.trim();
    state.stack = [];
    saveNavigation(!wasPerson);
    render();
  }, 250);
});

// mousedown, not click: dragging the header starts a native move that swallows the click.
document.addEventListener("mousedown", (e) => { if (!$("person-menu").contains(e.target)) hideMenu(); }, true);
window.addEventListener("blur", hideMenu);
document.addEventListener("contextmenu", (e) => { if (!e.defaultPrevented && e.target.tagName !== "INPUT") e.preventDefault(); });
document.addEventListener("keydown", (e) => {
  if (!$("menu").hidden && e.altKey && (e.key === "ArrowLeft" || e.key === "ArrowRight")) {
    e.preventDefault();
    return;
  }
  if (options.handleKey(e)) return;
  const inInput = e.target.tagName === "INPUT";
  if ((e.ctrlKey && e.key.toLowerCase() === "f") || (!inInput && e.key === "/")) {
    e.preventDefault();
    options.close();
    if (!$("settings-view").hidden) options.showSettings(false);
    $("search").focus();
    return;
  }
  if (!$("settings-view").hidden) {
    if (e.key === "Escape" || e.key === "Backspace" || (e.altKey && e.key === "ArrowLeft")) {
      e.preventDefault();
      options.showSettings(false);
    }
    return;
  }
  if (e.altKey && e.key === "ArrowLeft" && state.stack.length) { e.preventDefault(); goBack(); }
  else if (e.altKey && e.key === "ArrowRight") { e.preventDefault(); history.forward(); }
  else if (e.key === "Escape") {
    if (!$("person-menu").hidden) hideMenu();
    else if (state.stack.length) goBack();
    else if (state.query || (inInput && e.target.value)) { $("search").value = ""; state.query = ""; saveNavigation(true); render(); }
    else send({ type: "hide" });
  } else if (!inInput && e.key === "Backspace" && state.stack.length) goBack();
});

saveNavigation(true);
if (state.keepOpen) send({ type: "keepOpen", on: true });
render();

// ---------- demo data (used when opened outside the app, e.g. for screenshots) ----------
function demoReply(type, m) {
  const P = (id, name, title, department, manager) => ({ id, name, email: id + "@example.com", upn: id + "@example.com", title, department,
    office: "Building 42", company: "Contoso", phones: [{ number: "+1 555 0100", type: "Business" }, { number: "+1 555 0199", type: "Mobile" }], manager });
  const people = [
    P("dana", "Dana Whitfield", "Chief Executive Officer", "Office of the CEO", null),
    P("avery", "Avery Lee", "Corporate Vice President", "Developer Division", "dana"),
    P("chris", "Chris Park", "Partner Director of Product", "Developer Division", "avery"),
    P("you", "Jordan Smith", "Principal Product Manager", "Developer Tools", "chris"),
    P("morgan", "Morgan Diaz", "Senior Software Engineer", "Developer Tools", "you"),
    P("sam", "Sam Rivera", "Software Engineer II", "Developer Tools", "you"),
    P("riley", "Riley Chen", "Senior Designer", "Developer Tools", "you"),
    P("taylor", "Taylor Brooks", "Principal Product Manager", "Developer Tools", "chris"),
    P("jamie", "Jamie Fox", "Product Manager", "Developer Tools", "chris"),
    P("casey", "Casey Morgan", "Director of Engineering", "Developer Division", "avery"),
  ];
  const byId = Object.fromEntries(people.map((p) => [p.id, p]));
  const kids = (id) => people.filter((p) => p.manager === id);
  if (type === "search") return people.filter((p) => p.id !== "you" && p.name.toLowerCase().includes((m.q || "").toLowerCase()));
  if (type === "recent") return [byId.morgan, byId.taylor, byId.sam];
  if (type === "meeting") return { subject: "Weekly design review", start: new Date(Date.now() - 10 * 60000).toISOString(),
    end: new Date(Date.now() + 20 * 60000).toISOString(), people: [byId.morgan, byId.riley, byId.taylor, byId.sam, byId.jamie, byId.casey] };
  if (type === "photo") return "";
  if (type === "reportCount") return kids(m.user).length;
  if (type === "org") {
    const person = m.key === "me" ? byId.you : byId[m.key] || people.find((p) => p.email === m.key);
    const managers = [];
    for (let id = person.manager; id && managers.length < (m.full ? 15 : 3); id = byId[id].manager) managers.unshift(byId[id]);
    return { person, managers, peers: person.manager ? kids(person.manager).filter((p) => p !== person) : [],
      reports: kids(person.id), hasMoreManagers: !m.full && managers.length === 3 && !!managers[0].manager };
  }
}
