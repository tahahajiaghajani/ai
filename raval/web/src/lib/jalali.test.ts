// Tehran's clock and the Jalali calendar against tehran-cases.json, the data set the server (tests/Core/TehranTimeTests.cs)
// and SQL read too: the same instants, wall-clock times and days convert the same way everywhere.
import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import { evaluate } from "./conditions";
import { formatJalali, fromTehran, parseInstant, relativeTime, TEHRAN_CLOCK, tehranDay, tehranInstant, tehranOffset, toGregorian, toJalaali } from "./jalali";
import { faDigits } from "./persian";

interface Cases {
  clock: { initialOffset: number; transitions: { at: string; offset: number }[] };
  instants: { at: string; offset: number; tehran: string; note?: string }[];
  walls: { cases: { tehran: string; at: string; kind: "plain" | "skipped" | "repeated" }[] };
  calendar: { dates: { jalali: string; gregorian: string }[]; noSuchDays: string[]; leapYears: number[]; firstDays: Record<string, string> };
}

const CASES = "server/tests/Raval.Tests/Core/tehran-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as Cases;

const MINUTE = 60_000;
const DAY = 86_400_000;
const transitions = cases.clock.transitions.map((t) => ({ at: Date.parse(t.at), offset: t.offset }));

/** The table's offset (minutes) at an instant (ms). */
function offsetAt(t: number): number {
  let o = cases.clock.initialOffset;
  for (const tr of transitions) {
    if (t < tr.at) break;
    o = tr.offset;
  }
  return o;
}

/** Instants every few hours from 1900 to 2041 and around every transition. */
function grid(hours: number): number[] {
  const list: number[] = [];
  for (let t = Date.UTC(1900, 0, 1); t < Date.UTC(2041, 0, 1); t += hours * 3_600_000) list.push(t);
  for (const tr of transitions) list.push(tr.at - MINUTE, tr.at - 1000, tr.at, tr.at + MINUTE);
  return list;
}

const pad = (n: number, w = 2) => String(n).padStart(w, "0");
const jText = (j: { jy: number; jm: number; jd: number }) => `${pad(j.jy, 4)}/${pad(j.jm)}/${pad(j.jd)}`;
const isoDay = (t: number) => new Date(t).toISOString().slice(0, 10);
const leapYears = new Set(cases.calendar.leapYears);

/** Every day of the Jalali years 1200–1700 with its Gregorian day (ms at UTC midnight), from the cases' first days of the
 * years and the months' lengths alone. */
function* everyDay(): Generator<{ j: { jy: number; jm: number; jd: number }; g: number }> {
  for (let jy = 1200; jy <= 1700; jy++) {
    let g = Date.parse(cases.calendar.firstDays[jy] + "T00:00:00Z");
    for (let jm = 1; jm <= 12; jm++) {
      const length = jm <= 6 ? 31 : jm <= 11 ? 30 : leapYears.has(jy) ? 30 : 29;
      for (let jd = 1; jd <= length; jd++, g += DAY) yield { j: { jy, jm, jd }, g };
    }
    if (isoDay(g) !== cases.calendar.firstDays[jy + 1]) throw new Error(`tehran-cases.json: ${jy} does not end the day before ${cases.calendar.firstDays[jy + 1]}`);
  }
}

/** The Jalali day of a Gregorian one (yyyy-mm-dd), from the cases alone. */
function casesJalali(iso: string): { jy: number; jm: number; jd: number } {
  const t = Date.parse(iso + "T00:00:00Z");
  let jy = 1200;
  while (Date.parse(cases.calendar.firstDays[jy + 1] + "T00:00:00Z") <= t) jy++;
  const n = Math.round((t - Date.parse(cases.calendar.firstDays[jy] + "T00:00:00Z")) / DAY);
  return n < 186 ? { jy, jm: 1 + Math.floor(n / 31), jd: 1 + (n % 31) } : { jy, jm: 7 + Math.floor((n - 186) / 30), jd: 1 + ((n - 186) % 30) };
}

