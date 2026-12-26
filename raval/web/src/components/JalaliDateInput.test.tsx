// JalaliDateInput: focusing an empty input leaves it empty, typing commits only whole dates (never the overflowing
// «1405/09/101405/09/12» → 2304), clearing clears, and Escape closes the calendar without reaching the drawer around it.
// Its calendar is the 33-year arithmetic (lib/jalali, the server's and SQL's), its times Tehran's clock in any time zone.
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import * as DateObjectModule from "react-date-object";
import * as GregorianModule from "react-date-object/calendars/gregorian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { tehranDay, toGregorian, toJalaali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import { addDays } from "@/modules/forms/views/dates";
import { JALALI_CALENDAR, JalaliDateInput, pickedValue, valueObject } from "./JalaliDateInput";

const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DateObject = unwrap(DateObjectModule);
const gregorian = unwrap(GregorianModule);
const persian_fa = unwrap(PersianFaModule);
const parse = (text: string, format = "YYYY/MM/DD") => new DateObject({ date: text, format, calendar: JALALI_CALENDAR, locale: persian_fa });
const shown = (d: any) => d?.format("YYYY/MM/DD HH:mm");

describe("pickedValue", () => {
  it("takes whole typed dates and keeps the value otherwise", () => {
    expect(pickedValue(parse("1405/09/12"), false, "1405/09/12")).toBe("2026-12-03");
    expect(pickedValue(parse("1405/09/12"), false, "۱۴۰۵/۰۹/۱۲")).toBe("2026-12-03");
    expect(pickedValue(parse("1405/9/12"), false, "1405/9/12")).toBe("2026-12-03");
    expect(pickedValue(parse("1405/09"), false, "1405/09")).toBeUndefined();               // half-typed
    expect(pickedValue(parse("1405/09/101405/09/12"), false, "1405/09/101405/09/12")).toBeUndefined();
    expect(pickedValue(parse("1405/13/40"), false, "1405/13/40")).toBeUndefined();         // the calendar would roll it over
    expect(pickedValue(null, false, "1405/0")).toBeUndefined();
    expect(pickedValue(null, false, undefined)).toBeNull();                                // cleared
    expect(pickedValue(parse("1405/09/12 14:30", "YYYY/MM/DD HH:mm"), true, "1405/09/12 14:30")).toBe("2026-12-03T11:00:00.000Z"); // Tehran time, as typed
    expect(pickedValue(parse("1405/09/12", "YYYY/MM/DD HH:mm"), true, "1405/09/12")).toBeUndefined();
  });

  it("takes dates picked in the calendar, within plausible years", () => {
    expect(pickedValue(parse("1405/09/12"), false)).toBe("2026-12-03");
    expect(pickedValue(parse("1683/04/21"), false)).toBeUndefined();                       // year 2304
  });

  it("reads and writes Tehran's wall clock whatever the browser's time zone", () => {
    const zone = process.env.TZ;
    try {
      for (const tz of ["UTC", "America/Los_Angeles", "Pacific/Kiritimati", "Asia/Tehran"]) {
        process.env.TZ = tz;
        if (tz === "America/Los_Angeles") expect(new Date(Date.UTC(2026, 0, 1)).getTimezoneOffset(), "the browser's zone changed").toBe(480);
        expect(pickedValue(parse("1405/09/12 14:30", "YYYY/MM/DD HH:mm"), true, "1405/09/12 14:30"), tz).toBe("2026-12-03T11:00:00.000Z");
        expect(pickedValue(parse("1357/01/05 00:30", "YYYY/MM/DD HH:mm"), true), tz).toBe("1978-03-24T20:30:00.000Z"); // skipped: as 01:30
        expect(pickedValue(parse("1399/01/02"), false, "1399/01/02"), tz).toBe("2020-03-21");
        expect(shown(valueObject("2026-12-03T11:00:00.000Z", true)), tz).toBe(faDigits("1405/09/12 14:30"));
        expect(shown(valueObject("2020-06-30T19:45:00Z", true)), tz).toBe(faDigits("1399/04/11 00:15"));         // +04:30 that summer
        expect(shown(valueObject("2020-06-30 08:15", true)), tz).toBe(faDigits("1399/04/10 08:15"));            // no zone: Tehran's
        expect(shown(valueObject("2020-03-21", false)), tz).toBe(faDigits("1399/01/02 00:00"));
        expect(shown(valueObject(new Date("2020-06-30T19:45:00Z"), false)), tz).toBe(faDigits("1399/04/11 00:00")); // its Tehran day
      }
    } finally {
      if (zone === undefined) delete process.env.TZ;
      else process.env.TZ = zone;
    }
  });
});

