"use strict";

const Model = (() => {
  const emptyGroups = () => [0, 1, 2].map(priority =>
    ({ priority, files: [], next: 0, more: false, loading: false, error: "" }));
  const flatten = groups => {
    const files = new Map();
    for (const group of groups) for (const file of group.files) if (!files.has(file.key)) files.set(file.key, file);
    return [...files.values()];
  };
  const initial = mode => ({
    mode, query: "", extensions: [], files: [], groups: emptyGroups(), selectedGroups: [0, 1, 2], phase: "idle",
    generation: 0, revision: 0, request: 0, elapsedMs: 0, discarded: 0,
    preference: "desktop", sort: "grouped", scope: "filename", defaultScope: "filename", notice: "", error: ""
  });
  const current = (s, a) => a.generation === s.generation && a.revision === s.revision && a.request === s.request;
  function reduce(s, a) {
    switch (a.type) {
      case "change": return { ...s, query: a.query ?? s.query, extensions: a.extensions ?? s.extensions,
        scope: a.scope ?? s.scope, defaultScope: a.defaultScope ?? s.defaultScope,
        revision: s.revision + 1, files: [], groups: emptyGroups(), phase: "idle", error: "", notice: "", elapsedMs: 0 };
      case "begin": return { ...s, request: a.request, phase: "loading", error: "", notice: "" };
      case "success": {
        if (!current(s, a)) return { ...s, discarded: s.discarded + 1 };
        const seen = new Set();
        const groups = a.page.groups.map(group => ({
          ...group,
          files: group.files.filter(file => {
            if (seen.has(file.key)) return false;
            seen.add(file.key);
            return true;
          }),
          loading: false,
          error: ""
        }));
        return { ...s, groups, files: flatten(groups), elapsedMs: a.page.elapsedMs,
          notice: a.page.notice || "", phase: "ready" };
      }
      case "groupBegin": {
        if (a.generation !== s.generation || a.revision !== s.revision) return s;
        const groups = s.groups.map(group => group.priority === a.priority
          ? { ...group, loading: true, error: "" } : group);
        return { ...s, groups, request: a.request, phase: "loading-more" };
      }
      case "groupSuccess": {
        if (!current(s, a)) return { ...s, discarded: s.discarded + 1 };
        const existing = new Set(s.groups.flatMap(group => group.files.map(file => file.key)));
        const groups = s.groups.map(group => {
          if (group.priority !== a.page.priority) return group;
          const files = [...group.files];
          for (const file of a.page.files) if (!existing.has(file.key)) {
            existing.add(file.key);
            files.push(file);
          }
          return { ...group, files, next: a.page.next, more: a.page.more, loading: false, error: "" };
        });
        return { ...s, groups, files: flatten(groups), elapsedMs: a.page.elapsedMs,
          notice: a.page.notice || s.notice, phase: "ready" };
      }
      case "groupFailure": {
        if (!current(s, a)) return { ...s, discarded: s.discarded + 1 };
        const groups = s.groups.map(group => group.priority === a.priority
          ? { ...group, loading: false, error: a.message } : group);
        return { ...s, groups, phase: "ready" };
      }
      case "selectGroup": {
        const selected = new Set(s.selectedGroups);
        if (selected.has(a.priority)) selected.delete(a.priority);
        else selected.add(a.priority);
        return { ...s, selectedGroups: [...selected] };
      }
      case "failure":
        if (!current(s, a)) return { ...s, discarded: s.discarded + 1 };
        return { ...s, phase: "error", error: a.message };
      case "cancel": return { ...s, revision: s.revision + 1, phase: "idle",
        groups: s.groups.map(group => ({ ...group, loading: false })), notice: "Search cancelled." };
      case "reset": return { ...initial(a.mode ?? s.mode), preference: s.preference, sort: s.sort,
        scope: s.defaultScope, defaultScope: s.defaultScope,
        generation: s.generation + 1, revision: s.revision + 1, notice: a.message ?? "" };
      case "preference": return { ...s, preference: a.value };
      case "sort": return { ...s, sort: a.value };
      case "notice": return { ...s, notice: a.message };
      default: throw new Error("Unknown file view action.");
    }
  }
  return { initial, reduce };
})();