describe("Tehran's clock (tehran-cases.json)", () => {
  it("is the cases' table, embedded", () => {
    expect(TEHRAN_CLOCK.initialOffset).toBe(cases.clock.initialOffset);
    expect(TEHRAN_CLOCK.transitions).toEqual(transitions);
    expect(tehranOffset(NaN)).toBeNaN();
  });

  it("gives the cases' instants their Tehran time", () => {
    const wrong = cases.instants
      .filter((x) => tehranOffset(Date.parse(x.at)) !== x.offset)
      .map((x) => `${x.at}: ${tehranOffset(Date.parse(x.at))} minutes, the cases ${x.offset}`);
    expect(wrong).toEqual([]);
    for (const x of cases.instants) {
      const shown = `${jText(casesJalali(x.tehran.slice(0, 10)))} ${x.tehran.slice(11, 16)}`;
      expect(formatJalali(x.at, true), x.at).toBe(faDigits(shown.replace(/^0+/, "")));
    }
  });

  it("reads wall-clock times as the cases say: a skipped time with the offset before the change, a repeated one after it", () => {
    const wrong = cases.walls.cases
      .filter((x) => fromTehran(Date.parse(x.tehran + "Z")) !== Date.parse(x.at))
      .map((x) => `${x.tehran} (${x.kind}): ${new Date(fromTehran(Date.parse(x.tehran + "Z"))).toISOString()}, the cases ${x.at}`);
    expect(wrong).toEqual([]);
  });

  it("is the table every three hours from 1900 to 2040 and around every transition", () => {
    const wrong = grid(3).filter((t) => tehranOffset(t) !== offsetAt(t));
    expect(wrong.slice(0, 20).map((t) => `${new Date(t).toISOString()}: ${tehranOffset(t)}, the table ${offsetAt(t)}`)).toEqual([]);
  });

  it("gives every day from 1900 to 2040 its Tehran midnight, and every instant its Tehran day", () => {
    const wrong: string[] = [];
    for (let g = Date.UTC(1900, 0, 1); g < Date.UTC(2041, 0, 1); g += DAY) {
      const day = isoDay(g);
      const start = Date.parse(tehranInstant(day, 0));
      if (start !== fromTehran(g) || tehranDay(start) !== day || Date.parse(tehranInstant(day, 24 * 60)) !== fromTehran(g + DAY))
        wrong.push(`${day}: ${tehranInstant(day, 0)}`);
    }
    expect(wrong.slice(0, 20)).toEqual([]);
    expect(tehranInstant("1978-03-25", 0)).toBe("1978-03-24T20:00:00.000Z"); // the clocks skipped that midnight: 01:00
    expect(tehranInstant("1978-08-05", 0)).toBe("1978-08-04T20:00:00.000Z"); // they repeated it: the later one
    expect(tehranInstant("1930-06-14", 0)).toBe("1930-06-13T20:34:00.000Z"); // +03:26
    expect(tehranDay("2021-03-21T20:29:59Z")).toBe("2021-03-21");
    expect(tehranDay(new Date("2021-03-21T20:30:00Z"))).toBe("2021-03-22");
  });
});

describe("the Jalali calendar (tehran-cases.json)", () => {
  it("converts the cases' dates both ways", () => {
    for (const x of cases.calendar.dates) {
      const [jy, jm, jd] = x.jalali.split("/").map(Number);
      const g = toGregorian(jy, jm, jd);
      expect(`${pad(g.gy, 4)}-${pad(g.gm)}-${pad(g.gd)}`, x.jalali).toBe(x.gregorian);
      const [gy, gm, gd] = x.gregorian.split("-").map(Number);
      expect(jText(toJalaali(gy, gm, gd)), x.gregorian).toBe(x.jalali);
    }
  });

  it("has no day the cases say there is not, and the cases' leap years", () => {
    for (const s of cases.calendar.noSuchDays) {
      const [jy, jm, jd] = s.split("/").map(Number);
      const g = toGregorian(jy, jm, jd);
      expect(jText(toJalaali(g.gy, g.gm, g.gd)), s).not.toBe(s);
    }
    const leap = (jy: number) => {
      const g = toGregorian(jy, 12, 30);
      return jText(toJalaali(g.gy, g.gm, g.gd)) === jText({ jy, jm: 12, jd: 30 });
    };
    const wrong = [];
    for (let y = 1200; y <= 1700; y++) if (leap(y) !== leapYears.has(y)) wrong.push(y);
    expect(wrong).toEqual([]);
  });

  it("converts every day from 1200/01/01 to 1700/12/29 as the server and SQL do", () => {
    const wrong: string[] = [];
    for (const { j, g } of everyDay()) {
      const d = new Date(g);
      const back = toJalaali(d.getUTCFullYear(), d.getUTCMonth() + 1, d.getUTCDate());
      const there = toGregorian(j.jy, j.jm, j.jd);
      if (jText(back) !== jText(j) || Date.UTC(there.gy, there.gm - 1, there.gd) !== g)
        wrong.push(`${jText(j)} = ${isoDay(g)}: from Gregorian ${jText(back)}, to Gregorian ${there.gy}-${there.gm}-${there.gd}`);
    }
    expect(wrong.slice(0, 20)).toEqual([]);
  });
});

