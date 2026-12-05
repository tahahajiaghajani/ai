// JalaliDateInput: focusing an empty input leaves it empty, typing commits only whole dates (never the overflowing
// «1405/09/101405/09/12» → 2304), clearing clears, and Escape closes the calendar without reaching the drawer around it.
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import * as DateObjectModule from "react-date-object";
import * as PersianModule from "react-date-object/calendars/persian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { JalaliDateInput, pickedValue } from "./JalaliDateInput";

const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DateObject = unwrap(DateObjectModule);
const persian = unwrap(PersianModule);
const persian_fa = unwrap(PersianFaModule);
const parse = (text: string, format = "YYYY/MM/DD") => new DateObject({ date: text, format, calendar: persian, locale: persian_fa });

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
    expect(pickedValue(parse("1405/09/12 14:30", "YYYY/MM/DD HH:mm"), true, "1405/09/12 14:30")).toBe(new Date(2026, 11, 3, 14, 30).toISOString()); // local time, as typed
    expect(pickedValue(parse("1405/09/12", "YYYY/MM/DD HH:mm"), true, "1405/09/12")).toBeUndefined();
  });

  it("takes dates picked in the calendar, within plausible years", () => {
    expect(pickedValue(parse("1405/09/12"), false)).toBe("2026-12-03");
    expect(pickedValue(parse("1683/04/21"), false)).toBeUndefined();                       // year 2304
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
    const day = (d: Date) => new DateObject({ date: d, calendar: persian, locale: persian_fa }).format("YYYY/MM/DD") as string;
    const iso = (d: Date) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
    const now = new Date();
    const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
    const { calls, type } = await mount(null, now);
    await type(day(yesterday));
    expect(calls).toEqual([]);
    await type(day(now));
    expect(calls.at(-1)).toBe(iso(now));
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
