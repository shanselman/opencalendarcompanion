"use strict";

// People and Files share the host's sidebar placements and Windows themes.
function companionMenu({ trigger, actions, content, keepOpen, toggleKeepOpen, sections = [], lastAction, dismissOverlays }) {
  const menu = $("menu"), pane = $("settings-view");
  const paths = {
    refresh: "M16 8a6 6 0 1 0 0 5M16 4v4h-4",
    open: "M9 4H4v12h12v-5M11 3h6v6M17 3l-8 8",
    pin: "M6 12l-3 5 5-3m-4-4 5-1 4-6 4 4-6 4-1 5z",
    dock: "M3 4h14v12H3zM12 4v12",
    settings: "M3 5h14M3 10h14M3 15h14M7 3v4M13 8v4M6 13v4",
    tray: "M3 5h14v9H3zM7 17h6",
    update: "M10 3v10m-4-4 4 4 4-4M4 16h12",
    info: "M10 2a8 8 0 1 0 .01 0M10 9v5M10 6v.5",
    search: "M8 3a5 5 0 1 0 .01 0M12 12l5 5",
    close: "M5 5l10 10M5 15 15 5",
    hide: "M4 14h12",
    back: "M12 4l-6 6 6 6",
    next: "M8 4l6 6-6 6",
    down: "M4 7l6 6 6-6",
    theme: "M10 2a8 8 0 1 0 .01 0M10 2v16M13 5v10M15 7v6"
  };
  function icon(name) {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 20 20");
    svg.setAttribute("aria-hidden", "true");
    const path = document.createElementNS(svg.namespaceURI, "path");
    path.setAttribute("d", paths[name]);
    svg.append(path);
    return svg;
  }
  function node(tag, cls, ...children) {
    const el = document.createElement(tag);
    el.className = cls;
    el.append(...children);
    return el;
  }
  function button(label, click, cls = "") {
    const el = node("button", cls, label);
    el.addEventListener("click", click);
    return el;
  }
  function command(name, label, click) {
    const el = decorate(button(label, () => { close(); click(); }), name);
    el.disabled = !host;
    return el;
  }
  function decorate(el, name) {
    el.setAttribute("role", "menuitem");
    el.replaceChildren(icon(name), node("span", "command-label", el.textContent));
    return el;
  }
  function toggle(label, click, inMenu = false, symbol = null) {
    const el = button(label, click, "toggle-row");
    el.disabled = !host;
    if (symbol) el.replaceChildren(icon(symbol), label);
    el.setAttribute("role", inMenu ? "menuitemcheckbox" : "switch");
    el.append(node("span", "toggle-track"));
    return el;
  }

  let side = "", autoHide = false, submenu = false;
  const placements = [["", "Floating popup", "Popup"], ["left", "Dock left", "Left"], ["right", "Dock right", "Right"]];
  const themes = [["system", "Match Windows"], ["light", "Light"], ["dark", "Dark"]];
  const dock = (value) => send({ type: "dock", side: value, autoHide });
  const toggleHide = () => send({ type: "dock", side, autoHide: !autoHide });
  const keep = toggle("Keep open", toggleKeepOpen, true, "pin");
  const placement = node("span", "command-value");
  const docking = decorate(button("Docking", () => open(true)), "dock");
  docking.setAttribute("aria-haspopup", "menu");
  docking.append(placement, icon("next"));
  const settings = decorate(button("Settings", () => showSettings(true)), "settings");
  settings.append(icon("next"));
  const root = [
    ...actions.map(([name, action]) => decorate(action, name)),
    node("hr", ""), keep, docking, node("hr", ""), settings,
    command("tray", "System tray and app options…", () => send({ type: "appOptions" })),
    node("hr", ""), command("update", "Check for updates…", () => send({ type: "checkUpdates" })),
    command("info", "About…", () => send({ type: "open", url: "https://github.com/shanselman/opencalendarcompanion" }))
  ];
  if (lastAction) root.push(decorate(lastAction, "hide"));
  const positions = placements.map(([value, label]) => {
    const el = button(label, () => dock(value), "position-choice");
    el.setAttribute("role", "menuitemradio");
    el.disabled = !host;
    return el;
  });
  const auto = toggle("Auto-hide at edge", toggleHide, true);
  const sub = [decorate(button("Docking", () => open(false)), "back"), node("hr", ""), ...positions, auto];
  sub[0].setAttribute("aria-label", "Back to More options");
  menu.replaceChildren(...root, ...sub);
  function open(isSub, focus = isSub ? sub[0] : docking) {
    submenu = isSub;
    for (const item of root) item.hidden = isSub;
    for (const item of sub) item.hidden = !isSub;
    auto.hidden = !isSub || !side;
    menu.hidden = false;
    trigger.setAttribute("aria-expanded", "true");
    focus.focus();
  }
  function close() {
    menu.hidden = true;
    trigger.setAttribute("aria-expanded", "false");
  }
  trigger.addEventListener("click", () => {
    if (!menu.hidden) return close();
    dismissOverlays();
    open(false, root.find(item => item.tagName === "BUTTON" && !item.disabled));
  });
  function dismiss(e) {
    if (!menu.hidden && !menu.contains(e.target) && !trigger.contains(e.target)) close();
  }
  document.addEventListener("mousedown", dismiss);
  document.addEventListener("focusin", dismiss);
  window.addEventListener("blur", close);
  function handleKey(e) {
    if (menu.hidden) return false;
    const items = (submenu ? sub : root).filter(el => el.tagName === "BUTTON" && !el.hidden && !el.disabled);
    const i = items.indexOf(document.activeElement);
    if (e.key === "Escape" || e.key === "Backspace" || (submenu && e.key === "ArrowLeft")) {
      if (submenu) open(false);
      else { close(); trigger.focus(); }
    } else if (e.key === "ArrowRight" && document.activeElement === docking) open(true);
    else if (e.key === "Home") items[0].focus();
    else if (e.key === "End") items.at(-1).focus();
    else if (e.key === "ArrowUp" || e.key === "ArrowDown") {
      items[(i + (e.key === "ArrowUp" ? -1 : 1) + items.length) % items.length].focus();
    } else return false;
    e.preventDefault();
    return true;
  }

  const back = button(icon("back"), () => showSettings(false), "settings-back");
  back.setAttribute("aria-label", "Back");
  const collapse = button("Collapse all", () => {
    collapseAll();
    back.focus();
  }, "collapse-all");
  const keepSetting = toggle("Keep popup open", toggleKeepOpen);
  const autoSetting = toggle("Auto-hide at screen edge", toggleHide);
  const cards = placements.map(([value, label]) => {
    const el = button(node("span", `monitor ${value || "popup"}`), () => dock(value));
    el.append(label);
    el.disabled = !host;
    return el;
  });
  const tiles = themes.map(([value, label]) => {
    const el = button(node("span", `preview ${value}`), () => send({ type: "theme", theme: value }));
    el.append(label);
    el.disabled = !host;
    return el;
  });
  const windowSummary = node("span", "summary-value"), themeSummary = node("span", "summary-value");
  const groups = [
    ...sections,
    ["dock", "Window & docking", windowSummary, node("div", "placement-grid", ...cards), keepSetting, autoSetting],
    ["theme", "App & appearance", themeSummary, node("div", "theme-choices", ...tiles)]
  ].map(([name, title, summary, ...controls]) => {
    const group = node("details", "settings-group",
      node("summary", "", node("span", "settings-icon", icon(name)), node("span", "summary-text", title, summary), icon("down")),
      node("div", "group-body", ...controls));
    group.addEventListener("toggle", () => {
      collapse.hidden = !groups.some(g => g.open);
      if (group.open) group.scrollIntoView({ block: "nearest", behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
    });
    return group;
  });
  function collapseAll() {
    for (const group of groups) group.open = false;
    collapse.hidden = true;
  }
  pane.replaceChildren(node("div", "settings-title", back, node("h1", "", "Settings"), collapse), ...groups);
  let scroll = 0;
  function resetScroll() {
    scroll = 0;
    $("scroller").scrollTop = 0;
  }
  function showSettings(on) {
    close();
    if (on && pane.hidden) scroll = $("scroller").scrollTop;
    for (const view of content) view.hidden = on;
    pane.hidden = !on;
    dismissOverlays();
    if (on) {
      collapseAll();
      pane.scrollTop = 0;
      back.focus();
    } else {
      $("scroller").scrollTop = scroll;
      trigger.focus();
    }
  }
  function sync() {
    const current = placements.find(([value]) => value === side);
    placement.textContent = current[2];
    const behavior = side ? autoHide && "Auto-hide" : keepOpen() && "Kept open";
    windowSummary.textContent = [current[1], behavior].filter(Boolean).join(" · ");
    for (const el of [keep, keepSetting]) el.setAttribute("aria-checked", String(keepOpen()));
    keepSetting.hidden = !!side;
    for (const el of [auto, autoSetting]) {
      el.hidden = !side || (el === auto && !submenu);
      el.setAttribute("aria-checked", String(autoHide));
    }
    placements.forEach(([value], i) => {
      positions[i].setAttribute("aria-checked", String(side === value));
      cards[i].setAttribute("aria-pressed", String(side === value));
    });
  }
  function message(m) {
    if (m.type === "settings") showSettings(true);
    if (m.type === "dock") {
      side = m.side || "";
      autoHide = m.autoHide;
      sync();
    }
    if (m.type === "theme") {
      themes.forEach(([value, label], i) => {
        tiles[i].setAttribute("aria-pressed", String(m.theme === value));
        if (m.theme === value) themeSummary.textContent = label;
      });
    }
  }
  sync();
  message({ type: "theme", theme: "system" });
  return { close, handleKey, showSettings, resetScroll, sync, message };
}