const $ = id => document.getElementById(id);
const host = location.protocol === "https:" && location.hostname === "app.openfilescompanion" ? window.chrome?.webview : null;
let state = Model.initial(host && !new URLSearchParams(location.search).has("demo") ? "live" : "demo");
const pending = new Map();
let bridgeId = 0, searchId = 0, timer, keepOpen = false;
const groups = [
  ["Word", ["doc", "docx", "docm"]], ["Excel", ["xls", "xlsx", "xlsm", "xlsb"]],
  ["PowerPoint", ["ppt", "pptx", "pptm"]], ["PDF", ["pdf"]],
  ["Images", ["png", "jpg", "jpeg", "gif", "svg", "bmp", "tif", "tiff", "webp"]]
];
const priorityLabels = ["Created or edited by you", "Edited by your team and collaborators", "Other files"];
const priorityFilters = ["You", "Team & collaborators", "Other files"];

function element(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else if (key === "class") node.className = value;
    else if (value !== false && value != null) node.setAttribute(key, value);
  }
  node.append(...children.flat().filter(x => x != null));
  return node;
}
const button = (text, action, attrs = {}) => element("button", { type: "button", onclick: action, ...attrs }, text);
function send(message) { host?.postMessage(message); }
function request(type, payload = {}) {
  if (!host) return Promise.reject(new Error("Live search needs the Windows app."));
  const id = ++bridgeId;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject });
    send({ type, id, ...payload });
  });
}
host?.addEventListener("message", ({ data: m }) => {
  if (m.type === "data" || m.type === "error") {
    const task = pending.get(m.id);
    if (!task) return;
    pending.delete(m.id);
    m.type === "data" ? task.resolve(m.data) : task.reject(new Error(m.message));
  } else if (m.type === "newDownload") {
    $("download-notice").hidden = false;
  } else if (m.type === "accountReset") {
    clearTimeout(timer);
    dispatch({ type: "reset", message: "Previous account cleared. Complete sign-in, then search again." });
  } else if (m.type === "refresh") {
    invalidate(); search();
  } else if (m.type === "shown") {
    if (!$("search-view").hidden) $("query").focus();
  } else if (m.type === "keepOpenChanged") {
    setKeepOpen(m.on, false);
  } else options.message(m);
});
function dispatch(action) { state = Model.reduce(state, action); render(); }
function invalidate() {
  clearTimeout(timer); send({ type: "cancel" });
  dispatch({ type: "change" });
}
function change(value) {
  clearTimeout(timer); send({ type: "cancel" });
  dispatch({ type: "change", ...value });
  timer = setTimeout(() => search(), 300);
}
async function search(priority = null) {
  clearTimeout(timer);
  const append = priority !== null;
  if (append && (state.phase === "loading" || state.phase === "loading-more")) return;
  if (!state.query.trim() && !state.extensions.length) return;
  if (!append) { invalidate(); options.resetScroll(); }
  const ticket = { generation: state.generation, revision: state.revision, request: ++searchId };
  const query = state.query, extensions = [...state.extensions], mode = state.mode, scope = state.scope;
  const group = append ? state.groups[priority] : null;
  if (append && (!group || !group.more)) return;
  dispatch(append ? { type: "groupBegin", ...ticket, priority } : { type: "begin", ...ticket });
  try {
    let page;
    if (mode === "demo") {
      await new Promise(resolve => setTimeout(resolve, 150));
      page = append
        ? demoGroupPage(query, extensions, group.next, scope, priority)
        : demoGroupsPage(query, extensions, scope);
    } else page = await request("search", append
      ? { query, extensions, from: group.next, priority, scope }
      : { query, extensions, scope });
    dispatch(append
      ? { type: "groupSuccess", ...ticket, page }
      : { type: "success", ...ticket, page });
  } catch (error) {
    dispatch(append
      ? { type: "groupFailure", ...ticket, priority, message: error.message }
      : { type: "failure", ...ticket, message: error.message });
  }
}
async function fileAction(file, action) {
  const generation = state.generation, revision = state.revision;
  if (state.mode === "demo") {
    dispatch({ type: "notice", message: action === "copy" ? "Demo: no clipboard change."
      : `Demo: ${file.name} would open in the ${action === "desktop" ? "desktop app" : "web browser"}.` });
    return;
  }
  try {
    const reply = await request("fileAction", { key: file.key, action });
    if (generation === state.generation && revision === state.revision) dispatch({ type: "notice", message: reply.message });
  } catch (error) {
    if (generation === state.generation && revision === state.revision) dispatch({ type: "notice", message: error.message });
  }
}
function render() {
  $("query").value = state.query;
  $("preference").value = state.preference;
  $("sort-order").value = state.sort;
  $("search-default").value = state.defaultScope;
  $("query").setAttribute("placeholder", state.scope === "filename" ? "Search file names" : "Search file names and contents");
  $("scope-label").textContent = state.scope === "filename" ? "File names only" : "File names and contents";
  $("scope-toggle").textContent = state.scope === "filename" ? "Search file contents" : "Search file names only";
  $("scope-toggle").disabled = !state.query.trim() || state.query.trim() === "*";
  const selected = new Set(state.extensions);
  const covered = groups.filter(([, types]) => types.every(t => selected.has(t))).flatMap(([, types]) => types);
  const custom = state.extensions.filter(t => !covered.includes(t));
  $("filters").replaceChildren(...groups.map(([name, types]) => {
    const active = types.every(t => selected.has(t));
    return button(name, () => {
      const next = new Set(state.extensions);
      types.forEach(t => active ? next.delete(t) : next.add(t));
      if (next.size > 20) { dispatch({ type: "notice", message: "Choose at most 20 extensions." }); return; }
      change({ extensions: [...next] });
    }, { class: "chip", "aria-pressed": String(active) });
  }));
  $("show-types").textContent = custom.length ? `Other (${custom.length})` : "Other";
  $("show-types").className = custom.length ? "chip has-extensions" : "chip";
  $("custom-filters").replaceChildren(...custom.map(t => button(`.${t}`, () => {
    change({ extensions: state.extensions.filter(x => x !== t) });
    $("extension").focus();
  }, { class: "chip", "aria-label": `Remove .${t}`, "aria-pressed": "true" })));
  $("group-filters").replaceChildren(...priorityFilters.map((label, priority) => button(label,
    () => dispatch({ type: "selectGroup", priority }), {
      class: "chip", "aria-label": priorityLabels[priority], title: priorityLabels[priority],
      "aria-pressed": String(state.selectedGroups.includes(priority))
    })));
  $("clear-types").hidden = !state.extensions.length;
  $("status").textContent = state.phase === "loading" ? "Searching Microsoft 365..."
    : state.phase === "loading-more" ? "Loading more files..."
    : state.mode === "demo" ? "Demo files" : "";
  $("notice").replaceChildren(element("span", {}, state.notice),
    button("\u00d7", () => dispatch({ type: "notice", message: "" }), { "aria-label": "Dismiss message" }));
  $("notice").hidden = !state.notice;
  $("error").replaceChildren(state.error, button("Try again", () => search()));
  $("error").hidden = !state.error;
  const visibleGroups = state.groups.filter(group => state.selectedGroups.includes(group.priority));
  const newest = state.sort === "newest";
  const visibleFiles = visibleGroups.flatMap(group => group.files.map(file => ({ file, priority: group.priority })));
  const resultNodes = [];
  if (newest) {
    const timestamp = date => Date.parse(date) || 0;
    const updated = file => timestamp(file.modified) || timestamp(file.created);
    visibleFiles.sort(({ file: a }, { file: b }) => updated(b) - updated(a) || timestamp(b.created) - timestamp(a.created));
    for (const { file, priority } of visibleFiles) appendFile(file, priority);
  }
  for (const group of visibleGroups) {
    if (!group.files.length && state.phase !== "ready" && state.phase !== "loading-more") continue;
    if (newest && !group.error && !group.more) continue;
    resultNodes.push(element("h2", { class: "result-group" }, priorityLabels[group.priority]));
    if (!newest) for (const file of group.files) appendFile(file, group.priority);
    if (group.error) resultNodes.push(element("div", { class: "group-error", role: "alert" },
      element("span", {}, group.error),
      button("Try again", () => search(group.priority), { disabled: state.phase === "loading-more" })));
    else if (!group.files.length && state.files.length)
      resultNodes.push(element("p", { class: "group-empty" }, "No matching files in this group."));
    if (group.more) resultNodes.push(button(group.loading ? "Loading..." : "Show more",
      () => search(group.priority), { class: "more-btn", disabled: state.phase === "loading-more" }));
  }
  function appendFile(file, priority) {
      const date = file.modified || file.created;
      const stamp = date ? new Date(date).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" }) : "Date unavailable";
      resultNodes.push(element("article", { class: "file", "data-priority": priority },
        element("div", { class: "row-head" },
          element("img", { class: "file-icon", src: file.icon || demoIcon(file.extension), alt: "", "aria-hidden": "true" }),
          element("div", { class: "file-info" },
            button(file.name, () => fileAction(file, state.preference), { class: "file-name", title: file.name }),
            element("div", { class: "metadata", title: file.creator }, file.creator),
            element("div", { class: "metadata", title: `Updated: ${file.modified || "unavailable"}\nCreated: ${file.created || "unavailable"}\n${file.location}` },
              `${file.modified ? "Updated " : file.created ? "Created " : ""}${stamp} \u00b7 ${file.location}`))),
        element("div", { class: "actions" },
          button("Desktop", () => fileAction(file, "desktop"), { title: "Open in desktop app" }),
          button("Web", () => fileAction(file, "web"), { title: "Open in web browser" }),
          button("Copy link", () => fileAction(file, "copy"), { title: "Copy Microsoft 365 online location" }))));
  }
  $("results").replaceChildren(...resultNodes);
  if (!state.selectedGroups.length && state.phase !== "error") {
    $("results").append(element("div", { class: "empty" }, "Select a result group to show files."));
  } else if (!visibleFiles.length && state.phase !== "error") {
    const empty = element("div", { class: "empty" }, state.phase === "loading" ? "Finding your files..."
      : state.phase === "ready" ? "No matching files" : "Find a file in Microsoft 365");
    if (state.phase === "idle") empty.append(element("p", {}, state.scope === "filename"
      ? "Search by file name, or choose a file type." : "Search file names and indexed contents, or choose a file type."),
      button("Search all files", searchAll));
    if (state.phase === "ready" && state.scope === "filename" && state.query.trim() && state.query.trim() !== "*")
      empty.append(element("p", {}, "No file names match. Use Search file contents to search more widely."));
    $("results").append(empty);
  }
  $("cancel").disabled = state.phase !== "loading" && state.phase !== "loading-more";
  $("count").textContent = state.phase === "loading" ? "Searching..."
    : state.phase === "idle" && !state.files.length ? "Ready to search" : `${visibleFiles.length} files shown`;
  const fields = {
    "Source": state.mode === "live" ? "Microsoft Graph" : "Fictional demo",
    "Search": state.query || "All files", "Scope": state.scope === "filename" ? "File names only" : "File names and contents",
    "File types": state.extensions.join(", ") || "All",
    "Status": state.phase, "Loaded files": String(state.files.length),
    "Group positions": state.groups.map(group => `${priorityFilters[group.priority]}: ${group.next}`).join("; "),
    "More results": state.groups.filter(group => group.more).map(group => priorityFilters[group.priority]).join(", ") || "No",
    "Service time": `${(state.elapsedMs / 1000).toFixed(2)} seconds`,
    "Sort order": newest ? "Newest first across loaded files. Updated, then created."
      : "Your files, team and collaborator edits, other files. Updated, then created within each group.",
    "Activity": "Indexed creator and editor signals, not a complete activity history.",
    "Ignored replies": String(state.discarded)
  };
  $("stats").replaceChildren(...Object.entries(fields).flatMap(([name, value]) => [element("dt", {}, name), element("dd", {}, value)]));
  defaultsSummary.textContent = `${state.preference === "web" ? "Web browser" : "Desktop app"} · ${state.defaultScope === "all" ? "File names and contents" : "File names only"}`;
}
function showDiagnostics(on) {
  $("search-stats").hidden = !on;
  $("stats-trigger").setAttribute("aria-expanded", String(on));
}
function focusSearch() {
  options.close();
  if (!$("settings-view").hidden) options.showSettings(false);
  $("query").focus();
}
function searchAll() { focusSearch(); change({ query: "*", scope: state.defaultScope }); search(); }
function loadPreferences() {
  try {
    if (localStorage.getItem("filesSortOrder") === "newest") state.sort = "newest";
    const value = localStorage.getItem("filesOpenDefault");
    if (value === "desktop" || value === "web") state.preference = value;
    else if (value !== null) state.notice = "The saved opening preference is invalid. Using desktop app.";
    const scope = localStorage.getItem("filesSearchDefault");
    if (scope === "filename" || scope === "all") state.scope = state.defaultScope = scope;
    else if (scope !== null) state.notice = "The saved search preference is invalid. Using file names only.";
  } catch (error) { state.notice = `Could not read saved settings: ${error.message}`; }
}
$("dismiss-download").addEventListener("click", () => { $("download-notice").hidden = true; });
$("query").addEventListener("input", e => change({ query: e.target.value, scope: state.defaultScope }));
$("scope-toggle").addEventListener("click", () => {
  change({ scope: state.scope === "filename" ? "all" : "filename" }); search();
});
$("search-form").addEventListener("submit", e => { e.preventDefault(); search(); });
$("preference").addEventListener("change", e => {
  try {
    localStorage.setItem("filesOpenDefault", e.target.value);
    dispatch({ type: "preference", value: e.target.value });
  } catch (error) { dispatch({ type: "notice", message: `Could not save the opening preference: ${error.message}` }); }
});
$("sort-order").addEventListener("change", e => {
  try {
    localStorage.setItem("filesSortOrder", e.target.value);
    options.resetScroll();
    dispatch({ type: "sort", value: e.target.value });
  } catch (error) { dispatch({ type: "notice", message: `Could not save the sort order: ${error.message}` }); }
});
$("search-default").addEventListener("change", e => {
  try {
    const scope = e.target.value;
    localStorage.setItem("filesSearchDefault", scope);
    change({ scope, defaultScope: scope }); search();
  } catch (error) { dispatch({ type: "notice", message: `Could not save the search preference: ${error.message}` }); }
});
$("clear-types").addEventListener("click", () => change({ extensions: [] }));
function showCustomTypes(on) {
  $("custom-types").hidden = !on;
  $("show-types").setAttribute("aria-expanded", String(on));
}
$("show-types").addEventListener("click", () => {
  showCustomTypes($("custom-types").hidden);
  if (!$("custom-types").hidden) $("extension").focus();
});
function closeCustomTypes() { showCustomTypes(false); $("show-types").focus(); }
$("close-types").addEventListener("click", closeCustomTypes);
$("extension-form").addEventListener("submit", e => {
  e.preventDefault();
  const value = $("extension").value.trim().replace(/^\./, "").toLowerCase();
  if (!/^[a-z0-9]{1,12}$/.test(value)) { dispatch({ type: "notice", message: "Enter one extension containing letters or numbers, such as .pdf." }); return; }
  if (!state.extensions.includes(value) && state.extensions.length >= 20) { dispatch({ type: "notice", message: "Choose at most 20 extensions." }); return; }
  $("extension").value = ""; change({ extensions: [...new Set([...state.extensions, value])] });
});
$("search-all").addEventListener("click", searchAll);
$("cancel").addEventListener("click", () => { options.close(); clearTimeout(timer); send({ type: "cancel" }); dispatch({ type: "cancel" }); });
$("reset-search").addEventListener("click", () => {
  clearTimeout(timer);
  send({ type: "reset" });
  dispatch({ type: "reset" });
  showCustomTypes(false);
  $("extension").value = "";
  options.resetScroll();
  focusSearch();
});
$("stats-trigger").addEventListener("click", () => showDiagnostics($("search-stats").hidden));
const defaultsSummary = element("span", { class: "summary-value" });
const options = companionMenu({
  trigger: $("menu-toggle"), content: [$("search-view"), $("reset-search"), $("search-footer")],
  dismissOverlays: () => showDiagnostics(false),
  keepOpen: () => keepOpen, toggleKeepOpen: () => setKeepOpen(!keepOpen),
  actions: [["search", $("search-all")], ["close", $("cancel")]],
  lastAction: $("hide-window"),
  sections: [
    ["search", "Files & search", defaultsSummary, $("file-defaults")],
    ["open", "Account", element("span", { class: "summary-value" }, "Sign in or switch account"), $("account-actions")],
  ]
});
for (const id of ["sign-in", "switch-account", "hide-window"]) $(id).disabled = !host;
function dismissOutside(e) {
  if (!$("search-stats").contains(e.target) && !$("stats-trigger").contains(e.target)) showDiagnostics(false);
}
document.addEventListener("click", dismissOutside);
document.addEventListener("focusin", dismissOutside);
function setKeepOpen(on, notifyHost = true) {
  keepOpen = !!on;
  options.sync();
  if (notifyHost) send({ type: "keepOpen", on: keepOpen });
}
$("hide-window").addEventListener("click", () => { options.close(); send({ type: "hide" }); });
for (const [id, type] of [["sign-in", "signIn"], ["switch-account", "switchAccount"]]) $(id).addEventListener("click", async () => {
  try { const reply = await request(type); dispatch({ type: "notice", message: reply.message }); }
  catch (error) { dispatch({ type: "notice", message: error.message }); }
});
$("title").addEventListener("pointerdown", () => send({ type: "drag" }));
document.addEventListener("keydown", e => {
  if (options.handleKey(e)) return;
  if (e.key === "Escape") {
    if (!$("search-stats").hidden) { showDiagnostics(false); $("stats-trigger").focus(); }
    else if (!$("settings-view").hidden) options.showSettings(false);
    else if (!$("custom-types").hidden) closeCustomTypes();
    else send({ type: "hide" });
  } else if (e.ctrlKey && e.key.toLowerCase() === "f") {
    e.preventDefault(); focusSearch();
  }
});

