// The Jalali calendar grid of the calendar layout: Saturday-first weeks, month lengths, Tehran days. Run: npx vitest run src/modules/forms/views
import { describe, expect, it } from "vitest";
import { formatJalali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import {
  addDays, dayOf, diffDays, isoOfJalali, jalaliOf, monthGrid, monthLength, monthTitle, shiftValue, tehranDay, tehranInstant, tehranMinutes, todayIso,
  weekdayIndex, weekGrid, weekTitle,
} from "./dates";

describe("Jalali days", () => {
  it("converts both ways (۱ آذر ۱۴۰۴ is 2025-11-22, a Saturday; ۱ فروردین ۱۴۰۴ is 2025-03-21, a Friday)", () => {
    expect(isoOfJalali(1404, 9, 1)).toBe("2025-11-22");
    expect(jalaliOf("2025-12-01")).toEqual({ jy: 1404, jm: 9, jd: 10 });
    expect(weekdayIndex("2025-11-22")).toBe(0);
    expect(weekdayIndex("2025-11-28")).toBe(6);
    expect(weekdayIndex(isoOfJalali(1404, 1, 1))).toBe(6);
  });

  it("knows the month lengths, Esfand of leap years included", () => {
    expect([1, 6, 7, 11].map((m) => monthLength(1404, m))).toEqual([31, 31, 30, 30]);
    expect(monthLength(1403, 12)).toBe(30); // 1403 is a leap year
    expect(monthLength(1404, 12)).toBe(29);
    expect(monthTitle(1404, 9)).toBe("آذر ۱۴۰۴");
  });

  it("does calendar arithmetic without time zones", () => {
    expect(addDays("2025-12-30", 3)).toBe("2026-01-02");
    expect(addDays("2025-03-01", -1)).toBe("2025-02-28");
    expect(diffDays("2025-11-22", "2025-12-21")).toBe(29);
  });
});

describe("the month grid", () => {
  it("lays a month out in whole Saturday-first weeks (Azar 1404 starts on a Saturday: five weeks)", () => {
    const grid = monthGrid(1404, 9, "2025-12-01");
    expect(grid).toHaveLength(5);
    expect(grid.every((w) => w.length === 7)).toBe(true);
    expect(grid[0][0]).toMatchObject({ iso: "2025-11-22", jd: 1, weekday: 0, inMonth: true });
    expect(grid[0][6]).toMatchObject({ iso: "2025-11-28", jd: 7, weekday: 6 });
    // the last week runs into Dey: ۳۰ آذر, then ۱ دی … ۵ دی outside the month
    expect(grid[4].map((d) => `${d.jm}/${d.jd}`)).toEqual(["9/29", "9/30", "10/1", "10/2", "10/3", "10/4", "10/5"]);
    expect(grid[4].filter((d) => d.inMonth)).toHaveLength(2);
    // today is marked
    expect(grid.flat().filter((d) => d.today).map((d) => d.jd)).toEqual([10]);
  });

  it("starts with the days of the previous month when the 1st is not a Saturday (Farvardin 1404: six weeks)", () => {
    const grid = monthGrid(1404, 1, "2000-01-01");
    expect(grid).toHaveLength(6);
    expect(grid[0][0]).toMatchObject({ iso: "2025-03-15", jy: 1403, jm: 12, jd: 25, inMonth: false });
    expect(grid[0][6]).toMatchObject({ jy: 1404, jm: 1, jd: 1, inMonth: true, weekday: 6 });
    expect(grid.flat().filter((d) => d.inMonth)).toHaveLength(31);
    expect(grid[5][6].weekday).toBe(6);
  });

  it("has every day of the month once, in order", () => {
    for (const [jy, jm] of [[1403, 12], [1404, 12], [1404, 7]] as const) {
      const days = monthGrid(jy, jm).flat();
      const inMonth = days.filter((d) => d.inMonth).map((d) => d.jd);
      expect(inMonth).toEqual(Array.from({ length: monthLength(jy, jm) }, (_, i) => i + 1));
      days.slice(1).forEach((d, i) => expect(diffDays(days[i].iso, d.iso)).toBe(1));
    }
  });
});

describe("the week grid", () => {
  it("is the week from Saturday to Friday that holds the day", () => {
    const week = weekGrid("2025-11-25");
    expect(week.map((d) => d.iso)).toEqual(["2025-11-22", "2025-11-23", "2025-11-24", "2025-11-25", "2025-11-26", "2025-11-27", "2025-11-28"]);
    expect(weekTitle(week)).toBe("۱ تا ۷ آذر ۱۴۰۴");
    expect(weekTitle(weekGrid("2025-12-21"))).toBe("۲۹ آذر تا ۵ دی ۱۴۰۴");
    expect(weekTitle(weekGrid("2025-03-21"))).toBe("۲۵ اسفند ۱۴۰۳ تا ۱ فروردین ۱۴۰۴"); // Nowruz 1404 is a Friday
    expect(weekTitle(weekGrid("2026-03-21"))).toBe("۱ تا ۷ فروردین ۱۴۰۵"); // Nowruz 1405 is a Saturday
  });
});

describe("dates of records in Tehran time", () => {
  it("puts a date on its own day and an instant on its Tehran day", () => {
    expect(dayOf("date", "2025-12-01")).toBe("2025-12-01");
    expect(dayOf("datetime", "2025-11-30T21:00:00Z")).toBe("2025-12-01"); // 00:30 in Tehran
    expect(dayOf("datetime", "2025-12-01T20:29:00Z")).toBe("2025-12-01"); // 23:59
    expect(dayOf("datetime", "2025-12-01T20:30:00Z")).toBe("2025-12-02"); // midnight
    expect(dayOf("date", "")).toBeNull();
    expect(dayOf("date", "1404/09/10")).toBeNull();
    expect(todayIso(new Date("2025-11-30T21:00:00Z"))).toBe("2025-12-01");
  });

  it("moves values by whole days, keeping a date a date and an instant its time of day", () => {
    expect(shiftValue("date", "2025-12-30", 3)).toBe("2026-01-02");
    expect(shiftValue("datetime", "2025-11-30T21:00:00.000Z", 2)).toBe("2025-12-02T21:00:00.000Z");
    expect(shiftValue("datetime", "2025-12-02T21:00:00.000Z", -2)).toBe("2025-11-30T21:00:00.000Z");
    expect(shiftValue("datetime", "not a date", 2)).toBe("not a date");
  });

  it("reads a value without a zone as Tehran's wall clock whatever the browser's zone, as the server's RecordQuery.DaySql", () => {
    const zone = process.env.TZ;
    try {
      for (const tz of ["UTC", "Asia/Tehran", "America/Los_Angeles", "Pacific/Kiritimati", "Asia/Kabul"]) {
        process.env.TZ = tz;
        expect(dayOf("datetime", "2026-03-20T22:00"), tz).toBe("2026-03-20");   // 22:00 in Tehran, ۲۹ اسفند ۱۴۰۴
        expect(dayOf("datetime", "2026-03-20T22:00:00Z"), tz).toBe("2026-03-21"); // 01:30 in Tehran
        expect(tehranMinutes("2026-03-21T08:15"), tz).toBe(8 * 60 + 15);
        expect(tehranMinutes("2020-06-30 08:15"), tz).toBe(8 * 60 + 15);          // +04:30 that summer
        expect(shiftValue("datetime", "2026-03-20T22:00", 1), tz).toBe("2026-03-21T18:30:00.000Z");
        expect(shiftValue("datetime", "2020-03-20T12:00", 1), tz).toBe("2020-03-21T07:30:00.000Z"); // 12:00 again, +04:30
      }
    } finally {
      if (zone === undefined) delete process.env.TZ;
      else process.env.TZ = zone;
    }
  });
});

describe("Tehran time of the years with daylight saving (before 1401), as the server's Asia/Tehran", () => {
  it("puts a summer instant on its Tehran day and time (+04:30), a winter one with +03:30", () => {
    expect(dayOf("datetime", "2021-06-15T20:00:00Z")).toBe("2021-06-16"); // 00:30 on ۲۶ خرداد ۱۴۰۰
    expect(tehranMinutes("2021-06-15T20:00:00Z")).toBe(30);
    expect(tehranDay("2021-06-16T19:29:00Z")).toBe("2021-06-16"); // 23:59
    expect(tehranDay("2021-06-16T19:30:00Z")).toBe("2021-06-17"); // midnight
    expect(tehranMinutes("2021-12-15T20:00:00Z")).toBe(23 * 60 + 30); // winter: 23:30
    expect(tehranDay("2021-12-15T20:00:00Z")).toBe("2021-12-15");
    expect(tehranMinutes("2025-06-15T20:00:00Z")).toBe(23 * 60 + 30); // no daylight saving since 1401
  });

  it("puts an instant near midnight of a summer day before 1401 on the day formatJalali and RQL show (one Tehran clock)", () => {
    // ۲۶ خرداد ۱۴۰۰ (2021-06-16), +04:30: 23:59:59 and then midnight
    expect(dayOf("datetime", "2021-06-16T19:29:59Z")).toBe("2021-06-16");
    expect(dayOf("datetime", "2021-06-16T19:30:00Z")).toBe("2021-06-17");
    expect(tehranMinutes("2021-06-16T19:29:59Z")).toBe(23 * 60 + 59);
    // ۳۰ شهریور ۱۴۰۰ (2021-09-21): the clocks went back at midnight (+04:30 → +03:30), so 23:00–24:00 came twice
    expect(dayOf("datetime", "2021-09-21T19:29:00Z")).toBe("2021-09-21"); // 23:59 (+04:30)
    expect(dayOf("datetime", "2021-09-21T20:29:00Z")).toBe("2021-09-21"); // 23:59 again (+03:30)
    expect(dayOf("datetime", "2021-09-21T20:30:00Z")).toBe("2021-09-22"); // midnight, ۳۱ شهریور
    expect(jalaliOf("2021-09-22")).toEqual({ jy: 1400, jm: 6, jd: 31 });
    // ۲ فروردین ۱۴۰۰: from midnight Tehran is +04:30
    expect(dayOf("datetime", "2021-03-21T20:29:00Z")).toBe("2021-03-21"); // 23:59 on ۱ فروردین (+03:30)
    expect(dayOf("datetime", "2021-03-21T20:30:00Z")).toBe("2021-03-22"); // 01:00 on ۲ فروردین (+04:30)
    expect(tehranInstant("2021-06-16", 23 * 60 + 59)).toBe("2021-06-16T19:29:00.000Z");
    // the day a calendar puts an instant on is the one formatJalali writes — also where the clock's offset is not
    // whole minutes (local mean time before 1314, +03:25:44, read as +03:26 by the server's TimeZoneInfo)
    for (const at of ["2021-06-16T19:29:59Z", "2021-06-16T19:30:00Z", "2021-09-21T20:29:00Z", "2021-03-21T20:30:00Z", "1930-06-15T20:34:10Z"]) {
      const j = jalaliOf(dayOf("datetime", at)!);
      expect(formatJalali(at)).toBe(faDigits(`${j.jy}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}`));
    }
  });

  it("puts an instant on the day the server's window gives it (RecordQuery.DaySql reads core.tehran_time, the same clock)", () => {
    // the instants of the server's ViewsReviewTests.AnInstantBefore1314FallsOnTheDayTheCalendarShowsIt: before 1314 the
    // offset is +03:25:44, read as +03:26 here and there, so 20:34:00Z is midnight; since, Asia/Tehran's own
    const server: Record<string, string> = {
      "1930-06-15T20:34:10Z": "1930-06-16", // 00:00:10 (PostgreSQL's own clock says 23:59:54 the day before)
      "1930-06-15T20:33:59Z": "1930-06-15", // 23:59:59
      "2021-06-16T19:29:59Z": "2021-06-16",
      "2021-06-16T19:30:00Z": "2021-06-17",
      "2021-09-21T20:29:00Z": "2021-09-21",
      "2025-12-01T20:30:00Z": "2025-12-02",
    };
    for (const [at, day] of Object.entries(server)) expect(dayOf("datetime", at), at).toBe(day);
    expect(jalaliOf("1930-06-16")).toEqual({ jy: 1309, jm: 3, jd: 26 }); // core.jalali_date: 1309-03-26
  });

  it("moves an instant by Tehran days, keeping its wall-clock time across a change of the clocks", () => {
    // 10:00 on ۱ فروردین ۱۴۰۰ (+03:30) → 10:00 on ۳ فروردین (+04:30)
    expect(shiftValue("datetime", "2021-03-21T06:30:00.000Z", 2)).toBe("2021-03-23T05:30:00.000Z");
    // 10:00 on ۳۰ شهریور ۱۴۰۰ (+04:30) → 10:00 on ۳۱ شهریور (+03:30), and back
    expect(shiftValue("datetime", "2021-09-21T05:30:00.000Z", 1)).toBe("2021-09-22T06:30:00.000Z");
    expect(shiftValue("datetime", "2021-09-22T06:30:00.000Z", -1)).toBe("2021-09-21T05:30:00.000Z");
    // within one season nothing changes but the day
    expect(shiftValue("datetime", "2021-06-15T20:00:00.000Z", 3)).toBe("2021-06-18T20:00:00.000Z");
  });
});