/** An Intl.DateTimeFormat whose Asia/Tehran is an unpatched Windows' «Iran Standard Time» (+03:30, and +04:30 every summer
 * of 1970–2037; no local mean time, no 1977–1978), or which has no Asia/Tehran at all; every other zone is the real one. */
function browserIntl(tehran: "windows-like" | "none"): typeof Intl {
  const Real = Intl.DateTimeFormat;
  function summer(t: number): boolean {
    const y = new Date(t).getUTCFullYear();
    return y >= 1970 && y <= 2037 && t >= Date.UTC(y, 2, 21, 20, 30) && t < Date.UTC(y, 8, 21, 19, 30);
  }
  const Fake = function (this: unknown, locale?: string | string[], options?: Intl.DateTimeFormatOptions) {
    if (options?.timeZone !== "Asia/Tehran") return new Real(locale, options);
    if (tehran === "none") throw new RangeError("Invalid time zone specified: Asia/Tehran");
    const parts = (t: number | Date = Date.now()) => {
      const ms = typeof t === "number" ? t : t.getTime();
      const w = new Date(ms + (summer(ms) ? 270 : 210) * MINUTE);
      const p = (type: Intl.DateTimeFormatPartTypes, value: number) => ({ type, value: String(value) });
      const lit = (value: string) => ({ type: "literal" as const, value });
      return [p("month", w.getUTCMonth() + 1), lit("/"), p("day", w.getUTCDate()), lit("/"), p("year", w.getUTCFullYear()), lit(", "),
        p("hour", w.getUTCHours()), lit(":"), p("minute", w.getUTCMinutes()), lit(":"), p("second", w.getUTCSeconds())];
    };
    return {
      formatToParts: parts,
      format: (t?: number | Date) => parts(t).map((x) => x.value).join(""),
      resolvedOptions: () => ({ ...new Real("en-US", { timeZone: "UTC" }).resolvedOptions(), timeZone: "Asia/Tehran" }),
    };
  } as unknown as typeof Intl.DateTimeFormat;
  return Object.create(Intl, { DateTimeFormat: { value: Fake, writable: true, configurable: true } });
}

describe("a browser whose own Asia/Tehran is another, or none", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.resetModules();
  });

  for (const tehran of ["windows-like", "none"] as const) {
    it(`reads the same clock (${tehran === "none" ? "no time-zone data" : "an unpatched Windows' zone"})`, async () => {
      vi.stubGlobal("Intl", browserIntl(tehran));
      vi.resetModules();
      // the simulation holds: the browser's own Tehran is not IANA's
      if (tehran === "windows-like")
        expect(new Intl.DateTimeFormat("en-US", { timeZone: "Asia/Tehran", hour: "numeric", hourCycle: "h23" }).formatToParts(Date.UTC(2023, 6, 1, 0, 0)).find((p) => p.type === "hour")?.value).toBe("4");
      else expect(() => new Intl.DateTimeFormat("en-US", { timeZone: "Asia/Tehran" })).toThrow(RangeError);
      const j = await import("./jalali");
      const wrong = [
        ...cases.instants.filter((x) => j.tehranOffset(Date.parse(x.at)) !== x.offset).map((x) => `${x.at}: ${j.tehranOffset(Date.parse(x.at))}, the cases ${x.offset}`),
        ...cases.walls.cases.filter((x) => j.fromTehran(Date.parse(x.tehran + "Z")) !== Date.parse(x.at)).map((x) => `${x.tehran}: ${new Date(j.fromTehran(Date.parse(x.tehran + "Z"))).toISOString()}, the cases ${x.at}`),
      ];
      expect(wrong.slice(0, 20)).toEqual([]);
    });
  }
});

