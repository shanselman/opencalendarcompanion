const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "..", "src", "OpenCalendarCompanion", "wwwroot", "app.js"), "utf8");
const start = source.indexOf("function isEventVisible(");
const end = source.indexOf("\nfunction eventsOn(");
assert.ok(start >= 0 && end > start, "focus filter source not found");

function load(state) {
  const context = { state };
  vm.createContext(context);
  vm.runInContext(source.slice(start, end), context);
  return context;
}

test("filters saved and live focus blocks using the same flag, independent of preview text", () => {
  const { isEventVisible } = load({ showAllDay: true, showFocusTime: false });
  assert.equal(isEventVisible({ subject: "Focus time", isInsightsBlock: true }), false);
  assert.equal(isEventVisible({ subject: "Fokuszeit", isInsightsBlock: true, preview: "Microsoft Viva Insights" }), false);
  assert.equal(isEventVisible({ subject: "Focus time", isInsightsBlock: false }), true);
});

test("shows Viva Insights blocks when focus time is on", () => {
  const { isEventVisible } = load({ showAllDay: false, showFocusTime: true });
  assert.equal(isEventVisible({ isInsightsBlock: true }), true);
  assert.equal(isEventVisible({ isInsightsBlock: true, isAllDay: true }), false);
});
