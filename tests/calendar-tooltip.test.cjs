const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "..", "src", "OpenCalendarCompanion", "wwwroot", "app.js"), "utf8");
const start = source.indexOf("function eventTooltip(ev) {");
const end = source.indexOf("\nfunction renderDay(", start);
assert.ok(start >= 0 && end > start, "Calendar tooltip function not found");

const context = vm.createContext({
  fmtTime: { format: (date) => `${date.getHours()}:${String(date.getMinutes()).padStart(2, "0")}` },
  fmtAgendaDay: { format: (date) => `${date.getFullYear()}-${date.getMonth() + 1}-${date.getDate()}` },
  addDays: (date, days) => new Date(date.getFullYear(), date.getMonth(), date.getDate() + days),
  calendarOf: (ev) => ev.calendar,
});
vm.runInContext(source.slice(start, end), context);

test("events from extra calendars name their calendar", () => {
  const tooltip = context.eventTooltip({
    subject: "Swimming", s: new Date(2026, 11, 4, 18), e: new Date(2026, 11, 4, 19),
    calendar: { name: "Personal (Gmail)" },
  });
  assert.equal(tooltip.split("\n").at(-1), "Calendar: Personal (Gmail)");
});

test("timed events expose full subject, times, location, and organizer", () => {
  const tooltip = context.eventTooltip({
    subject: "A long event title that may be truncated",
    s: new Date(2026, 11, 4, 9, 15),
    e: new Date(2026, 11, 4, 10, 45),
    location: "Conference room",
    organizer: "Alex",
  });
  assert.equal(tooltip, [
    "A long event title that may be truncated",
    "Starts: 9:15, 2026-12-4",
    "Ends: 10:45, 2026-12-4",
    "Location: Conference room",
    "Organizer: Alex",
  ].join("\n"));
});

test("all-day events show the inclusive last day", () => {
  const tooltip = context.eventTooltip({
    subject: "Time off",
    s: new Date(2026, 11, 4),
    e: new Date(2026, 11, 7),
    isAllDay: true,
    isOrganizer: true,
  });
  assert.equal(tooltip, [
    "Time off",
    "Starts: All day, 2026-12-4",
    "Ends: All day, 2026-12-6",
    "Organizer: You",
  ].join("\n"));
});

test("missing optional details are omitted", () => {
  const tooltip = context.eventTooltip({
    subject: "Focus time",
    s: new Date(2026, 11, 4, 11),
    e: new Date(2026, 11, 4, 12),
  });
  assert.equal(tooltip, "Focus time\nStarts: 11:00, 2026-12-4\nEnds: 12:00, 2026-12-4");
});