// ------------------------------------------------------------------------- dates written as text (date-text-cases.json)

interface TextCases { instants: { text: string; at: string }[]; notInstants: string[] }

const TEXT_CASES = "server/tests/Raval.Tests/Core/date-text-cases.json";
const textWhere = import.meta.url.startsWith("file:") ? new URL("../../../" + TEXT_CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${TEXT_CASES}`;
const textCases = JSON.parse(readFileSync(textWhere, "utf8")) as TextCases;

/** A check in browser zones that read a time without a zone each their own way — Asia/Kabul (+04:30) as an unpatched
 * Windows keeps Tehran's summers. */
function inZones(check: (tz: string) => void) {
  const zone = process.env.TZ;
  try {
    for (const tz of ["UTC", "Asia/Tehran", "America/Los_Angeles", "Pacific/Kiritimati", "Asia/Kabul"]) {
      process.env.TZ = tz;
      if (tz === "America/Los_Angeles") expect(new Date(Date.UTC(2026, 0, 1)).getTimezoneOffset(), "the browser's zone changed").toBe(480);
      check(tz);
    }
  } finally {
    if (zone === undefined) delete process.env.TZ;
    else process.env.TZ = zone;
  }
}

describe("dates written as text, as the server and SQL read them (date-text-cases.json)", () => {
  it("reads each text as the instant the cases say, whatever the browser's zone", () => {
    inZones((tz) => {
      const wrong = [
        ...textCases.instants.filter((c) => parseInstant(c.text) !== Date.parse(c.at)).map((c) => `${tz} "${c.text}": ${parseInstant(c.text)}, the cases ${c.at}`),
        ...textCases.notInstants.filter((t) => !Number.isNaN(parseInstant(t))).map((t) => `${tz} "${t}": ${parseInstant(t)}, the cases none`),
      ];
      expect(wrong).toEqual([]);
    });
  });

  it("shows each text as the Tehran day and time of its instant — a time without a zone as the date picker shows it", () => {
    inZones((tz) => {
      for (const c of textCases.instants) {
        const at = Date.parse(c.at);
        const dateOnly = /^\d{4}-\d{2}-\d{2}$/.test(c.text);
        expect(formatJalali(c.text, !dateOnly), `${tz} "${c.text}"`).toBe(formatJalali(new Date(at), !dateOnly));
        expect(tehranDay(c.text), `${tz} "${c.text}"`).toBe(tehranDay(at));
      }
      expect(formatJalali("2026-03-21T00:00", true), tz).toBe(faDigits("1405/01/01 00:00"));
      expect(formatJalali("2026-03-20T22:00"), tz).toBe(faDigits("1404/12/29"));
      expect(formatJalali("2026-03-20T22:00:00Z"), tz).toBe(faDigits("1405/01/01"));
      expect(tehranDay("2026-03-20T22:00"), tz).toBe("2026-03-20");
      expect(formatJalali("not a date"), tz).toBe("not a date");
      expect(relativeTime("not a date"), tz).toBe("not a date");
    });
  });

  it("is how conditions read a stored date (server: StoredDate, SQL: core.cond_date)", () => {
    inZones((tz) => {
      for (const c of textCases.instants.filter((x) => x.text === x.text.trim())) {
        const at = Date.parse(c.at);
        // within the millisecond the cases name (a stored date keeps microseconds)
        const within = { all: [{ field: "f", op: "gte", value: new Date(at).toISOString() }, { field: "f", op: "lt", value: new Date(at + 1).toISOString() }] };
        expect(evaluate(within, () => c.text), `${tz} "${c.text}"`).toBe(true);
      }
    });
  });
});
