// The timeline's scale: Jalali weeks, months and seasons, header rows, bars, the today line and drags. Run: npx vitest run src/modules/forms/views
import { describe, expect, it } from "vitest";
import { barSpan, dragDays, dragResult, headerRows, monthSegments, shiftAnchor, timelineRange, todayOffset, weekSegments } from "./timeline";

describe("zoom ranges", () => {
  it("is the Jalali week, month or season holding the day", () => {
    expect(timelineRange("week", "2025-11-25")).toEqual({ from: "2025-11-22", to: "2025-11-28", days: 7 });
    expect(timelineRange("month", "2025-12-10")).toEqual({ from: "2025-11-22", to: "2025-12-21", days: 30 }); // آذر ۱۴۰۴
    expect(timelineRange("quarter", "2025-12-10")).toEqual({ from: "2025-09-23", to: "2025-12-21", days: 90 }); // مهر تا آذر
    expect(timelineRange("quarter", "2026-03-01").days).toBe(89); // دی تا اسفند ۱۴۰۴ (Esfand of 29 days)
    expect(timelineRange("month", "2025-03-21")).toEqual({ from: "2025-03-21", to: "2025-04-20", days: 31 }); // فروردین ۱۴۰۴
  });

  it("steps to the next and previous range", () => {
    expect(shiftAnchor("week", "2025-11-25", 1)).toBe("2025-12-02");
    expect(timelineRange("month", shiftAnchor("month", "2025-12-10", 1)).from).toBe("2025-12-22"); // ۱ دی
    expect(timelineRange("month", shiftAnchor("month", "2025-03-25", -1)).from).toBe("2025-02-19"); // ۱ اسفند ۱۴۰۳
    expect(timelineRange("quarter", shiftAnchor("quarter", "2025-12-10", 1))).toEqual({ from: "2025-12-22", to: "2026-03-20", days: 89 });
    expect(timelineRange("quarter", shiftAnchor("quarter", "2025-12-10", -1)).from).toBe("2025-06-22"); // ۱ تیر ۱۴۰۴
  });
});

describe("header rows", () => {
  it("shows the months over the range and, below them, days or weeks", () => {
    const q = timelineRange("quarter", "2025-12-10");
    expect(monthSegments(q).map((s) => [s.label, s.start, s.span])).toEqual([["مهر ۱۴۰۴", 0, 30], ["آبان ۱۴۰۴", 30, 30], ["آذر ۱۴۰۴", 60, 30]]);
    const m = timelineRange("month", "2025-12-10");
    expect(weekSegments(m).map((s) => s.span)).toEqual([7, 7, 7, 7, 2]); // Azar 1404 begins on a Saturday
    expect(weekSegments(m)[1].label).toBe("۸ آذر");
    const [months, days] = headerRows("week", timelineRange("week", "2025-12-21"));
    expect(months.map((s) => [s.label, s.span])).toEqual([["آذر ۱۴۰۴", 2], ["دی ۱۴۰۴", 5]]);
    expect(days.map((d) => d.label)).toEqual(["ش ۲۹", "ی ۳۰", "د ۱", "س ۲", "چ ۳", "پ ۴", "ج ۵"]);
    // the spans always cover the whole range
    for (const r of [q, m]) for (const row of headerRows("quarter", r)) expect(row.reduce((n, s) => n + s.span, 0)).toBe(r.days);
  });
});

describe("bars", () => {
  const month = timelineRange("month", "2025-12-10"); // 2025-11-22 … 2025-12-21

  it("lie where their days are, clipped to the range", () => {
    expect(barSpan("2025-11-25", "2025-11-27", month)).toEqual({ offset: 3, length: 3, clippedStart: false, clippedEnd: false });
    expect(barSpan("2025-11-10", "2025-11-23", month)).toEqual({ offset: 0, length: 2, clippedStart: true, clippedEnd: false });
    expect(barSpan("2025-12-20", "2026-01-10", month)).toEqual({ offset: 28, length: 2, clippedStart: false, clippedEnd: true });
    expect(barSpan("2025-10-01", "2026-02-01", month)).toEqual({ offset: 0, length: 30, clippedStart: true, clippedEnd: true });
  });

  it("are one day without an end (or with an end before the start), and absent outside the range", () => {
    expect(barSpan("2025-12-01", null, month)).toMatchObject({ offset: 9, length: 1 });
    expect(barSpan(null, "2025-12-01", month)).toMatchObject({ offset: 9, length: 1 });
    expect(barSpan("2025-12-05", "2025-12-01", month)).toMatchObject({ offset: 13, length: 1 });
    expect(barSpan("2025-12-22", "2025-12-30", month)).toBeNull();
    expect(barSpan("2025-11-01", "2025-11-21", month)).toBeNull();
    expect(barSpan(null, null, month)).toBeNull();
  });
});

describe("today's line", () => {
  it("stands at today's Tehran time, or nowhere outside the range", () => {
    const month = timelineRange("month", "2025-12-10");
    expect(todayOffset(month, new Date("2025-12-01T08:30:00Z"))).toBe(9.5); // 12:00 in Tehran on the 10th day
    expect(todayOffset(month, new Date("2025-11-21T20:30:00Z"))).toBe(0); // Tehran midnight of the first day
    expect(todayOffset(month, new Date("2025-12-21T20:30:00Z"))).toBeNull(); // the next day
  });
});

describe("dragging", () => {
  it("turns pixels into whole days, later to the left in a right-to-left page", () => {
    expect(dragDays(-110, 110)).toBe(1);
    expect(dragDays(55, 34)).toBe(-2);
    expect(dragDays(10, 34)).toBe(0);
    expect(dragDays(-10, 34)).toBe(0);
    expect(dragDays(68, 34, false)).toBe(2);
  });

  it("moves a bar whole or resizes one end, never shorter than one day", () => {
    expect(dragResult("move", "2025-12-01", "2025-12-03", 2)).toEqual({ start: "2025-12-03", end: "2025-12-05" });
    expect(dragResult("start", "2025-12-01", "2025-12-03", -3)).toEqual({ start: "2025-11-28", end: "2025-12-03" });
    expect(dragResult("start", "2025-12-01", "2025-12-03", 5)).toEqual({ start: "2025-12-03", end: "2025-12-03" });
    expect(dragResult("end", "2025-12-01", "2025-12-03", 4)).toEqual({ start: "2025-12-01", end: "2025-12-07" });
    expect(dragResult("end", "2025-12-01", "2025-12-03", -9)).toEqual({ start: "2025-12-01", end: "2025-12-01" });
  });
});