// Browser demos use fictional data and never launch documents or change the clipboard.
const examples = [
  ["Launch plan.docx", "docx", "Avery Lee", "launch planning milestones"],
  ["Budget.xlsx", "xlsx", "Morgan Diaz", "budget forecast costs"],
  ["Roadmap.pptx", "pptx", "Avery Lee", "launch roadmap strategy"],
  ["Decision log.docx", "docx", "Morgan Diaz", "decisions planning"],
  ["Runbook.pdf", "pdf", "Avery Lee", "operations instructions"],
  ["Sketch.png", "png", "Morgan Diaz", "design diagram"]
].map(([name, extension, creator, terms], i) => ({
  key: `example-${i}`, name, extension, creator, terms, webUrl: `https://example.invalid/files/${i}`,
  priority: [2, 0, 1, 0, 2, 1][i],
  location: "Demo library", modified: `2026-12-0${6 - i}T12:00:00Z`, created: "2026-11-01T12:00:00Z"
}));
for (let i = 0; i < 12; i++) {
  const day = String(i + 1).padStart(2, "0");
  examples.push({
    key: `archive-${i}`, name: `Archive note ${i + 1}.docx`, extension: "docx",
    creator: i % 2 ? "Avery Lee" : "Morgan Diaz", terms: "archive record",
    priority: i % 3, location: "Demo library",
    modified: `2026-11-${day}T12:00:00Z`, created: `2026-10-${day}T12:00:00Z`,
    webUrl: `https://example.invalid/files/archive-${i}`
  });
}
function matchingDemoFiles(query, extensions, scope) {
  const q = query.trim().toLowerCase();
  const words = q.match(/[\p{L}\p{M}\p{N}]+/gu) || [];
  return examples.filter(f => (!q || q === "*" || (scope === "filename"
    ? words.length > 0 && words.every(word => (f.name.toLowerCase().match(/[\p{L}\p{M}\p{N}]+/gu) || []).some(part => part.startsWith(word)))
    : `${f.name} ${f.terms}`.toLowerCase().includes(q))) &&
    (!extensions.length || extensions.includes(f.extension)))
    .sort((a, b) => a.priority - b.priority || b.modified.localeCompare(a.modified) || b.created.localeCompare(a.created));
}
function demoGroupsPage(query, extensions, scope) {
  const files = matchingDemoFiles(query, extensions, scope);
  return { groups: [0, 1, 2].map(priority => {
    const matches = files.filter(file => file.priority === priority);
    return { priority, files: matches.slice(0, 5), next: Math.min(matches.length, 5), more: matches.length > 5 };
  }), elapsedMs: 150 };
}
function demoGroupPage(query, extensions, from, scope, priority) {
  const matches = matchingDemoFiles(query, extensions, scope).filter(file => file.priority === priority);
  return { priority, files: matches.slice(from, from + 5), next: Math.min(matches.length, from + 5),
    more: from + 5 < matches.length, elapsedMs: 150 };
}
function demoIcon(extension) {
  const color = { docx: "#185abd", xlsx: "#107c41", pptx: "#c43e1c", pdf: "#c42b1c" }[extension] || "#7b61a8";
  return "data:image/svg+xml," + encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><path fill="${color}" d="M6 2h13l7 7v21H6z"/><path fill="#fff" opacity=".6" d="M19 2v8h7z"/><path stroke="#fff" stroke-width="2" d="M11 17h10m-10 5h8"/></svg>`);
}
loadPreferences();
render();
if (host) request("hello").then(reply => {
  if (reply.demo) dispatch({ type: "reset", mode: "demo" });
}).catch(error => dispatch({ type: "notice", message: error.message }));