describe("the picker's calendar", () => {
  const iso = (g: { gy: number; gm: number; gd: number }) => `${g.gy}-${String(g.gm).padStart(2, "0")}-${String(g.gd).padStart(2, "0")}`;

  // some 183,000 days, each through react-date-object: a few seconds on a quiet machine, 25 s and more on a busy one —
  // its own timeout (the file's other tests keep the config's)
  it("is the 33-year arithmetic every day from 1200/01/01 to 1700/12/29, weekdays included", { timeout: 120_000 }, () => {
    const wrong: string[] = [];
    let jdn = new DateObject({ calendar: JALALI_CALENDAR, year: 1200, month: 1, day: 1 }).toJulianDay();
    for (let jy = 1200; jy <= 1700; jy++)
      for (let jm = 1; jm <= 12; jm++)
        for (let jd = 1; jd <= (jm <= 6 ? 31 : jm <= 11 ? 30 : JALALI_CALENDAR.isLeap(jy) ? 30 : 29); jd++, jdn++) {
          const g = toGregorian(jy, jm, jd);
          const back = toJalaali(g.gy, g.gm, g.gd);
          const ours = new DateObject({ calendar: JALALI_CALENDAR, year: jy, month: jm, day: jd });
          const weekday = (new Date(Date.parse(iso(g) + "T00:00:00Z")).getUTCDay() + 1) % 7; // 0 = Saturday
          if (ours.toJulianDay() !== jdn || back.jy !== jy || back.jm !== jm || back.jd !== jd || ours.weekDay.index !== weekday
            || (jd === 1 && new DateObject(ours).convert(gregorian).format("YYYY-MM-DD") !== iso(g)))
            wrong.push(`${jy}/${jm}/${jd} = ${iso(g)}`);
        }
    expect(wrong.slice(0, 20)).toEqual([]);
  });

  it("starts the years where react-date-object's own calendar does not as the server and SQL do", () => {
    for (const y of [1210, 1276, 1309, 1342, 1474]) {
      const g = toGregorian(y, 1, 1);
      const first = new DateObject({ calendar: gregorian, year: g.gy, month: g.gm, day: g.gd }).convert(JALALI_CALENDAR);
      expect([first.year, first.month.number, first.day], iso(g)).toEqual([y, 1, 1]);
      expect(pickedValue(parse(`${y}/01/01`), false), String(y)).toBe(iso(g));
    }
  });
});

describe("JalaliDateInput", () => {
  const roots: Array<() => void> = [];
  afterEach(() => { roots.splice(0).forEach((cleanup) => cleanup()); });

  async function mount(initial: string | null, minDate?: Date) {
    (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>(initial);
      return <JalaliDateInput value={v} minDate={minDate} onChange={(x) => { calls.push(x); setV(x); }} />;
    }
    await act(async () => root.render(<Host />));
    roots.push(() => { act(() => root.unmount()); div.remove(); });
    const input = div.querySelector("input")!;
    const type = async (text: string) => {
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      for (let i = 1; i <= text.length; i++)
        await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
    };
    return { div, input, calls, type };
  }

  it("does not fill in today on focus and commits only whole typed dates", async () => {
    const { input, calls, type } = await mount(null);
    await act(async () => { input.focus(); });
    expect(calls).toEqual([]);
    expect(input.value).toBe("");
    await type("1405/09/12");
    expect(calls.at(-1)).toBe("2026-12-03");
    expect(calls.every((c) => c !== null && c.startsWith("2026-"))).toBe(true);    // nothing absurd on the way
    await type("1405/09/121405/09/12");
    expect(calls.at(-1)).toBe("2026-12-03");
    await type("");
    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    await act(async () => { set.call(input, ""); input.dispatchEvent(new Event("input", { bubbles: true })); });
    expect(calls.at(-1)).toBeNull();
  });

  it("takes today but not an earlier day when the minimum is now", async () => {
    const day = (iso: string) => {
      const [y, m, d] = iso.split("-").map(Number);
      const j = toJalaali(y, m, d);
      return `${j.jy}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}`;
    };
    const now = new Date();
    const today = tehranDay(now);
    const { calls, type } = await mount(null, now);
    await type(day(addDays(today, -1)));
    expect(calls).toEqual([]);
    await type(day(today));
    expect(calls.at(-1)).toBe(today);
  });

  it("closes only the calendar on Escape", async () => {
    const { input } = await mount("2026-12-03");
    let reached = 0;
    const spy = (e: KeyboardEvent) => { if (e.key === "Escape") reached++; };
    window.addEventListener("keydown", spy);
    try {
      await act(async () => { input.focus(); });
      await act(async () => { input.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true })); });
      expect(reached).toBe(0);                     // the open calendar took it
      await act(async () => { input.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true })); });
      expect(reached).toBe(1);                     // closed: Escape is the drawer's again
    } finally {
      window.removeEventListener("keydown", spy);
    }
  });
});
