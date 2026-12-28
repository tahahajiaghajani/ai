// JalaliDateInput: focusing an empty input leaves it empty, typing commits only whole dates (never the overflowing
// «1405/09/101405/09/12» → 2304), clearing clears, and Escape closes the calendar without reaching the drawer around it.
// Its calendar is the 33-year arithmetic (lib/jalali, the server's and SQL's), its times Tehran's clock in any time zone.
// Its input is AntD's: the theme's look and states, and inside a Form.Item the item's id, ref and error status. Once the
// calendar closes the input shows the value, whatever was typed; the calendar is drawn over the page, out of the boxes
// that clip (a table's cell), above the drawer or dialog it opens from, whose focus and clicks it keeps. The text being
// typed is not written over (a render, a value read back); Enter after a date the picker refuses sends nothing; a
// date-time calendar stays open once a day is picked, and its hour and minute take what is typed; the keyboard reaches
// the days and the time (ArrowDown, Tab) and comes back to the input; onCommit gives the date once it is chosen.
// Text it refuses (a day its month lacks, a day outside minDate and maxDate, half a date or a time) brings back the value
// the person began with once they are done, for the page too: the whole dates typed on the way are not kept, committed
// or submitted (a press on a submit button finds the value back already). ArrowDown waits for a calendar the popper keeps
// hidden; a modifier's own keydown (Shift before Shift+Tab)
// leaves focus on the day; the hour and the minute step round within the day and the hour. A day picked in the calendar
// after such text, or after half a date, is the date chosen (given once); digits typed on an Arabic keyboard are read.
// A date the page refuses once the person is done with it is shown at once, in the same keystroke too, the calendar as
// it was; today is Tehran's day; a page's Ctrl+S has the field settle in place, focus kept.
import { act, StrictMode, useState, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Drawer, Form, Input, Modal, Table, theme as antdTheme, type FormInstance } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as DateObjectModule from "react-date-object";
import * as GregorianModule from "react-date-object/calendars/gregorian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { useSaveShortcut } from "@/app/shortcuts";
import { appConfig, theme } from "@/app/theme";
import { tehranDay, toGregorian, toJalaali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import { addDays } from "@/modules/forms/views/dates";
import { setupDom, waitFor } from "@/modules/process/testing";
import { JALALI_CALENDAR, JalaliDateInput, pickedValue, recordsKept, valueObject } from "./JalaliDateInput";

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

// ---- inside the app's ConfigProvider (its theme, right to left)
const cleanups: Array<() => Promise<void>> = [];
afterEach(async () => {
  for (const c of cleanups.splice(0)) await c();
  document.body.innerHTML = "";
});

async function render(node: ReactNode) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () => root.render(<ConfigProvider {...appConfig}>{node}</ConfigProvider>));
  cleanups.push(async () => { await act(async () => root.unmount()); div.remove(); });
  return div;
}

const type = async (input: HTMLInputElement, text: string) => {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
};
const escape = (el: Element) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true })); });
const calendar = () => document.querySelector<HTMLElement>(".rmdp-wrapper");
/** The calendar's z-index: its popper's, the box the picker positions around it. */
const layerOf = (cal: HTMLElement) => Number((cal.parentElement!.parentElement as HTMLElement).style.zIndex);
/** Lets the timers of a focus change run. */
const settle = () => act(async () => { await new Promise((r) => setTimeout(r, 20)); });

describe("JalaliDateInput's input is AntD's", () => {
  it("draws AntD's input with the theme's look, right to left, and its placeholder; the calendar is the brand's", async () => {
    const div = await render(<JalaliDateInput value={null} placeholder="تاریخ شروع" />);
    const input = div.querySelector("input")!;
    // AntD's own Input: its variant's and direction's classes, and its style on the page — not the picker's input with
    // AntD's class name, which AntD gives no style (its rules are scoped to its components and injected as they render)
    expect([...input.classList]).toEqual(expect.arrayContaining(["ant-input", "ant-input-outlined", "ant-input-rtl"]));
    expect(input.classList.contains("rmdp-input")).toBe(false);
    const css = [...document.querySelectorAll("style")].map((s) => s.textContent ?? "").join("\n");
    expect(css).toContain(".ant-input-outlined");
    expect(input.placeholder).toBe("تاریخ شروع");
    expect(input.getAttribute("autocomplete")).toBe("off");
    await act(async () => { input.focus(); });
    expect(calendar()?.classList.contains("raval-calendar")).toBe(true);    // brand.css's colours
    expect(input.value).toBe("");                                          // focusing fills in nothing
  });

  it("commits nothing for half a date typed into it, the whole date once typed, and null once emptied", async () => {
    const calls: Array<string | null> = [];
    function Host({ withTime }: { withTime?: boolean }) {
      const [v, setV] = useState<string | null>(null);
      return <JalaliDateInput value={v} withTime={withTime} onChange={(x) => { calls.push(x); setV(x); }} />;
    }
    const div = await render(<><Host /><Host withTime /></>);
    const [date, dateTime] = [...div.querySelectorAll("input")];
    await act(async () => { date.focus(); });
    await type(date, "1405/09");
    expect(calls).toEqual([]);
    await type(date, "1405/09/12");
    expect(calls).toEqual(["2026-11-22", "2026-12-03"]);             // «۱۴۰۵/۰۹/۱» on the way is a whole date too
    // the text AntD's input shows: the picker's, in Persian digits
    expect(date.value).toBe(faDigits("1405/09/12"));
    // the text selected and deleted
    calls.length = 0;
    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    await act(async () => { set.call(date, ""); date.dispatchEvent(new Event("input", { bubbles: true })); });
    expect(calls).toEqual([null]);
    await act(async () => { date.blur(); });

    calls.length = 0;
    await act(async () => { dateTime.focus(); });
    await type(dateTime, "1405/09/12 14:3");
    expect(calls).toEqual([]);                                        // a date without its whole time is no value yet
    await type(dateTime, "1405/09/12 14:30");
    expect(calls).toEqual(["2026-12-03T11:00:00.000Z"]);              // Tehran's 14:30
  });

  it("closes only the calendar on Escape inside a dialog, and the dialog on the next one", async () => {
    let cancelled = 0;
    await render(
      <Modal open title="مهلت" onCancel={() => { cancelled++; }}>
        <JalaliDateInput value="2026-12-03" />
      </Modal>,
    );
    const input = document.querySelector<HTMLInputElement>(".ant-modal input")!;
    expect(input.value).toBe(faDigits("1405/09/12"));
    await act(async () => { input.focus(); });
    expect(calendar()).not.toBeNull();
    // a click in the calendar, drawn outside the dialog's box, is the dialog's own: it stays open, and so does the calendar
    const month = calendar()!.querySelector<HTMLElement>(".rmdp-header-values")!;
    await act(async () => {
      for (const kind of ["pointerdown", "mousedown", "mouseup", "click"]) month.dispatchEvent(new MouseEvent(kind, { bubbles: true }));
    });
    expect(cancelled).toBe(0);
    expect(calendar()).not.toBeNull();
    await escape(input);
    expect(calendar()).toBeNull();                 // the calendar closed
    expect(cancelled).toBe(0);                     // the dialog did not
    await escape(input);
    expect(cancelled).toBe(1);                     // with the calendar closed, Escape is the dialog's again
  });

  it("is AntD's disabled input when disabled, with no calendar, its value in Persian digits on Tehran's clock", async () => {
    const div = await render(
      <>
        <JalaliDateInput value="2026-12-03" disabled />
        <JalaliDateInput value="2026-12-03T11:00:00.000Z" withTime disabled />
      </>,
    );
    const [date, dateTime] = [...div.querySelectorAll("input")];
    expect(date.disabled).toBe(true);
    expect(date.classList.contains("ant-input-disabled")).toBe(true);
    expect(date.value).toBe(faDigits("1405/09/12"));
    expect(dateTime.value).toBe(faDigits("1405/09/12 14:30"));
    await act(async () => { date.focus(); date.click(); });
    expect(calendar()).toBeNull();
  });

  it("takes a Form.Item's id, ref and error status, as AntD's inputs do", async () => {
    let form: FormInstance | undefined;
    function Host() {
      const [f] = Form.useForm();
      form = f;
      return (
        <Form form={f} layout="vertical">
          <Form.Item name="dueAt" label="مهلت" rules={[{ required: true, message: "مهلت را تعیین کنید" }]}>
            <JalaliDateInput />
          </Form.Item>
        </Form>
      );
    }
    const div = await render(<Host />);
    const input = div.querySelector("input")!;
    const label = div.querySelector("label")!;
    // the label points at the input (a click on it focuses the input) and the form reaches it through its ref
    expect(input.id).toBe("dueAt");
    expect(label.htmlFor).toBe("dueAt");
    expect(label.control).toBe(input);
    expect(form!.getFieldInstance("dueAt")?.input).toBe(input);
    expect(input.getAttribute("aria-required")).toBe("true");
    expect(input.classList.contains("ant-input-status-error")).toBe(false);

    // a required date left empty: the red ring of an error, as on every other input of the form
    await act(async () => { await form!.validateFields().catch(() => undefined); });
    await waitFor(() => input.classList.contains("ant-input-status-error"), "the error status");
    await waitFor(() => div.textContent!.includes("مهلت را تعیین کنید"), "the error's message");
    expect(input.getAttribute("aria-invalid")).toBe("true");

    await act(async () => { input.focus(); });
    await type(input, "1405/09/12");
    await act(async () => { await form!.validateFields().catch(() => undefined); });
    expect(form!.getFieldValue("dueAt")).toBe("2026-12-03");
    await waitFor(() => !input.classList.contains("ant-input-status-error"), "the error gone");
  });
});

describe("JalaliDateInput after text it does not take", () => {
  // The picker reads typed text as a date of its calendar and rolls an impossible one over (Esfand 1405 has 29 days:
  // «۱۴۰۵/۱۲/۳۰» is its ۱۴۰۶/۰۱/۰۱), and shows that date once its calendar closes; the value takes only whole dates as
  // typed. The input must show the value then, or a person sees one date and saves another — the value the person began
  // with, not a whole date typed on the way to the text.
  const cases: Array<[before: string | null, withTime: boolean, typed: string, shown: string, after: string | null]> = [
    ["2027-02-22", false, "1405/12/30", "1405/12/03", "2027-02-22"],                 // the picker's ۱۴۰۶/۰۱/۰۱
    ["2026-12-03", false, "1405/12/30", "1405/09/12", "2026-12-03"],                 // not «…/۱۲/۳» typed on the way
    [null, false, "1405/07/31", "", null],                                           // Mehr has 30; nor «…/۰۷/۳» on the way
    [null, false, "1405/13/40", "", null],                                           // the picker's ۱۴۰۶/۰۲/۰۹
    ["2026-12-03", false, "1405/09/121405/09/12", "1405/09/12", "2026-12-03"],       // two dates pasted: its ۱۷۳۸/۰۱/۲۶
    ["2026-12-03", false, "1405/0", "1405/09/12", "2026-12-03"],                     // half a date over a value: its empty input
    [null, true, "1405/09/12 14:3", "", null],                                       // a time not whole: its ۱۴:۰۳
  ];

  for (const [before, withTime, typed, shown, after] of cases)
    it(`shows the value once the calendar closes after «${typed}»${before ? ` over ${before}` : ""}`, async () => {
      let stored = before;
      function Host() {
        const [v, setV] = useState<string | null>(before);
        return <JalaliDateInput value={v} withTime={withTime} onChange={(x) => { stored = x; setV(x); }} />;
      }
      const div = await render(<Host />);
      const input = () => div.querySelector("input")!;
      await act(async () => { input().focus(); });
      await type(input(), typed);
      expect(input().value).toBe(faDigits(typed));                // while typing: what is typed
      await escape(input());
      expect(calendar()).toBeNull();
      expect(input().value).toBe(faDigits(shown));
      expect(stored).toBe(after);
    });

  it("shows it too when a click elsewhere or Tab closes the calendar, and takes a date typed afterwards", async () => {
    let stored: string | null = "2027-02-22";
    function Host() {
      const [v, setV] = useState<string | null>(stored);
      return (
        <>
          <JalaliDateInput value={v} onChange={(x) => { stored = x; setV(x); }} />
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;

    await act(async () => { input().focus(); });
    await type(input(), "1405/12/30");
    await act(async () => { document.body.dispatchEvent(new MouseEvent("click", { bubbles: true })); });
    expect(calendar()).toBeNull();
    expect(input().value).toBe(faDigits("1405/12/03"));

    await act(async () => { input().focus(); });
    expect(calendar()).not.toBeNull();
    await type(input(), "1405/13/01");
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });   // Tab
    await settle();
    expect(calendar()).toBeNull();
    expect(input().value).toBe(faDigits("1405/12/03"));
    expect(stored).toBe("2027-02-22");

    await act(async () => { input().focus(); });
    await type(input(), "1405/09/12");
    expect(stored).toBe("2026-12-03");
    expect(input().value).toBe(faDigits("1405/09/12"));
  });

  it("does not let Enter after it submit the form, which would send the value: it shows the value", async () => {
    const div = await render(
      <Form initialValues={{ until: "2027-02-22" }}>
        <Form.Item name="until"><JalaliDateInput /></Form.Item>
        <button type="submit">ثبت</button>
      </Form>,
    );
    const input = () => div.querySelector("input")!;
    /** Whether the keystroke's own action (a form's implicit submission) was cancelled. */
    const enter = async () => {
      const e = new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true });
      await act(async () => { input().dispatchEvent(e); });
      return e.defaultPrevented;
    };
    await act(async () => { input().focus(); });
    await type(input(), "1405/12/30");
    expect(await enter()).toBe(true);
    expect(calendar()).toBeNull();
    expect(input().value).toBe(faDigits("1405/12/03"));
    // after a date it takes, Enter is the form's as before
    await act(async () => { input().focus(); });
    await type(input(), "1405/12/20");
    expect(await enter()).toBe(false);
  });
});

describe("JalaliDateInput's calendar", () => {
  const popupLayer = antdTheme.getDesignToken(theme).zIndexPopupBase + 50;    // AntD's date picker's: 1050

  it("is drawn over the page, out of a table's cell that would cut it off, on the layer of AntD's popups", async () => {
    // every table clips what overflows its rows (global.css, and AntD's scroll.x): a form's grid, a row's expanded part
    const div = await render(
      <Table rowKey="k" pagination={false} scroll={{ x: true }} dataSource={[{ k: 1 }]}
        columns={[{ key: "at", title: "زمان", render: () => <JalaliDateInput value="2026-12-03T11:00:00.000Z" withTime /> }]} />,
    );
    const input = div.querySelector<HTMLInputElement>(".ant-table input")!;
    await act(async () => { input.focus(); });
    const cal = calendar()!;
    expect(cal).not.toBeNull();
    expect(div.contains(cal)).toBe(false);
    expect(cal.closest(".ant-table")).toBeNull();
    expect(document.body.contains(cal)).toBe(true);
    expect(layerOf(cal)).toBe(popupLayer);
  });

  it("stands above the drawer or dialog it opens from, a nested one's higher layer too", async () => {
    await render(
      <>
        <Modal open title="مهلت"><JalaliDateInput value={null} /></Modal>
        <Drawer open title="جانشین" zIndex={1300}><JalaliDateInput value={null} /></Drawer>
      </>,
    );
    await act(async () => { document.querySelector<HTMLInputElement>(".ant-modal input")!.focus(); });
    expect(calendar()!.closest(".ant-modal")).toBeNull();
    expect(layerOf(calendar()!)).toBe(popupLayer);                 // over the dialog's 1000
    await act(async () => { document.querySelector<HTMLInputElement>(".ant-drawer input")!.focus(); });
    await settle();
    expect(document.querySelectorAll(".rmdp-wrapper")).toHaveLength(1);
    expect(calendar()!.closest(".ant-drawer")).toBeNull();
    expect(layerOf(calendar()!)).toBe(1350);                       // over the drawer's 1300
  });

  it("keeps the focus a drawer would take back, and its clicks; Escape in it closes only the calendar", async () => {
    // AntD's drawer locks focus inside it; jsdom lays nothing out, and the lock counts only elements with a layout
    const offsetParent = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "offsetParent")!;
    Object.defineProperty(HTMLElement.prototype, "offsetParent", { configurable: true, get() { return document.body; } });
    try {
      let closed = 0;
      const outside = document.createElement("button");
      document.body.appendChild(outside);
      await render(
        <Drawer open title="جانشین" onClose={() => { closed++; }}>
          <JalaliDateInput value="2026-12-03T11:00:00.000Z" withTime />
        </Drawer>,
      );
      await settle();
      await act(async () => { outside.focus(); });
      expect(document.activeElement?.closest(".ant-drawer"), "the drawer's lock takes focus back").not.toBeNull();

      await act(async () => { document.querySelector<HTMLInputElement>(".ant-drawer .ant-input")!.focus(); });
      const cal = calendar()!;
      expect(cal.closest(".ant-drawer")).toBeNull();
      const hour = cal.querySelector<HTMLInputElement>(".rmdp-time-picker input")!;
      await act(async () => { hour.focus(); });
      await settle();
      expect(document.activeElement).toBe(hour);                   // the lock leaves it to the calendar
      expect(calendar()).not.toBeNull();                           // focus moving into the calendar keeps it open
      await act(async () => {
        for (const kind of ["pointerdown", "mousedown", "mouseup", "click"]) cal.dispatchEvent(new MouseEvent(kind, { bubbles: true }));
      });
      expect(closed).toBe(0);

      await escape(hour);
      expect(calendar()).toBeNull();
      expect(closed).toBe(0);                                      // the calendar took it
      await escape(document.body);
      expect(closed).toBe(1);                                      // then it is the drawer's
    } finally {
      Object.defineProperty(HTMLElement.prototype, "offsetParent", offsetParent);
    }
  });

  it("closes when focus leaves the field for another, not when it moves into the calendar's time", async () => {
    const div = await render(<><JalaliDateInput value={null} withTime /><Input id="next" /></>);
    const input = div.querySelector<HTMLInputElement>("input:not(#next)")!;
    await act(async () => { input.focus(); });
    await act(async () => { calendar()!.querySelector<HTMLInputElement>(".rmdp-time-picker input")!.focus(); });
    await settle();
    expect(calendar()).not.toBeNull();
    await act(async () => { input.focus(); });
    await settle();
    expect(calendar()).not.toBeNull();
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
    await settle();
    expect(calendar()).toBeNull();
    expect(input.value).toBe("");                                  // the time shown in the calendar is no value
  });
});

// ---- round 3: what is typed is not written over, a refused date is not sent, a date-time calendar stays open for its
// time, its hour and minute take what is typed, the keyboard reaches the calendar, and a page can save once
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });
/** A keystroke's event, dispatched; whether its own action (a form's submission, a move of focus) was cancelled. */
const press = async (el: Element, key: string, init: KeyboardEventInit = {}) => {
  const e = new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true, ...init });
  await act(async () => { el.dispatchEvent(e); });
  return e.defaultPrevented;
};
/** A keystroke that leaves a field's text so (the caret after it), as the browser sends it; within the caller's act. */
const keystroke = (el: HTMLInputElement, text: string) => {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(el, text);
  el.dispatchEvent(new Event("input", { bubbles: true }));
};
/** Sets a field's text as one keystroke leaves it (the caret after it). */
const edit = (el: HTMLInputElement, text: string) => act(async () => { keystroke(el, text); });
const field = (name: "hour" | "minute") => calendar()!.querySelector<HTMLInputElement>(`.rmdp-time-picker input[name=${name}]`)!;
/** A day of the month the calendar shows. */
const dayOf = (n: number) =>
  [...calendar()!.querySelectorAll<HTMLElement>("[data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")].find((d) => d.textContent === faDigits(n))!;

describe("JalaliDateInput while the person types", () => {
  it("does not write over the text being typed when the page renders again after a pause, or reads the value back late", async () => {
    let rerender = () => {};
    const sent: string[] = [];
    function Host({ late }: { late?: boolean }) {
      const [v, setV] = useState<string | null>("2026-12-03");
      const [, setTick] = useState(0);
      rerender = () => setTick((t) => t + 1);
      // a page that saves each date and reads it back later (as the members' table did), or keeps it at once
      return <JalaliDateInput value={v} onChange={(x) => { sent.push(x!); if (late) setTimeout(() => setV(x), 800); else setV(x); }} />;
    }
    const div = await render(<><Host /><Host late /></>);
    const [now, late] = [...div.querySelectorAll("input")];

    await act(async () => { now.focus(); });
    await type(now, "1405/09/1");                                   // «۱۴۰۵/۰۹/۱» is whole: the page has it
    await pause(800);                                               // the person stops to look (past the picker's 700 ms)
    await act(async () => { rerender(); });                         // and the page renders again (a query, a timer)
    expect(now.value).toBe(faDigits("1405/09/1"));                 // not «۱۴۰۵/۰۹/۰۱» under the caret
    await type(now, "1405/09/12");
    expect(sent.at(-1)).toBe("2026-12-03");
    expect(now.value).toBe(faDigits("1405/09/12"));
    await escape(now);

    sent.length = 0;
    await act(async () => { late.focus(); });
    await type(late, "1405/11/2");
    expect(sent).toEqual(["2027-01-22"]);
    await pause(900);                                               // the date read back, after the typing's pause
    expect(late.value).toBe(faDigits("1405/11/2"));                // not «۱۴۰۵/۱۱/۰۲»
    await type(late, "1405/11/28");
    expect(sent.at(-1)).toBe("2027-02-17");
    expect(late.value).toBe(faDigits("1405/11/28"));
  });

  it("shows a date the page set while the person typed once the calendar closes, and none once the page clears it", async () => {
    let set = (_: string | null) => {};
    function Host() {
      const [v, setV] = useState<string | null>(null);
      set = setV;
      return <JalaliDateInput value={v} onChange={setV} />;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector("input")!;
    await act(async () => { input().focus(); });
    await type(input(), "1405/09/");
    // the page sets a date while the person types: within the pause the picker gives the keystroke, however slow the
    // machine — set with the keystroke, the page renders it before any timer can end that pause
    await act(async () => { keystroke(input(), "1405/09/1"); set("2027-01-01"); });
    expect(input().value).toBe(faDigits("1405/09/1"));            // the text stays as typed
    await pause(900);                                               // and once the pause is over, until the calendar closes
    expect(input().value).toBe(faDigits("1405/09/1"));
    await escape(input());
    expect(input().value).toBe(faDigits("1405/10/11"));            // the value, not what was typed before it

    // a date typed into a field the page gave none, then cleared by the page (a filter's «clear»)
    await act(async () => { set(null); });
    expect(input().value).toBe("");
    await act(async () => { input().focus(); });
    await type(input(), "1405/09/12");
    await escape(input());
    await act(async () => { set(null); });
    expect(input().value).toBe("");
    // and it still takes a date typed afterwards
    await act(async () => { input().focus(); });
    await type(input(), "1405/09/20");
    await escape(input());
    expect(input().value).toBe(faDigits("1405/09/20"));
  });

  it("does not let Enter submit the old value after a day outside minDate and maxDate edited in place", async () => {
    // the separation-of-duties exception's «until»: no earlier than its first day; the month typed over in place
    let finished = 0;
    const div = await render(
      <Form initialValues={{ until: "2027-02-22" }} onFinish={() => { finished++; }}>
        <Form.Item name="until"><JalaliDateInput minDate="2027-02-20" maxDate="2027-03-10" /></Form.Item>
        <button type="submit">ثبت</button>
      </Form>,
    );
    const input = () => div.querySelector("input")!;
    expect(input().value).toBe(faDigits("1405/12/03"));
    await act(async () => { input().focus(); });
    await edit(input(), faDigits("1405/11/03"));                   // a whole date the picker refuses: before the first day
    expect(await press(input(), "Enter")).toBe(true);              // no submission of 2027-02-22 for what reads ۱۴۰۵/۱۱/۰۳
    expect(calendar()).toBeNull();
    expect(input().value).toBe(faDigits("1405/12/03"));
    expect(finished).toBe(0);
    await act(async () => { input().focus(); });
    await edit(input(), faDigits("1406/01/03"));                   // and after the last day
    expect(await press(input(), "Enter")).toBe(true);
    expect(input().value).toBe(faDigits("1405/12/03"));
  });
});

describe("JalaliDateInput's date-time calendar", () => {
  it("stays open once a day is picked, for its time; a click elsewhere, Escape and focus leaving close it", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");    // ۱۴۰۵/۰۹/۱۲ ۱۴:۳۰
      return <><JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} /><Input id="next" /></>;
    }
    const div = await render(<Host />);
    const input = div.querySelector<HTMLInputElement>("input:not(#next)")!;
    await act(async () => { input.focus(); });
    await act(async () => { dayOf(20).click(); });
    expect(calls).toEqual(["2026-12-11T11:00:00.000Z"]);           // ۱۴۰۵/۰۹/۲۰ ۱۴:۳۰
    expect(calendar()).not.toBeNull();                             // open, for the time
    expect(input.getAttribute("aria-expanded")).toBe("true");
    await edit(field("hour"), "9");
    expect(calls.at(-1)).toBe("2026-12-11T06:00:00.000Z");         // ۰۹:۳۰ the same opening
    expect(input.value).toBe(faDigits("1405/09/20 09:30"));
    await act(async () => { document.body.dispatchEvent(new MouseEvent("click", { bubbles: true })); });
    expect(calendar()).toBeNull();
    expect(input.getAttribute("aria-expanded")).toBe("false");

    await act(async () => { input.click(); });                     // focus stayed: a click opens it again
    expect(calendar()).not.toBeNull();
    await act(async () => { dayOf(21).click(); });
    expect(calendar()).not.toBeNull();
    await escape(input);
    expect(calendar()).toBeNull();

    await act(async () => { input.click(); });
    await act(async () => { dayOf(22).click(); });
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
    await settle();
    expect(calendar()).toBeNull();
    expect(input.value).toBe(faDigits("1405/09/22 09:30"));
  });

  it("stays open once a day it does not take is picked (past its last year), and gives nothing", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");    // ۱۴۰۵/۰۹/۱۲ ۱۴:۳۰
      return <><JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} /><Input id="next" /></>;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    await act(async () => { input().focus(); });
    await edit(input(), faDigits("1680/01/30 10:00"));             // the year 2301: the calendar shows its Farvardin
    await act(async () => { dayOf(20).click(); });
    expect(calendar()).not.toBeNull();                             // open, as for any day picked
    expect(input().getAttribute("aria-expanded")).toBe("true");
    expect(calls).toEqual([]);
    await escape(input());
    expect(calendar()).toBeNull();
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
    await settle();
    expect(input().value).toBe(faDigits("1405/09/12 14:30"));      // once left, the value it began with
    expect(calls).toEqual([]);
  });

  it("takes an hour or a minute typed into the calendar, a digit repeated too, and steps them with the arrow keys", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");    // ۱۴۰۵/۰۹/۱۲ ۱۴:۳۰
      return <JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} />;
    }
    const div = await render(<Host />);
    const input = div.querySelector("input")!;
    await act(async () => { input.focus(); });
    expect(field("hour").value).toBe(faDigits("14"));
    // «0» typed over the hour, then «9» after the «۰۰» it shows: 09 (the plugin read «۰۰9» as no number)
    await edit(field("hour"), "0");
    expect(field("hour").value).toBe(faDigits("00"));
    await edit(field("hour"), faDigits("00") + "9");
    expect(field("hour").value).toBe(faDigits("09"));
    expect(calls.at(-1)).toBe("2026-12-03T06:00:00.000Z");         // ۰۹:۳۰ Tehran
    // Persian digits, and a digit that makes no hour starting it again
    await edit(field("hour"), faDigits("09") + "۱");
    expect(field("hour").value).toBe(faDigits("01"));               // «۹۱» is no hour: ۰۱
    await edit(field("hour"), faDigits("01") + "۷");
    expect(field("hour").value).toBe(faDigits("17"));
    await edit(field("minute"), faDigits("30") + "5");
    expect(field("minute").value).toBe(faDigits("05"));
    await edit(field("minute"), faDigits("05") + "x");
    expect(field("minute").value).toBe(faDigits("05"));             // no digit: unchanged
    expect(input.value).toBe(faDigits("1405/09/12 17:05"));
    expect(calls.at(-1)).toBe("2026-12-03T13:35:00.000Z");
    // ArrowUp and ArrowDown on «۰۰» and «۲۲» (the plugin's own reading made them no number)
    await edit(field("minute"), "0");
    expect(await press(field("minute"), "ArrowUp")).toBe(true);
    expect(field("minute").value).toBe(faDigits("01"));
    await press(field("minute"), "ArrowDown");
    await press(field("minute"), "ArrowDown");
    expect(field("minute").value).toBe(faDigits("59"));
    expect(field("hour").value).toBe(faDigits("17"));               // round within the hour, as a clock's field goes
    await edit(field("hour"), "22");
    await press(field("hour"), "ArrowUp");
    expect(field("hour").value).toBe(faDigits("23"));
    expect(input.value).toBe(faDigits("1405/09/12 23:59"));
    expect(calendar()).not.toBeNull();
  });

  it("shows Tehran's clock when empty, whatever the browser's time zone; a time typed then is the next day's", async () => {
    const zone = process.env.TZ;
    process.env.TZ = "America/Los_Angeles";
    try {
      const calls: Array<string | null> = [];
      function Host() {
        const [v, setV] = useState<string | null>(null);
        return <JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} />;
      }
      const div = await render(<Host />);
      const input = div.querySelector("input")!;
      const before = valueObject(new Date(), true)!.format("HH");
      await act(async () => { input.focus(); });
      const after = valueObject(new Date(), true)!.format("HH");
      expect([before, after]).toContain(field("hour").value);      // Tehran's hour, not Los Angeles'
      await edit(field("hour"), "9");
      await edit(field("minute"), "3");
      await edit(field("minute"), faDigits("03") + "0");
      expect([field("hour").value, field("minute").value]).toEqual([faDigits("09"), faDigits("30")]);
      expect(input.value).toBe("");                                  // no day yet: nothing chosen, nothing filled in
      expect(calls).toEqual([]);
      const month = valueObject(new Date(), true)!;
      await act(async () => { dayOf(10).click(); });
      expect(calls).toHaveLength(1);
      expect(input.value).toBe(`${month.format("YYYY/MM")}/${faDigits("10 09:30")}`);   // this month's 10th, Tehran's
      expect(calendar()).not.toBeNull();
    } finally {
      process.env.TZ = zone;
    }
  });
});

describe("JalaliDateInput from the keyboard", () => {
  it("is a combobox whose dialog ArrowDown enters: its days, then Tab to the hour and the minute and back", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");
      return <><JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} /><Input id="next" /></>;
    }
    const div = await render(<Host />);
    const input = div.querySelector<HTMLInputElement>("input:not(#next)")!;
    expect(input.getAttribute("role")).toBe("combobox");
    expect(input.getAttribute("aria-haspopup")).toBe("dialog");
    expect(input.getAttribute("aria-expanded")).toBe("false");
    await act(async () => { input.focus(); });
    await settle();
    expect(input.getAttribute("aria-expanded")).toBe("true");
    const dialog = calendar()!;
    expect(dialog.getAttribute("role")).toBe("dialog");
    expect(input.getAttribute("aria-controls")).toBe(dialog.id);
    expect(dialog.getAttribute("aria-label")).toBeTruthy();

    expect(await press(input, "ArrowDown")).toBe(true);
    expect(document.activeElement).toBe(dialog.querySelector(".rmdp-selected"));      // the chosen day
    await press(document.activeElement!, "Tab");
    expect(document.activeElement).toBe(field("hour"));
    await press(document.activeElement!, "Tab");
    expect(document.activeElement).toBe(field("minute"));
    await press(document.activeElement!, "Tab");
    expect(document.activeElement).toBe(input);                    // back to the input, not out of the page
    expect(calendar()).not.toBeNull();
    await press(input, "ArrowDown");
    const day = document.activeElement;
    expect(day).toBe(dialog.querySelector(".rmdp-selected"));
    // a keyboard sends Shift's own keydown before Shift+Tab's: focus stays on the day (the picker's keys sent it to the
    // header's first arrow, and Shift+Tab from there back to the input), and Shift+Tab goes to the header's stop before
    // the days
    expect(await press(day!, "Shift", { shiftKey: true })).toBe(false);
    expect(document.activeElement).toBe(day);
    await press(day!, "Tab", { shiftKey: true });
    const header = [...calendar()!.querySelectorAll<HTMLElement>(".rmdp-header button, .rmdp-header [tabindex='0']")];
    expect(header.length).toBeGreaterThan(1);
    expect(document.activeElement).toBe(header.at(-1));

    // a day picked with Enter: the calendar stays open (a date-time's), focus on the day; then the time, then Escape
    await press(input, "ArrowDown");
    await act(async () => { dayOf(20).focus(); });
    await press(dayOf(20), "Enter");
    expect(calls.at(-1)).toBe("2026-12-11T11:00:00.000Z");
    expect(calendar()).not.toBeNull();
    await press(document.activeElement!, "Tab");
    expect(document.activeElement).toBe(field("hour"));
    await edit(field("hour"), "8");
    await press(field("hour"), "Enter");                           // Enter in the time: done
    expect(calendar()).toBeNull();
    expect(document.activeElement).toBe(input);
    expect(input.value).toBe(faDigits("1405/09/20 08:30"));
    expect(input.getAttribute("aria-expanded")).toBe("false");
    await act(async () => { input.click(); });
    expect(calendar()).not.toBeNull();
    await press(input, "ArrowDown");
    await press(document.activeElement!, "Escape");                // Escape in the calendar: closed, focus to the input
    expect(calendar()).toBeNull();
    expect(document.activeElement).toBe(input);
  });

  it("picks a date's day with the keyboard and closes, focus back to the input; ArrowDown opens a closed calendar", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03");
      return <JalaliDateInput value={v} onChange={(x) => { calls.push(x); setV(x); }} />;
    }
    const div = await render(<Host />);
    const input = div.querySelector("input")!;
    await act(async () => { input.focus(); });
    await escape(input);
    expect(calendar()).toBeNull();
    expect(document.activeElement).toBe(input);                    // Escape leaves focus in the field
    await press(input, "ArrowDown");
    expect(calendar()).not.toBeNull();
    await settle();
    expect(document.activeElement).toBe(calendar()!.querySelector(".rmdp-selected"));
    await act(async () => { dayOf(14).focus(); });
    await press(dayOf(14), " ");
    expect(calls).toEqual(["2026-12-05"]);
    expect(calendar()).toBeNull();
    expect(document.activeElement).toBe(input);
    expect(input.value).toBe(faDigits("1405/09/14"));
  });

  it("keeps focus in the field on a press in the calendar, so Escape closes the calendar and the next the dialog", async () => {
    let cancelled = 0;
    await render(
      <Modal open title="مهلت" onCancel={() => { cancelled++; }}>
        <JalaliDateInput value="2026-12-03T11:00:00.000Z" withTime />
      </Modal>,
    );
    const input = document.querySelector<HTMLInputElement>(".ant-modal input")!;
    await act(async () => { input.focus(); });
    const pressOn = (el: Element) => {
      const e = new MouseEvent("mousedown", { bubbles: true, cancelable: true });
      el.dispatchEvent(e);
      return e.defaultPrevented;
    };
    // the weekdays' row, a day, an arrow, the time's arrow buttons: no focus taken from the input (to the page's body)
    for (const part of [".rmdp-week-day", ".rmdp-day", ".rmdp-header .rmdp-arrow-container", ".rmdp-time-picker button", ".rmdp-calendar"])
      expect(pressOn(calendar()!.querySelector(part)!), part).toBe(true);
    expect(pressOn(calendar()!)).toBe(true);                       // its padding
    expect(pressOn(field("hour"))).toBe(false);                    // the hour and minute take it, to be typed into
    expect(pressOn(input)).toBe(false);
    await escape(input);
    expect(calendar()).toBeNull();
    expect(cancelled).toBe(0);
    await escape(input);
    expect(cancelled).toBe(1);
  });
});

describe("JalaliDateInput's onCommit", () => {
  it("gives the date once the person is done with it, not each date typed on the way", async () => {
    const commits: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03");
      return <><JalaliDateInput value={v} onChange={setV} onCommit={(x) => commits.push(x)} /><Input id="next" /></>;
    }
    const div = await render(<Host />);
    const input = div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const next = div.querySelector<HTMLInputElement>("#next")!;
    await act(async () => { input.focus(); });
    await type(input, "1405/11/28");                               // «…/۱۱/۲» on the way is whole too
    expect(commits).toEqual([]);
    await act(async () => { next.focus(); });                      // Tab
    await settle();
    expect(commits).toEqual(["2027-02-17"]);

    await act(async () => { input.focus(); });
    await escape(input);                                           // nothing changed: nothing given
    await act(async () => { next.focus(); });
    await settle();
    expect(commits).toHaveLength(1);

    await act(async () => { input.focus(); });
    await act(async () => { dayOf(20).click(); });                 // a day picked
    expect(commits).toEqual(["2027-02-17", "2027-02-09"]);
    await act(async () => { input.focus(); });
    await type(input, "1405/11/25");
    expect(await press(input, "Enter")).toBe(false);               // Enter: done (and the form's)
    expect(commits.at(-1)).toBe("2027-02-14");
    await edit(input, "");
    await act(async () => { next.focus(); });
    await settle();
    expect(commits.at(-1)).toBeNull();                             // cleared
    expect(commits).toHaveLength(4);
  });
});

// ---- round 4: text the field refuses brings back the value the person began with, ArrowDown waits for a calendar the
// popper keeps hidden, a modifier's own keydown stays on the day, the time steps round within the day, onCommit alone
const jalaliOf = (iso: string) => {
  const [y, m, d] = iso.split("-").map(Number);
  const j = toJalaali(y, m, d);
  return `${j.jy}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}`;
};

describe("JalaliDateInput once the person is done with text it refuses", () => {
  // Each whole date on the way to the text is the page's while the person types (a form's checks see it), but the text
  // they end with is refused — a day its month lacks, a day outside minDate and maxDate: the date on the way («۱۴۰۵/۱۲/۳»
  // before «۱۴۰۵/۱۲/۳۰», «۱۴۰۶/۱۰/۲» before «۱۴۰۶/۱۰/۲۰» past the last day) was kept, shown, committed and saved.
  const cases: Array<{ what: string; before: string | null; steps: Array<["type" | "edit", string]>; onWay: string; min?: string; max?: string }> = [
    { what: "a day Esfand 1405 lacks", before: "2026-12-03", steps: [["type", "1405/12/30"]], onWay: "2027-02-22" },
    { what: "a day Mehr lacks", before: null, steps: [["type", "1405/07/31"]], onWay: "2026-09-25" },
    { what: "a day past maxDate", before: "2026-12-03", max: "2028-01-05", steps: [["type", "1406/10/20"]], onWay: "2027-12-23" },
    // the month typed over in place, as the separation-of-duties exception's «until» no earlier than its first day
    { what: "a day before minDate", before: null, min: "2027-01-10", steps: [["type", "1405/11/05"], ["edit", "1405/1/05"], ["edit", "1405/10/05"]], onWay: "2027-01-25" },
  ];
  const finishes: Array<[how: string, finish: (input: HTMLInputElement, next: HTMLInputElement) => Promise<unknown>]> = [
    ["Escape", (input) => escape(input)],
    ["Tab", async (_, next) => { await act(async () => { next.focus(); }); await settle(); }],
    ["a click elsewhere", () => act(async () => { document.body.dispatchEvent(new MouseEvent("click", { bubbles: true })); })],
  ];

  for (const c of cases)
    for (const [how, finish] of finishes)
      it(`${c.what}: ${how} brings back ${c.before ?? "no date"} for the page too, and commits nothing`, async () => {
        let stored = c.before;
        const commits: Array<string | null> = [];
        function Host() {
          const [v, setV] = useState<string | null>(c.before);
          return (
            <>
              <JalaliDateInput value={v} minDate={c.min} maxDate={c.max} onChange={(x) => { stored = x; setV(x); }} onCommit={(x) => commits.push(x)} />
              <Input id="next" />
            </>
          );
        }
        const div = await render(<Host />);
        const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
        await act(async () => { input().focus(); });
        for (const [kind, text] of c.steps) await (kind === "type" ? type(input(), text) : edit(input(), text));
        expect(stored).toBe(c.onWay);                                // the page had the date on the way
        expect(input().value).toBe(faDigits(c.steps.at(-1)![1]));     // and the text stays as typed
        await finish(input(), div.querySelector<HTMLInputElement>("#next")!);
        expect(calendar()).toBeNull();
        expect(input().value).toBe(c.before ? faDigits(jalaliOf(c.before)) : "");
        expect(stored).toBe(c.before);
        expect(commits).toEqual([]);
      });

  it("in a form: the form's value goes back with its checks, Enter after the text submits nothing and the next the value it had", async () => {
    let form: FormInstance | undefined;
    const finished: unknown[] = [];
    function Host() {
      const [f] = Form.useForm();
      form = f;
      return (
        <Form form={f} initialValues={{ until: "2026-12-03" }} onFinish={(v) => finished.push(v)}>
          <Form.Item name="until" rules={[{ validator: async (_, v) => { if (v > "2027-02-20") throw new Error("دیرتر از اول اسفند نه"); } }]}>
            <JalaliDateInput maxDate="2028-01-05" />
          </Form.Item>
          <button type="submit">ثبت</button>
        </Form>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector("input")!;
    const submit = div.querySelector<HTMLButtonElement>("button[type=submit]")!;
    // the calendar open, as focus opens it, and closed (Escape; typing opens none)
    for (const [round, [closed, text, onWay]] of ([[false, "1405/12/30", "2027-02-22"], [true, "1406/10/20", "2027-12-23"]] as const).entries()) {
      await act(async () => { input().focus(); });
      if (closed) await escape(input());
      expect(calendar() === null).toBe(closed);
      await type(input(), text);
      expect(form!.getFieldValue("until")).toBe(onWay);             // the form had each whole date on the way, and checked it
      await waitFor(() => div.textContent!.includes("دیرتر از اول اسفند نه"), "the form's check of the date on the way");
      expect(await press(input(), "Enter")).toBe(true);            // no submission
      expect(form!.getFieldValue("until")).toBe("2026-12-03");      // the value it had, checked again
      await waitFor(() => !div.textContent!.includes("دیرتر از اول اسفند نه"), "the check passed");
      expect(input().value).toBe(faDigits("1405/09/12"));
      expect(calendar()).toBeNull();
      expect(document.activeElement).toBe(input());
      expect(await press(input(), "Enter")).toBe(false);           // the form's: its implicit submission sends the value
      await act(async () => { submit.click(); });
      await waitFor(() => finished.length === round + 1, "the form submitted");
      expect(finished.at(-1)).toEqual({ until: "2026-12-03" });
    }
  });

  it("in a form: a press on its submit button right after the text sends the value it had, the calendar open or closed", async () => {
    // A press as the browser makes it: focus goes to the button at the press, and its click comes before any timer — a
    // value put back a turn later was too late, and the form sent the date on the way.
    const pressOn = (el: HTMLElement) => act(async () => {
      el.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      el.focus();
      el.dispatchEvent(new MouseEvent("mouseup", { bubbles: true }));
      el.click();
    });
    let form: FormInstance | undefined;
    const finished: unknown[] = [];
    function Host() {
      const [f] = Form.useForm();
      form = f;
      return (
        <Form form={f} initialValues={{ until: "2026-12-03" }} onFinish={(v) => finished.push(v)}>
          <Form.Item name="until"><JalaliDateInput maxDate="2028-01-05" /></Form.Item>
          <button type="submit">ثبت</button>
        </Form>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector("input")!;
    const submit = div.querySelector<HTMLButtonElement>("button[type=submit]")!;
    for (const [round, [closed, text, onWay]] of ([[false, "1405/12/30", "2027-02-22"], [true, "1406/10/20", "2027-12-23"]] as const).entries()) {
      await act(async () => { input().focus(); });
      if (closed) await escape(input());
      expect(calendar() === null).toBe(closed);
      await type(input(), text);
      expect(form!.getFieldValue("until")).toBe(onWay);
      await pressOn(submit);
      await waitFor(() => finished.length === round + 1, "the form submitted");
      expect(finished.at(-1)).toEqual({ until: "2026-12-03" });
      expect(calendar()).toBeNull();
      expect(input().value).toBe(faDigits("1405/09/12"));
    }
  });

  it("warns while a whole date it refuses stays in the input, not for half a date nor for the page's own value", async () => {
    function Host({ min, max }: { min?: string; max?: string }) {
      const [v, setV] = useState<string | null>("2026-12-03");
      return <JalaliDateInput value={v} minDate={min} maxDate={max} onChange={setV} />;
    }
    const div = await render(<><Host max="2028-01-05" /><Host min="2027-01-10" /></>);
    const inputs = () => [...div.querySelectorAll("input")];
    const warned = (el: HTMLInputElement) => el.classList.contains("ant-input-status-warning") && el.getAttribute("aria-invalid") === "true";
    expect(inputs().map(warned)).toEqual([false, false]);         // the second's value is before its minDate: the page's
    const input = () => inputs()[0];
    await act(async () => { input().focus(); });
    await type(input(), "1405/12/3");
    expect(warned(input())).toBe(false);
    await type(input(), "1405/12/30");                             // a day Esfand 1405 lacks
    expect(warned(input())).toBe(true);
    await edit(input(), faDigits("1405/12/2"));
    expect(warned(input())).toBe(false);
    await edit(input(), faDigits("1406/10/20"));                   // past the last day
    expect(warned(input())).toBe(true);
    await edit(input(), faDigits("1406/10/"));                     // half a date, being typed
    expect(warned(input())).toBe(false);
    await edit(input(), faDigits("1406/10/20"));
    await escape(input());
    expect(input().value).toBe(faDigits("1405/09/12"));
    expect(warned(input())).toBe(false);
    expect(input().hasAttribute("aria-invalid")).toBe(false);
  });
});

describe("JalaliDateInput with onCommit alone", () => {
  it("keeps the date being chosen itself, gives the page the date chosen and nothing for text it refuses; a commit refused shows the page's", async () => {
    const commits: Array<string | null> = [];
    let refuse = false;
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03");
      return (
        <>
          <JalaliDateInput value={v} onCommit={async (x) => { commits.push(x); if (refuse) return false; setV(x); }} />
          <span id="page">{v}</span>
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const page = () => div.querySelector("#page")!.textContent;
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };

    await act(async () => { input().focus(); });
    await type(input(), "1405/11/28");                             // «…/۱۱/۲» on the way: the field's own
    expect(page()).toBe("2026-12-03");
    expect(commits).toEqual([]);
    expect(input().value).toBe(faDigits("1405/11/28"));
    await tab();
    expect(commits).toEqual(["2027-02-17"]);
    expect(page()).toBe("2027-02-17");

    await act(async () => { input().focus(); });
    await type(input(), "1405/12/30");                             // refused: nor «…/۱۲/۳» typed on the way
    await tab();
    expect(commits).toEqual(["2027-02-17"]);
    expect(input().value).toBe(faDigits("1405/11/28"));

    refuse = true;
    await act(async () => { input().focus(); });
    await type(input(), "1405/11/20");
    await tab();
    await waitFor(() => input().value === faDigits("1405/11/28"), "the page's date back in the field");
    expect(commits).toEqual(["2027-02-17", "2027-02-09"]);
    expect(page()).toBe("2027-02-17");

    refuse = false;
    await act(async () => { input().focus(); });
    await act(async () => { dayOf(5).click(); });                  // a day picked closes the calendar: given at once
    expect(commits.at(-1)).toBe("2027-01-25");
    expect(page()).toBe("2027-01-25");
    expect(input().value).toBe(faDigits("1405/11/05"));
  });
});

describe("JalaliDateInput's keyboard, round 4", () => {
  it("takes ArrowDown to the days once the popper shows a calendar it keeps hidden a while, every time", async () => {
    // A browser gives no focus to an element in a hidden subtree, and the popper keeps the calendar hidden until it has
    // placed it — a while on a busy page or in a nested drawer —: a focus tried once, early, was lost. jsdom focuses
    // anything, so here it does as browsers do, and the popper's box is held hidden as long as the test says.
    const focus = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "focus")!;
    Object.defineProperty(HTMLElement.prototype, "focus", {
      configurable: true, writable: true,
      value(this: HTMLElement, options?: FocusOptions) {
        if (getComputedStyle(this).visibility !== "hidden") focus.value.call(this, options);
      },
    });
    let hold = true;
    const popper = () => (calendar()?.parentElement?.parentElement as HTMLElement | undefined) ?? null;
    const watch = new MutationObserver(() => {
      const box = popper();
      if (hold && box && box.style.visibility !== "hidden") box.style.visibility = "hidden";
    });
    watch.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ["style"] });
    try {
      const div = await render(<JalaliDateInput value="2026-12-03" />);
      const input = () => div.querySelector("input")!;
      await act(async () => { input().focus(); });
      for (let round = 0; round < 3; round++) {
        hold = true;
        await escape(document.activeElement!);                      // closed, focus in the input
        expect(calendar()).toBeNull();
        expect(document.activeElement).toBe(input());
        expect(await press(input(), "ArrowDown")).toBe(true);
        expect(calendar()).not.toBeNull();
        await pause(150);                                            // the calendar still hidden: no day can take focus
        expect(getComputedStyle(calendar()!).visibility).toBe("hidden");
        expect(document.activeElement).toBe(input());
        hold = false;
        await act(async () => { popper()!.style.visibility = "visible"; });
        await settle();                                              // the next frame
        expect(document.activeElement, `round ${round + 1}`).toBe(calendar()!.querySelector(".rmdp-selected"));
      }
    } finally {
      watch.disconnect();
      Object.defineProperty(HTMLElement.prototype, "focus", focus);
    }
  });

  it("leaves focus on the day for a modifier's own keydown (Control, Alt, Meta, Alt+Shift); the arrows still move it", async () => {
    const div = await render(<JalaliDateInput value="2026-12-03" />);
    const input = div.querySelector("input")!;
    await act(async () => { input.focus(); });
    await press(input, "ArrowDown");
    const day = document.activeElement!;
    expect(day).toBe(calendar()!.querySelector(".rmdp-selected"));
    for (const [key, init] of [["Control", { ctrlKey: true }], ["Alt", { altKey: true }], ["Meta", { metaKey: true }], ["Shift", { altKey: true, shiftKey: true }]] as const) {
      await press(day, key, init);
      expect(document.activeElement, key).toBe(day);
    }
    await press(day, "ArrowLeft");
    expect(document.activeElement).not.toBe(day);
    expect(document.activeElement!.classList.contains("rmdp-day")).toBe(true);
  });
});

describe("JalaliDateInput's time, stepped", () => {
  it("goes round within the day and the hour, from the arrow keys and the plugin's buttons alike", async () => {
    const calls: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T20:00:00.000Z");    // ۱۴۰۵/۰۹/۱۲ ۲۳:۳۰
      return <JalaliDateInput value={v} withTime onChange={(x) => { calls.push(x); setV(x); }} />;
    }
    const div = await render(<Host />);
    const input = div.querySelector("input")!;
    await act(async () => { input.focus(); });
    const arrow = (name: "hour" | "minute", way: "up" | "down") => field(name).parentElement!.querySelector<HTMLElement>(`.rmdp-${way}`)!;
    const shows = (time: string) => {
      expect(input.value).toBe(faDigits(`1405/09/12 ${time}`));    // the same day
      expect([field("hour").value, field("minute").value]).toEqual(faDigits(time).split(":"));
    };
    expect(await press(field("hour"), "ArrowUp")).toBe(true);
    shows("00:30");                                                 // not the next day's ۰۰:۳۰
    expect(calls.at(-1)).toBe("2026-12-02T21:00:00.000Z");
    await press(field("hour"), "ArrowDown");
    shows("23:30");
    await edit(field("minute"), "59");
    shows("23:59");
    await press(field("minute"), "ArrowUp");
    shows("23:00");                                                 // not the next day's ۰۰:۰۰
    await press(field("minute"), "ArrowDown");
    shows("23:59");
    // the plugin's own buttons above and below each field step the same way
    await act(async () => { arrow("hour", "up").click(); });
    shows("00:59");
    await act(async () => { arrow("minute", "up").click(); });
    shows("00:00");
    await act(async () => { arrow("minute", "down").click(); });
    shows("00:59");
    await act(async () => { arrow("hour", "down").click(); });
    shows("23:59");
    expect(calls.at(-1)).toBe("2026-12-03T20:29:00.000Z");
    expect(calendar()).not.toBeNull();
  });
});

// ---- round 5: a day picked in the calendar after text the field refuses, or half a date, is the date chosen; digits
// typed on an Arabic keyboard are read as Persian ones
describe("JalaliDateInput, a day picked after text it refuses or half a date", () => {
  // The picker takes the day picked and closes its calendar in the same click or keystroke, before the input shows that
  // day: the field read the text still typed there as refused and put the value the person began with back over the day
  // (a whole date typed on the way), or showed the day and committed nothing (none on the way) — a form kept the old day.
  const before = "2026-12-03";                                       // ۱۴۰۵/۰۹/۱۲
  const texts = [
    // the calendar on the picker's ۱۴۰۶/۰۱/۰۱, «۱۴۰۵/۱۲/۳» typed on the way
    { what: "a day Esfand 1405 lacks", text: "1405/12/30", onWay: "2027-02-22", day: 20, picked: "2027-04-09" },
    // on «۱۴۰۶/۱۰/۲» typed on the way; the last day ۱۴۰۶/۱۰/۱۵
    { what: "a day past maxDate", text: "1406/10/20", max: "2028-01-05", onWay: "2027-12-23", day: 10, picked: "2027-12-31" },
    // on the month of the value the person began with
    { what: "half a date", text: "1405/1", onWay: before, day: 20, picked: "2026-12-11" },
  ];
  const picks: Array<[how: string, pick: (day: () => HTMLElement, input: HTMLInputElement) => Promise<unknown>]> = [
    // a press as the browser makes it: the field cancels the press, so focus stays in the input; then the click
    ["a click", (day) => act(async () => {
      day().dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      day().click();
    })],
    ["Enter", async (day, input) => { await press(input, "ArrowDown"); await act(async () => { day().focus(); }); await press(day(), "Enter"); }],
    ["Space", async (day, input) => { await press(input, "ArrowDown"); await act(async () => { day().focus(); }); await press(day(), " "); }],
  ];
  const modes = ["a form", "onChange and onCommit", "onCommit alone"] as const;

  for (const c of texts)
    for (const [how, pick] of picks)
      for (const mode of modes)
        it(`${mode}: ${how} on a day after ${c.what} takes that day, given once`, async () => {
          let stored: string | null = before;
          const commits: Array<string | null> = [];
          const finished: unknown[] = [];
          let form: FormInstance | undefined;
          function InForm() {
            const [f] = Form.useForm();
            form = f;
            return (
              <Form form={f} initialValues={{ until: before }} onFinish={(v) => finished.push(v)}>
                <Form.Item name="until"><JalaliDateInput maxDate={c.max} /></Form.Item>
                <Input id="next" />
                <button type="submit">ثبت</button>
              </Form>
            );
          }
          function OnPage() {
            const [v, setV] = useState<string | null>(before);
            return (
              <>
                {mode === "onChange and onCommit"
                  ? <JalaliDateInput value={v} maxDate={c.max} onChange={(x) => { stored = x; setV(x); }} onCommit={(x) => commits.push(x)} />
                  : <JalaliDateInput value={v} maxDate={c.max} onCommit={(x) => { commits.push(x); stored = x; setV(x); }} />}
                <Input id="next" />
              </>
            );
          }
          const value = () => (mode === "a form" ? form!.getFieldValue("until") : stored);
          const div = await render(mode === "a form" ? <InForm /> : <OnPage />);
          const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
          await act(async () => { input().focus(); });
          await type(input(), c.text);
          expect(input().value).toBe(faDigits(c.text));
          expect(value()).toBe(mode === "onCommit alone" ? before : c.onWay);
          await pick(() => dayOf(c.day), input());
          expect(calendar()).toBeNull();
          expect(input().value).toBe(faDigits(jalaliOf(c.picked)));
          expect(value()).toBe(c.picked);
          if (mode !== "a form") expect(commits).toEqual([c.picked]);
          if (how !== "a click") expect(document.activeElement).toBe(input());
          // leaving the field afterwards keeps the day and gives nothing more
          await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
          await settle();
          expect(input().value).toBe(faDigits(jalaliOf(c.picked)));
          expect(value()).toBe(c.picked);
          if (mode !== "a form") expect(commits).toEqual([c.picked]);
          else {
            await act(async () => { div.querySelector<HTMLButtonElement>("button[type=submit]")!.click(); });
            await waitFor(() => finished.length === 1, "the form submitted");
            expect(finished[0]).toEqual({ until: c.picked });
          }
        });
});

describe("JalaliDateInput, digits typed on an Arabic keyboard", () => {
  it("reads them as Persian digits: a date typed in them is taken, one it refuses warned and refused, the caret kept", async () => {
    // The picker reads Persian and Latin digits only: «١٤٠٥/١١/٢٨» was no date to it, while the field read it as one —
    // no warning, and the text was gone once the person left the field.
    const arabic = (s: string) => s.replace(/[0-9]/g, (d) => "٠١٢٣٤٥٦٧٨٩"[+d]);
    let stored: string | null = "2026-12-03";
    const commits: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>(stored);
      return <><JalaliDateInput value={v} onChange={(x) => { stored = x; setV(x); }} onCommit={(x) => commits.push(x)} /><Input id="next" /></>;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
    const warned = () => input().classList.contains("ant-input-status-warning");

    await act(async () => { input().focus(); });
    await type(input(), arabic("1405/11/28"));
    expect(input().value).toBe(faDigits("1405/11/28"));             // in Persian digits, as Latin ones are shown
    expect(stored).toBe("2027-02-17");
    await tab();
    expect(input().value).toBe(faDigits("1405/11/28"));
    expect(commits).toEqual(["2027-02-17"]);

    await act(async () => { input().focus(); });
    await type(input(), arabic("1405/12/30"));                      // a day Esfand 1405 lacks
    expect(warned()).toBe(true);
    await tab();
    expect(input().value).toBe(faDigits("1405/11/28"));
    expect(stored).toBe("2027-02-17");
    expect(commits).toEqual(["2027-02-17"]);

    // one digit typed over the month's, the caret after it: it stays there
    await act(async () => { input().focus(); });
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input(), faDigits("1405/1") + "٢" + faDigits("/28"));
      input().setSelectionRange(7, 7);
      input().dispatchEvent(new Event("input", { bubbles: true }));
    });
    expect(input().value).toBe(faDigits("1405/12/28"));
    expect(input().selectionStart).toBe(7);
    expect(stored).toBe("2027-03-19");
  });
});

// ---- round 6: a commit the page refuses shows the page's date at once, also to someone still in the field — a day picked
// with the keyboard, or Enter, right after typing: within the pause the picker gives each keystroke it shows no date it
// is given, so the field kept the date refused (the day picked, the date typed) until the person left it
describe("JalaliDateInput, a commit refused while the person is still in the field", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  // what is typed, then at once (no pause) how the date is chosen: Enter or Space on a day of the calendar, or Enter on
  // the text; the date chosen
  const cases: Array<{ what: string; text: string; how: "a click" | "Enter" | "Space" | "Enter on the text"; day?: number; chosen: string }> = [
    { what: "half a date", text: "1405/1", how: "Enter", day: 20, chosen: "2026-12-11" },
    { what: "half a date", text: "1405/1", how: "Space", day: 20, chosen: "2026-12-11" },
    // the calendar on the picker's ۱۴۰۶/۰۱/۰۱
    { what: "a day Esfand 1405 lacks", text: "1405/12/30", how: "Enter", day: 20, chosen: "2027-04-09" },
    { what: "a day Esfand 1405 lacks", text: "1405/12/30", how: "Space", day: 20, chosen: "2027-04-09" },
    // a whole date: the calendar on its month
    { what: "a whole date", text: "1405/10/2", how: "Enter", day: 5, chosen: "2026-12-26" },
    { what: "a whole date", text: "1405/10/20", how: "Enter on the text", chosen: "2027-01-10" },
    // with the mouse the picker leaves the input as it closes: the field was left, and showed the saved date before too
    { what: "half a date", text: "1405/1", how: "a click", day: 20, chosen: "2026-12-11" },
  ];
  async function choose(c: (typeof cases)[number], input: () => HTMLInputElement) {
    await type(input(), c.text);
    if (c.how === "Enter on the text") await press(input(), "Enter");
    else if (c.how === "a click") await act(async () => {
      dayOf(c.day!).dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      dayOf(c.day!).click();
    });
    else {
      await press(input(), "ArrowDown");
      await act(async () => { dayOf(c.day!).focus(); });
      await press(dayOf(c.day!), c.how === "Enter" ? "Enter" : " ");
    }
  }
  const name = (c: (typeof cases)[number]) => (c.how === "Enter on the text" ? "Enter" : `${c.how} on a day`) + ` right after ${c.what}`;

  for (const c of cases)
    it(`onCommit alone: ${name(c)}, refused: the page's date at once, focus kept; then a date taken as before`, async () => {
      const commits: Array<string | null> = [];
      let refuse = true;
      function Host() {
        const [v, setV] = useState<string | null>(saved);
        return (
          <>
            <JalaliDateInput value={v} onCommit={async (x) => { commits.push(x); if (refuse) return false; setV(x); }} />
            <Input id="next" />
          </>
        );
      }
      const div = await render(<Host />);
      const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
      const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
      await act(async () => { input().focus(); });
      await choose(c, input);
      await settle();
      expect(commits).toEqual([c.chosen]);
      expect(input().value).toBe(faDigits("1405/09/12"));            // the page's date, at once
      if (c.how !== "a click") expect(document.activeElement).toBe(input());
      await pause(900);                                              // past the picker's pause: still the page's
      expect(input().value).toBe(faDigits("1405/09/12"));
      expect(input().classList.contains("ant-input-status-warning")).toBe(false);
      await tab();                                                   // leaving gives nothing more
      expect(commits).toEqual([c.chosen]);
      expect(input().value).toBe(faDigits("1405/09/12"));

      // accepted, the same way: the date chosen is shown and given once
      refuse = false;
      await act(async () => { input().focus(); });
      await choose(c, input);
      await settle();
      expect(commits).toEqual([c.chosen, c.chosen]);
      expect(input().value).toBe(faDigits(jalaliOf(c.chosen)));
      if (c.how !== "a click") expect(document.activeElement).toBe(input());
      await pause(900);
      expect(input().value).toBe(faDigits(jalaliOf(c.chosen)));
      await tab();
      expect(commits).toEqual([c.chosen, c.chosen]);
    });

  it("onChange and onCommit: a page that puts its saved date back as it refuses the commit has it shown at once", async () => {
    const commits: Array<string | null> = [];
    let stored: string | null = saved;
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      return (
        <>
          <JalaliDateInput value={v} onChange={(x) => { stored = x; setV(x); }} onCommit={(x) => { commits.push(x); stored = saved; setV(saved); }} />
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    await act(async () => { input().focus(); });
    await type(input(), "1405/10/20");
    expect(stored).toBe("2027-01-10");
    await press(input(), "Enter");
    await settle();
    expect(commits).toEqual(["2027-01-10"]);
    expect(stored).toBe(saved);
    expect(input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(input());
    await pause(900);
    expect(input().value).toBe(faDigits("1405/09/12"));
  });

  it("still keeps the text being typed over a date the page sets meanwhile, after a commit too", async () => {
    // typing again after a commit is no longer being done with the field: a date the page sets then is shown once the
    // calendar closes, as before — not written over the text under the caret
    let set = (_: string | null) => {};
    const commits: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      set = setV;
      return <JalaliDateInput value={v} onChange={setV} onCommit={(x) => commits.push(x)} />;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector("input")!;
    await act(async () => { input().focus(); });
    await type(input(), "1405/10/20");
    await press(input(), "Enter");
    expect(commits).toEqual(["2027-01-10"]);
    // typing again, and the page sets a date meanwhile: set with the keystroke, within its pause however slow the machine
    await act(async () => { keystroke(input(), faDigits("1405/10/2")); set("2027-03-01"); });
    expect(input().value).toBe(faDigits("1405/10/2"));
    await pause(900);
    expect(input().value).toBe(faDigits("1405/10/2"));
    await escape(input());
    expect(input().value).toBe(faDigits("1405/12/10"));
  });
});

// ---- round 6: the page's date is shown at once when it refuses one, in the keystroke that picked it too, the calendar
// left as it was; Tehran's today; a page's Ctrl+S settles the field in place
describe("JalaliDateInput, a date the page refuses, round 6", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  /** AntD's drawer locks focus inside it; jsdom lays nothing out, and the lock counts only elements with a layout. */
  async function laidOut(run: () => Promise<void>) {
    const offsetParent = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "offsetParent")!;
    Object.defineProperty(HTMLElement.prototype, "offsetParent", { configurable: true, get() { return document.body; } });
    try {
      await run();
    } finally {
      Object.defineProperty(HTMLElement.prototype, "offsetParent", offsetParent);
    }
  }

  it("onCommit alone, in a drawer: Enter on a date the page refuses leaves the calendar open as one it takes; Escape closes it, the next the drawer", () =>
    laidOut(async () => {
      let closed = 0;
      let refuse = false;
      const commits: Array<string | null> = [];
      function Host() {
        const [v, setV] = useState<string | null>(saved);
        return <JalaliDateInput value={v} onCommit={async (x) => { commits.push(x); if (refuse) return false; setV(x); }} />;
      }
      await render(<Drawer open title="جانشین" onClose={() => { closed++; }}><Host /></Drawer>);
      await settle();
      const input = () => document.querySelector<HTMLInputElement>(".ant-drawer .ant-input")!;
      for (const [text, chosen, shows] of [["1405/10/18", "2027-01-08", "1405/10/18"], ["1405/10/20", "2027-01-10", "1405/10/18"]]) {
        refuse = text === "1405/10/20";
        await act(async () => { input().focus(); input().click(); });
        await settle();
        expect(calendar()).not.toBeNull();
        await type(input(), text);
        await press(input(), "Enter");
        await settle();
        expect(commits.at(-1)).toBe(chosen);
        expect(input().value, text).toBe(faDigits(shows));          // refused: the page's date at once
        expect(calendar(), `the calendar after Enter on ${text}`).not.toBeNull();
        expect(document.activeElement).toBe(input());
        await escape(input());
        expect(calendar()).toBeNull();
        expect(closed, "Escape closes the calendar, not the drawer").toBe(0);
      }
      await escape(input());
      expect(closed).toBe(1);                                      // with the calendar closed, Escape is the drawer's again
      expect(commits).toEqual(["2027-01-08", "2027-01-10"]);
    }));

  for (const how of ["Enter", "Space"] as const)
    it(`onChange and onCommit: a day picked with ${how} that the page refuses in that same keystroke is not shown; then one taken is`, async () => {
      const commits: Array<string | null> = [];
      let refuse = true;
      function Host() {
        const [v, setV] = useState<string | null>(saved);
        // refused at once (no await): the picker's onChange and the refusal are one update, the date picked never rendered
        return <JalaliDateInput value={v} onChange={setV} onCommit={(x) => { commits.push(x); if (refuse) setV(saved); }} />;
      }
      const div = await render(<Host />);
      const input = () => div.querySelector<HTMLInputElement>("input")!;
      const pick = async (day: number) => {
        await press(input(), "ArrowDown");
        await act(async () => { dayOf(day).focus(); });
        await press(dayOf(day), how === "Enter" ? "Enter" : " ");
        await settle();
      };
      await act(async () => { input().focus(); });
      await type(input(), "1405/1");                               // half a date, then a day at once
      await pick(20);
      expect(commits).toEqual(["2026-12-11"]);
      expect(input().value).toBe(faDigits("1405/09/12"));          // the page's date, at once
      expect(document.activeElement).toBe(input());
      await pause(900);                                            // past the picker's pause: still the page's
      expect(input().value).toBe(faDigits("1405/09/12"));

      refuse = false;
      await pick(20);
      expect(commits).toEqual(["2026-12-11", "2026-12-11"]);
      expect(input().value).toBe(faDigits("1405/09/20"));
      expect(document.activeElement).toBe(input());
    });

  it("onChange alone: a day picked with the keyboard that the page does not take is not shown; one it takes is", async () => {
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      // a page that takes no date before its own
      return <JalaliDateInput value={v} onChange={(x) => { if (!x || x >= saved) setV(x); }} />;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input")!;
    const pick = async (day: number) => {
      await press(input(), "ArrowDown");
      await act(async () => { dayOf(day).focus(); });
      await press(dayOf(day), "Enter");
      await settle();
    };
    await act(async () => { input().focus(); });
    await pick(5);
    expect(input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(input());
    await pause(900);
    expect(input().value).toBe(faDigits("1405/09/12"));
    await pick(20);
    expect(input().value).toBe(faDigits("1405/09/20"));
  });

  it("marks Tehran's today, the day ArrowDown goes to with no date chosen, east or west of Tehran near midnight", async () => {
    const zone = process.env.TZ;
    vi.useFakeTimers({ toFake: ["Date"] });
    try {
      for (const c of [
        // 22:00 in Tehran on ۱۴۰۵/۱۰/۰۵, already 08:30 the next day on Kiritimati (UTC+14)
        { zone: "Pacific/Kiritimati", at: "2026-12-26T18:30:00Z", today: 5 },
        // 00:30 in Tehran on ۱۴۰۵/۱۰/۰۶, still 13:00 the day before in Los Angeles
        { zone: "America/Los_Angeles", at: "2026-12-26T21:00:00Z", today: 6 },
      ]) {
        process.env.TZ = c.zone;
        vi.setSystemTime(new Date(c.at));
        for (const withTime of [false, true]) {
          const div = await render(<JalaliDateInput value={null} withTime={withTime} />);
          const input = div.querySelector<HTMLInputElement>("input")!;
          await act(async () => { input.focus(); });
          await settle();
          const marked = [...calendar()!.querySelectorAll("[data-active='true'] .rmdp-today")].map((d) => d.textContent);
          expect(marked, `${c.zone}${withTime ? ", with time" : ""}`).toEqual([faDigits(c.today)]);
          await press(input, "ArrowDown");
          await waitFor(() => !!document.activeElement?.classList.contains("rmdp-day"), "focus on a day");
          expect(document.activeElement!.textContent).toBe(faDigits(c.today));
          expect(input.value).toBe("");                            // nothing chosen
          for (const done of cleanups.splice(0)) await done();
          document.body.innerHTML = "";
        }
      }
    } finally {
      vi.useRealTimers();
      if (zone === undefined) delete process.env.TZ;
      else process.env.TZ = zone;
    }
  });

  it("settles in place on a page's Ctrl+S, from the input, a day or the hour: the calendar closed, focus in the input", async () => {
    const saves: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");   // ۱۴۰۵/۰۹/۱۲ ۱۴:۳۰
      useSaveShortcut(() => { saves.push(v); });
      return <JalaliDateInput value={v} onChange={setV} withTime />;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input")!;
    const ctrlS = async () => {
      await press(document.activeElement ?? document.body, "s", { code: "KeyS", ctrlKey: true });
      await settle();
    };
    for (const where of ["the input", "a day", "the hour"]) {
      await act(async () => { input().focus(); input().click(); });
      await settle();
      expect(calendar()).not.toBeNull();
      if (where === "a day") {
        await press(input(), "ArrowDown");
        await waitFor(() => !!document.activeElement?.classList.contains("rmdp-day"), "focus on a day");
      } else if (where === "the hour") await act(async () => { field("hour").focus(); });
      await ctrlS();
      expect(calendar(), where).toBeNull();
      expect(document.activeElement, where).toBe(input());
      expect(input().value).toBe(faDigits("1405/09/12 14:30"));
    }
    // text the field refuses (Esfand 1405 has 29 days), the calendar closed: the date it had, for the save too
    await escape(input());
    await type(input(), "1405/12/30 10:00");
    expect(calendar()).toBeNull();
    await ctrlS();
    expect(saves.at(-1)).toBe("2026-12-03T11:00:00.000Z");
    expect(input().value).toBe(faDigits("1405/09/12 14:30"));
    expect(document.activeElement).toBe(input());
    expect(calendar()).toBeNull();
    await pause(900);
    expect(input().value).toBe(faDigits("1405/09/12 14:30"));
    expect(saves).toHaveLength(4);
    expect(new Set(saves)).toEqual(new Set(["2026-12-03T11:00:00.000Z"]));
  });

  it("after a commit, a date-time day picked is a choice still being made: focus stays in the calendar for its time; the page's date once it closes", async () => {
    // a page that takes no date-time after its limit: a later one is its limit
    const limit = "2026-12-10T11:00:00.000Z";                            // ۱۴۰۵/۰۹/۱۹ ۱۴:۳۰
    const commits: Array<string | null> = [];
    function Host() {
      const [v, setV] = useState<string | null>("2026-12-03T11:00:00.000Z");
      return <JalaliDateInput value={v} onChange={(x) => setV(x && x > limit ? limit : x)} onCommit={(x) => commits.push(x)} withTime />;
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input")!;
    await act(async () => { input().focus(); });
    await type(input(), "1405/09/14 10:00");
    await press(input(), "Enter");                                       // done with it: a commit, the calendar open
    expect(commits).toEqual(["2026-12-05T06:30:00.000Z"]);
    await press(input(), "ArrowDown");
    await waitFor(() => !!document.activeElement?.classList.contains("rmdp-day"), "focus on a day");
    await act(async () => { dayOf(25).focus(); });
    await press(dayOf(25), "Enter");                                     // choosing again, its time next
    await settle();
    expect(calendar()).not.toBeNull();
    expect(calendar()!.contains(document.activeElement), "focus still in the calendar").toBe(true);
    await escape(document.activeElement!);
    expect(calendar()).toBeNull();
    expect(input().value).toBe(faDigits("1405/09/19 14:30"));            // the page's date
    expect(document.activeElement).toBe(input());
    expect(commits).toEqual(["2026-12-05T06:30:00.000Z"]);            // the page's own date is not one the person chose
  });
});

// ---- round 7: a refusal answered late, once the person has chosen another date (the next one typed while the save of
// the one before was on its way): that date stays theirs — not written over by the page's date, and sent once they are
// done with it; the date refused, chosen again, is sent again; text the field refuses gives back the page's date, not
// the date refused. It was written over, and the next Enter sent nothing: the second date was lost.
describe("JalaliDateInput with onCommit alone, a refusal answered late", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  const A = "2026-12-11";                                            // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard
  const B = "2027-01-15";                                            // ۱۴۰۵/۱۰/۲۵, typed while A's save is on its way
  /** A page that saves each date chosen, the answer held until the test gives it: kept (true) or refused (false). */
  async function open() {
    const commits: Array<string | null> = [];
    const answers: Array<(ok: boolean) => void> = [];
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      return (
        <>
          <JalaliDateInput value={v} onCommit={(x) => {
            commits.push(x);
            return new Promise<boolean>((done) => answers.push((ok) => { if (ok) setV(x); done(ok); }));
          }} />
          <span id="page">{v}</span>
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const page = () => div.querySelector("#page")!.textContent;
    const answer = async (i: number, ok: boolean) => { await act(async () => { answers[i](ok); }); await settle(); };
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
    // A: half a date, then a day picked with the keyboard — committed, its save on its way; focus back in the input
    await act(async () => { input().focus(); });
    await type(input(), "1405/1");
    await press(input(), "ArrowDown");
    await act(async () => { dayOf(20).focus(); });
    await press(dayOf(20), "Enter");
    await settle();
    expect(commits).toEqual([A]);
    expect(document.activeElement).toBe(input());
    return { input, page, commits, answers, answer, tab };
  }
  /** B typed over A (all of it selected) while A's save is on its way, then A refused: once they stopped typing, or in a keystroke. */
  async function typeBThenRefuseA(f: Awaited<ReturnType<typeof open>>, when: "after a pause" | "in a keystroke") {
    if (when === "after a pause") {
      await type(f.input(), "1405/10/25");
      await pause(800);                                              // the picker's pause over: it shows a date it is given
      await f.answer(0, false);
    } else {
      await type(f.input(), "1405/10/2");
      await act(async () => { keystroke(f.input(), "1405/10/25"); f.answers[0](false); });
      await settle();
    }
    expect(f.input().value, "the date typed, not the page's written over it").toBe(faDigits("1405/10/25"));
    expect(document.activeElement).toBe(f.input());
    await pause(900);
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    expect(f.page()).toBe(saved);
  }

  for (const when of ["after a pause", "in a keystroke"] as const)
    for (const done of ["Enter", "Tab"] as const)
      it(`keeps the date typed while the save before was on its way, refused ${when}; ${done} sends it`, async () => {
        const f = await open();
        await typeBThenRefuseA(f, when);
        if (done === "Enter") await press(f.input(), "Enter");
        else await f.tab();
        await settle();
        expect(f.commits).toEqual([A, B]);
        await f.answer(1, true);
        expect(f.page()).toBe(B);
        expect(f.input().value).toBe(faDigits("1405/10/25"));
        if (done === "Enter") await f.tab();                          // leaving sends nothing more
        expect(f.commits).toEqual([A, B]);
      });

  it("sends the date refused again when it is chosen again after the refusal", async () => {
    const f = await open();
    await typeBThenRefuseA(f, "after a pause");
    await type(f.input(), "1405/09/20");                              // A again
    await press(f.input(), "Enter");
    await settle();
    expect(f.commits).toEqual([A, A]);
    await f.answer(1, true);
    expect(f.page()).toBe(A);
    expect(f.input().value).toBe(faDigits("1405/09/20"));
  });

  it("gives back the page's date, not the date refused, for text the field refuses typed after the refusal", async () => {
    const f = await open();
    await typeBThenRefuseA(f, "after a pause");
    await type(f.input(), "1405/12/30");                              // Esfand 1405 has 29 days
    await f.tab();
    expect(f.commits).toEqual([A]);                                   // nothing sent
    expect(f.input().value).toBe(faDigits("1405/09/12"));             // the page's date, not ۱۴۰۵/۰۹/۲۰
    expect(f.page()).toBe(saved);
  });

  it("still shows the page's date at once when the date refused is the one in the field, and sends the next", async () => {
    const f = await open();
    await f.answer(0, false);                                         // nothing typed since: the page's date at once
    expect(f.input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(f.input());
    await type(f.input(), "1405/10/25");
    await press(f.input(), "Enter");
    await settle();
    expect(f.commits).toEqual([A, B]);
  });
});

// ---- round 8: a commit the page answers once the person has chosen another date. With onCommit alone, the page's value
// becoming the date committed late (a save taken and read back while the next date was typed) is the answer to that
// commit, not a value of the page's own: the date chosen since stays the person's and is sent once they are done with
// it — the date read back was written over it, and the next Enter or Tab sent nothing. A value the page sets itself still
// replaces the date being typed. With onChange too, a commit refused late, the page keeping the date typed since (as
// onChange gave it), leaves that date to be sent — the person began again with it, and Enter or Tab sent nothing; a date
// refused and kept, nothing chosen since, is not sent again.
describe("JalaliDateInput, a commit answered once the person has chosen another date", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  const A = "2026-12-11";                                            // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard
  const B = "2027-01-15";                                            // ۱۴۰۵/۱۰/۲۵, typed while A's answer is on its way
  /** Lets what the promises settled so far do run, within the caller's act: no timer runs meanwhile. */
  const microtasks = async () => { for (let i = 0; i < 10; i++) await Promise.resolve(); };
  /**
   * A page that saves each date chosen, the answers held until the test gives them (true: taken, false: refused); it
   * keeps the value itself as onChange gives it ("onChange too", "a form": a Form.Item gives onChange) and puts nothing
   * back as it refuses, or leaves the date being chosen to the field (onCommit alone). A — half a date, then a day picked
   * with the keyboard — is committed, its answer on its way, focus back in the input.
   */
  async function open(mode: "onCommit alone" | "onChange too" | "a form") {
    const commits: Array<string | null> = [];
    const answers: Array<(ok: boolean) => void> = [];
    let set = (_: string | null) => {};
    let form: FormInstance | undefined;
    const onCommit = (x: string | null) => {
      commits.push(x);
      return new Promise<boolean>((done) => answers.push(done));
    };
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      set = setV;
      return (
        <>
          {mode === "onCommit alone" ? <JalaliDateInput value={v} onCommit={onCommit} /> : <JalaliDateInput value={v} onChange={setV} onCommit={onCommit} />}
          <span id="page">{v}</span>
          <Input id="next" />
        </>
      );
    }
    function InForm() {
      const [f] = Form.useForm();
      form = f;
      return (
        <Form form={f} initialValues={{ d: saved }}>
          <Form.Item name="d" label="تاریخ"><JalaliDateInput onCommit={onCommit} /></Form.Item>
          <Input id="next" />
        </Form>
      );
    }
    const div = await render(mode === "a form" ? <InForm /> : <Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const page = () => (form ? form.getFieldValue("d") : div.querySelector("#page")!.textContent);
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
    await act(async () => { input().focus(); });
    await type(input(), "1405/1");
    await press(input(), "ArrowDown");
    await act(async () => { dayOf(20).focus(); });
    await press(dayOf(20), "Enter");
    await settle();
    expect(commits).toEqual([A]);
    expect(document.activeElement).toBe(input());
    return { input, page, commits, answers, set, tab };
  }

  for (const when of ["after a pause", "in a keystroke"] as const)
    for (const order of ["read back, then answered", "answered, then read back"] as const)
      for (const done of ["Enter", "Tab"] as const)
        it(`onCommit alone: keeps the date typed while the save before was on its way, taken and read back ${when} (${order}); ${done} sends it`, async () => {
          const f = await open("onCommit alone");
          // the page's answer: A saved, and its value read back
          const take = async () => {
            if (order === "read back, then answered") {
              f.set(A);
              f.answers[0](true);
            } else {
              f.answers[0](true);
              await microtasks();
              f.set(A);
            }
          };
          if (when === "after a pause") {
            await type(f.input(), "1405/10/25");                      // B over A (the input's text replaced)
            await pause(800);                                          // the picker's pause over: it shows a date it is given
            await act(take);
          } else {
            await type(f.input(), "1405/10/2");
            await act(async () => { keystroke(f.input(), "1405/10/25"); await take(); });
          }
          await settle();
          expect(f.page()).toBe(A);                                    // the page holds the date it saved
          expect(f.input().value, "the date typed, not the one read back written over it").toBe(faDigits("1405/10/25"));
          expect(document.activeElement).toBe(f.input());
          await pause(900);
          expect(f.input().value).toBe(faDigits("1405/10/25"));
          if (done === "Enter") await press(f.input(), "Enter");
          else await f.tab();
          await settle();
          expect(f.commits).toEqual([A, B]);
          await act(async () => { f.answers[1](true); f.set(B); });   // B saved and read back
          await settle();
          expect(f.page()).toBe(B);
          expect(f.input().value).toBe(faDigits("1405/10/25"));
          if (done === "Enter") await f.tab();                        // leaving sends nothing more
          expect(f.commits).toEqual([A, B]);
        });

  it("onCommit alone: a date the page sets itself still replaces the date being typed; a late answer read back after it is shown", async () => {
    const f = await open("onCommit alone");
    await type(f.input(), "1405/10/25");
    await pause(800);
    await act(async () => { f.set("2027-03-01"); });                 // another control's date, none the field sent
    await settle();
    expect(f.input().value).toBe(faDigits("1405/12/10"));
    // A saved and read back after it: the page's last word, over a date that was the page's own
    await act(async () => { f.answers[0](true); f.set(A); });
    await settle();
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await pause(900);
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await press(f.input(), "Enter");
    await f.tab();
    expect(f.commits).toEqual([A]);
  });

  it("onCommit alone: once the date chosen since is refused, the page's date it gave back is not the person's; a late answer read back is shown", async () => {
    const f = await open("onCommit alone");
    await type(f.input(), "1405/10/25");
    await press(f.input(), "Enter");                                   // B committed too, sent once A is answered
    await settle();
    await act(async () => { f.answers[0](true); });                   // A saved, not read back yet
    await settle();
    expect(f.commits).toEqual([A, B]);
    await act(async () => { f.answers[1](false); });                  // B refused: the page's date back in the field
    await settle();
    expect(f.input().value).toBe(faDigits("1405/09/12"));
    await act(async () => { f.set(A); });                             // A read back
    await settle();
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await pause(900);
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await f.tab();
    expect(f.commits).toEqual([A, B]);
  });

  it("onCommit alone: once a later commit is read back, the dates committed before it are answered: one the page sets is its own", async () => {
    const f = await open("onCommit alone");
    await type(f.input(), "1405/10/25");
    await press(f.input(), "Enter");                                   // B committed too, sent once A is answered
    await settle();
    await act(async () => { f.answers[0](true); });                   // A saved, not read back
    await settle();
    expect(f.commits).toEqual([A, B]);
    await act(async () => { f.answers[1](true); f.set(B); });         // B saved and read back (not A)
    await settle();
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    await type(f.input(), "1405/11/05");                               // the next date being typed
    await pause(800);
    await act(async () => { f.set(A); });                              // the page sets A itself
    await settle();
    expect(f.input().value).toBe(faDigits("1405/09/20"));
  });

  for (const mode of ["onChange too", "a form"] as const)
    for (const done of ["Enter", "Tab"] as const)
      it(`${mode}: sends the date typed while the commit before was on its way, refused late, the page keeping its value; ${done}`, async () => {
        const f = await open(mode);
        await type(f.input(), "1405/10/25");
        await pause(800);
        expect(f.page()).toBe(B);                                      // onChange gave it the page
        await act(async () => { f.answers[0](false); });               // A refused; the page puts nothing back
        await settle();
        expect(f.input().value).toBe(faDigits("1405/10/25"));
        expect(document.activeElement).toBe(f.input());
        if (done === "Enter") await press(f.input(), "Enter");
        else await f.tab();
        await settle();
        expect(f.commits).toEqual([A, B]);
      });

  it("onChange too: a date refused late and kept, nothing chosen since, is not sent again as the person leaves", async () => {
    const f = await open("onChange too");
    await act(async () => { f.answers[0](false); });
    await settle();
    expect(f.page()).toBe(A);                                          // the page keeps it
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await press(f.input(), "Enter");
    await f.tab();
    await act(async () => { f.input().focus(); });
    await f.tab();
    expect(f.commits).toEqual([A]);
  });

  it("onChange too: after another date, the date refused late, chosen again, is sent again", async () => {
    const f = await open("onChange too");
    await type(f.input(), "1405/10/25");
    await act(async () => { f.answers[0](false); });
    await settle();
    await type(f.input(), "1405/09/20");                               // A again
    await press(f.input(), "Enter");
    await settle();
    expect(f.commits).toEqual([A, A]);
  });

  it("onChange too: after another date, text the field refuses gives back the date before the one refused late", async () => {
    const f = await open("onChange too");
    await type(f.input(), "1405/10/25");
    await act(async () => { f.answers[0](false); });
    await settle();
    await type(f.input(), "1405/12/30");                               // Esfand 1405 has 29 days
    await f.tab();
    expect(f.commits).toEqual([A]);                                    // nothing sent
    expect(f.input().value).toBe(faDigits("1405/09/12"));             // not ۱۴۰۵/۰۹/۲۰ refused, nor ۱۴۰۵/۱۰/۲۵ never sent
    expect(f.page()).toBe(saved);
  });
});

// ---- round 9: one commit on its way at a time. A date chosen while the page's answer to the commit before is on its way
// (a save) waits for that answer, and of the dates chosen meanwhile only the newest is sent — none that the page holds by
// then, nor the date on its way chosen again: each went at once, and the page could take them in another order than they
// were chosen (the field showing the last, the page keeping an earlier one). A refusal answered late leaves the field to
// begin again with the newest date the page did not refuse: with onChange too, a date chosen while the first was on its
// way and refused after it gave back the first, refused too, which was then not sent when chosen again. With onCommit
// alone, what the person typed since the commit stays as the refusal comes, half a date too (it was written over with the
// page's date once the picker's pause was over); only what they begin again from changes.
describe("JalaliDateInput, one commit on its way at a time", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  const A = "2026-12-11";                                            // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard
  const B = "2027-01-15";                                            // ۱۴۰۵/۱۰/۲۵
  const C = "2027-01-25";                                            // ۱۴۰۵/۱۱/۰۵
  type Mode = "onCommit alone" | "onChange too" | "a form";
  /**
   * A page that saves each date chosen, the answers held until the test gives them (true: taken, false: refused, an
   * error: the save failed); with onCommit alone it reads back the date it took as it answers (`readBack` false: later,
   * when the test sets it), with onChange too (a Form.Item gives onChange) it keeps the value as onChange gives it and
   * puts nothing back as it refuses. `sync`: a filter's onCommit, which takes each date at once and gives no answer. A —
   * half a date, then a day picked with the keyboard — is committed, focus back in the input.
   */
  async function open(mode: Mode, { sync = false, readBack = true } = {}) {
    const commits: Array<string | null> = [];
    const changes: Array<string | null> = [];
    const answers: Array<(ok: boolean | Error) => void> = [];
    let form: FormInstance | undefined;
    let hide = () => {};
    let setPage = (_: string | null) => {};
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      const [here, setHere] = useState(true);
      hide = () => setHere(false);
      setPage = setV;
      const onCommit = (x: string | null) => {
        commits.push(x);
        if (sync) return void setV(x);
        return new Promise<boolean>((done, fail) => answers.push((ok) => {
          if (ok instanceof Error) return fail(ok);
          if (ok && readBack && mode === "onCommit alone") setV(x);
          done(ok);
        }));
      };
      return (
        <>
          {here && (mode === "onCommit alone"
            ? <JalaliDateInput value={v} onCommit={onCommit} />
            : <JalaliDateInput value={v} onChange={(x) => { changes.push(x); setV(x); }} onCommit={onCommit} />)}
          <span id="page">{v}</span>
          <Input id="next" />
        </>
      );
    }
    function InForm() {
      const [f] = Form.useForm();
      form = f;
      const onCommit = (x: string | null) => {
        commits.push(x);
        return new Promise<boolean>((done, fail) => answers.push((ok) => (ok instanceof Error ? fail(ok) : done(ok))));
      };
      return (
        <Form form={f} initialValues={{ d: saved }} onValuesChange={(c) => changes.push(c.d)}>
          <Form.Item name="d" label="تاریخ"><JalaliDateInput onCommit={onCommit} /></Form.Item>
          <Input id="next" />
        </Form>
      );
    }
    const div = await render(mode === "a form" ? <InForm /> : <Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const page = () => (form ? form.getFieldValue("d") : div.querySelector("#page")!.textContent);
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
    /** The <i>th commit answered, once it has been sent. */
    const answer = async (i: number, ok: boolean | Error) => {
      await waitFor(() => answers.length > i, `commit ${i + 1} sent`);
      await act(async () => { answers[i](ok); });
      await settle();
    };
    /** A date typed (all of the input's text replaced) and Enter. */
    const enter = async (text: string) => {
      await type(input(), text);
      await press(input(), "Enter");
      await settle();
    };
    await act(async () => { input().focus(); });
    await type(input(), "1405/1");
    await press(input(), "ArrowDown");
    await act(async () => { dayOf(20).focus(); });
    await press(dayOf(20), "Enter");
    await settle();
    expect(commits).toEqual([A]);
    expect(document.activeElement).toBe(input());
    /** A value the page sets itself (another control's). */
    const set = async (x: string | null) => {
      await act(async () => { if (form) form.setFieldsValue({ d: x }); else setPage(x); });
      await settle();
    };
    return { input, page, commits, changes, answers, answer, enter, tab, set, hide: () => act(async () => { hide(); }) };
  }

  for (const mode of ["onCommit alone", "onChange too", "a form"] as const)
    for (const first of ["taken", "refused"] as const)
      it(`${mode}: dates chosen while the commit before is on its way wait for its answer (${first}); only the newest is sent`, async () => {
        const f = await open(mode);
        await f.enter("1405/10/25");                                     // B
        expect(f.commits, "B waits for A's answer").toEqual([A]);
        await f.enter("1405/11/05");                                     // C, the newest
        expect(f.commits).toEqual([A]);
        await f.answer(0, first === "taken");
        expect(f.commits, "only the newest, once A is answered").toEqual([A, C]);
        expect(f.input().value).toBe(faDigits("1405/11/05"));
        expect(document.activeElement).toBe(f.input());
        await f.answer(1, true);
        if (mode === "onCommit alone") expect(f.page()).toBe(C);
        expect(f.input().value).toBe(faDigits("1405/11/05"));
        await f.tab();                                                   // leaving sends nothing more
        expect(f.commits).toEqual([A, C]);
      });

  it("onCommit alone: the date on its way, chosen again meanwhile, is not sent twice: its answer is that date's", async () => {
    const f = await open("onCommit alone");
    await f.enter("1405/10/25");                                         // B
    await f.enter("1405/09/20");                                         // A again
    await f.answer(0, true);
    expect(f.commits).toEqual([A]);
    expect(f.page()).toBe(A);
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    await f.tab();
    expect(f.commits).toEqual([A]);

    const g = await open("onCommit alone");
    await g.enter("1405/10/25");
    await g.enter("1405/09/20");
    await g.answer(0, false);                                            // refused: the page's date at once, as for A
    expect(g.commits).toEqual([A]);
    expect(g.input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(g.input());
    await g.enter("1405/09/20");                                         // chosen again once refused: sent again
    expect(g.commits).toEqual([A, A]);
  });

  it("onCommit alone: a date chosen while the commit before is on its way that the page holds once it answers is not sent", async () => {
    const f = await open("onCommit alone");
    await f.enter("1405/09/12");                                         // the saved date again
    expect(f.commits).toEqual([A]);
    await f.answer(0, false);                                            // the page keeps it: nothing to send
    expect(f.commits).toEqual([A]);
    expect(f.input().value).toBe(faDigits("1405/09/12"));
    await f.tab();
    expect(f.commits).toEqual([A]);

    const g = await open("onCommit alone");
    await g.enter("1405/09/12");
    await g.answer(0, true);                                             // the page took A: the saved date is sent
    expect(g.commits).toEqual([A, saved]);
  });

  it("onCommit alone: a date waiting as the field goes away is still sent once the commit before is answered", async () => {
    const f = await open("onCommit alone");
    await f.enter("1405/10/25");
    expect(f.commits).toEqual([A]);
    await f.hide();
    await f.answer(0, true);
    expect(f.commits).toEqual([A, B]);
  });

  for (const mode of ["onCommit alone", "onChange too"] as const)
    for (const first of ["taken", "refused"] as const)
      it(`${mode}: a date waiting, then text the field refuses and Tab: the date waiting is shown and still sent once the commit before is ${first}`, async () => {
        const f = await open(mode);
        await f.enter("1405/10/25");                                     // B, waiting
        await type(f.input(), "1405/12/30");                             // the picker takes ۱۴۰۵/۱۲/۰۳ on the way
        await f.tab();
        expect(f.input().value).toBe(faDigits("1405/10/25"));
        expect(f.commits).toEqual([A]);
        await f.answer(0, first === "taken");
        expect(f.commits).toEqual([A, B]);
      });

  // V10-1. A date waiting went to the page's onCommit as the page rendered it by the time it was sent: a page that shows
  // another record in the same field meanwhile (a list of the next group's members, the person's row kept) had it saved
  // to that record, and the record it was chosen for never got it. It goes to the onCommit the page gave as it was chosen,
  // as a date sent at once does.
  for (const mode of ["onCommit alone", "onChange too"] as const)
    for (const first of ["taken", "refused"] as const)
      it(`${mode}: a date waiting goes to the onCommit the page gave as it was chosen, though the page shows another record in the field by then (${first})`, async () => {
        const other = "2027-03-01";                                      // ۱۴۰۵/۱۲/۱۰, the second record's
        const sent: Array<[string, string | null]> = [];
        const answers: Array<(ok: boolean) => void> = [];
        let values: Record<string, string | null> = {};
        let show = (_: string) => {};
        function Host() {
          const [record, setRecord] = useState("r1");
          const [all, setAll] = useState<Record<string, string | null>>({ r1: saved, r2: other });
          values = all;
          show = setRecord;
          const keep = (x: string | null) => setAll((v) => ({ ...v, [record]: x }));
          const onCommit = (x: string | null) => {
            sent.push([record, x]);
            return new Promise<boolean>((done) => answers.push((ok) => { if (ok && mode === "onCommit alone") keep(x); done(ok); }));
          };
          return (
            <>
              {mode === "onCommit alone"
                ? <JalaliDateInput value={all[record]} onCommit={onCommit} />
                : <JalaliDateInput value={all[record]} onChange={keep} onCommit={onCommit} />}
              <Input id="next" />
            </>
          );
        }
        const div = await render(<Host />);
        const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
        await act(async () => { input().focus(); });
        await type(input(), "1405/1");
        await press(input(), "ArrowDown");
        await act(async () => { dayOf(20).focus(); });
        await press(dayOf(20), "Enter");
        await settle();
        await type(input(), "1405/10/25");                               // B, waiting for A's answer
        await press(input(), "Enter");
        await settle();
        expect(sent).toEqual([["r1", A]]);
        await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
        await settle();
        await act(async () => { show("r2"); });                          // the same field, the second record's now
        await settle();
        expect(input().value).toBe(faDigits("1405/12/10"));
        await act(async () => { answers[0](first === "taken"); });
        await settle();
        expect(sent, "B saved to the record it was chosen for").toEqual([["r1", A], ["r1", B]]);
        await act(async () => { answers[1](true); });
        await settle();
        expect(values.r1).toBe(B);
        expect(values.r2, "the second record untouched").toBe(other);
        expect(input().value).toBe(faDigits("1405/12/10"));
      });

  for (const mode of ["onCommit alone", "onChange too"] as const)
    it(`${mode}: each date goes to the onCommit the page gave as it was chosen, not to the first one nor to one rendered after it`, async () => {
      const sent: Array<[number, string | null]> = [];
      const answers: Array<(ok: boolean) => void> = [];
      let next = () => {};
      function Host() {
        const [v, setV] = useState<string | null>(saved);
        const [round, setRound] = useState(1);
        next = () => setRound((r) => r + 1);
        const onCommit = (x: string | null) => {
          sent.push([round, x]);
          return new Promise<boolean>((done) => answers.push(done));
        };
        return (
          <>
            {mode === "onCommit alone" ? <JalaliDateInput value={v} onCommit={onCommit} /> : <JalaliDateInput value={v} onChange={setV} onCommit={onCommit} />}
            <Input id="next" />
          </>
        );
      }
      const div = await render(<Host />);
      const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
      await act(async () => { input().focus(); });
      await type(input(), "1405/1");
      await press(input(), "ArrowDown");
      await act(async () => { dayOf(20).focus(); });
      await press(dayOf(20), "Enter");
      await settle();
      await act(async () => { next(); });                                // the page renders a new onCommit
      await type(input(), "1405/10/25");                                 // B, chosen with it, waiting for A's answer
      await press(input(), "Enter");
      await settle();
      await act(async () => { next(); });                                // and another once B is chosen
      await act(async () => { answers[0](true); });
      await settle();
      expect(sent).toEqual([[1, A], [2, B]]);
    });

  // V10-2. A commit whose answer fails (a save that throws, not a refusal) still lets the date waiting go.
  for (const mode of ["onCommit alone", "onChange too"] as const)
    it(`${mode}: a date waiting is sent once the commit before fails, and the failure is not swallowed`, async () => {
      const f = await open(mode);
      await f.enter("1405/10/25");                                       // B, waiting for A's answer
      const failure = new Error("network");
      const surfaced: unknown[] = [];
      const seen = (e: unknown) => { surfaced.push(e); };
      // a listener of the test's own: vitest leaves the rejection to it instead of failing the run
      process.on("unhandledRejection", seen);
      try {
        await f.answer(0, failure);
        await waitFor(() => surfaced.length > 0, "the failure surfaced");
      } finally {
        process.off("unhandledRejection", seen);
      }
      expect(surfaced).toEqual([failure]);
      expect(f.commits, "B sent once A's save failed").toEqual([A, B]);
      expect(f.input().value).toBe(faDigits("1405/10/25"));
      await f.answer(1, true);
      await f.enter("1405/11/05");                                       // and the next goes at once again
      expect(f.commits).toEqual([A, B, C]);
    });

  // V10-2. A page that answers a commit before it reads the date back: once a later commit is refused, the person begins
  // again with the date the page took, not the page's value from before it.
  it("onCommit alone: a page that answers before it reads back: A taken, B refused over half a date, A read back: refused text gives back A", async () => {
    const f = await open("onCommit alone", { readBack: false });
    await f.enter("1405/10/25");                                         // B, waiting for A's answer
    await f.answer(0, true);                                             // A taken, the page's value still the saved date
    expect(f.commits).toEqual([A, B]);
    expect(f.page()).toBe(saved);
    await type(f.input(), "1405/11");                                    // half of the next date
    await pause(800);
    await f.answer(1, false);                                            // B refused
    expect(f.input().value).toBe(faDigits("1405/11"));
    await f.set(A);                                                      // A read back, late
    expect(f.input().value).toBe(faDigits("1405/11"));
    await f.tab();                                                       // the half refused: the date to begin with again
    expect(f.page()).toBe(A);
    expect(f.input().value, "the page's date, not the one before it").toBe(faDigits("1405/09/20"));
    expect(f.commits).toEqual([A, B]);
  });

  it("onCommit alone: a date typed after the next one was chosen stays as that one is read back late; Enter sends it", async () => {
    const f = await open("onCommit alone");
    await f.enter("1405/10/25");                                         // B, waiting for A's answer
    await type(f.input(), "1405/11/05");                                 // C, not committed
    await pause(800);
    await f.answer(0, true);                                             // A taken and read back: B sent
    expect(f.commits).toEqual([A, B]);
    await f.answer(1, true);                                             // B taken and read back, after C was typed
    expect(f.page()).toBe(B);
    expect(f.input().value).toBe(faDigits("1405/11/05"));
    await press(f.input(), "Enter");
    await settle();
    expect(f.commits).toEqual([A, B, C]);
  });

  it("onCommit alone: a date refused late, which the page then sets itself, is the page's own value: shown over the date typed", async () => {
    const f = await open("onCommit alone");
    await type(f.input(), "1405/10/25");                                 // B, not committed
    await pause(800);
    await f.answer(0, false);
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    await f.set(A);                                                      // another control sets A
    expect(f.input().value).toBe(faDigits("1405/09/20"));
  });

  for (const mode of ["onChange too", "a form"] as const)
    it(`${mode}: a date the page sets while a commit is on its way is what text the field refuses gives back once the next is refused`, async () => {
      const f = await open(mode);
      await f.set("2027-03-01");                                         // ۱۴۰۵/۱۲/۱۰, the page's own
      await f.enter("1405/10/25");                                       // B, waiting
      await type(f.input(), "1405/11/05");                               // C typed
      await pause(800);
      await f.answer(0, false);
      await f.answer(1, false);
      expect(f.commits).toEqual([A, B]);
      await type(f.input(), "1405/12/30");
      await f.tab();
      expect(f.input().value).toBe(faDigits("1405/12/10"));
      expect(f.page()).toBe("2027-03-01");
    });

  it("a filter's onCommit, which gives no answer, still has each date chosen at once", async () => {
    const f = await open("onCommit alone", { sync: true });
    await f.enter("1405/10/25");
    await f.enter("1405/11/05");
    expect(f.commits).toEqual([A, B, C]);
    expect(f.page()).toBe(C);
  });

  // V9-1. B is chosen while A's answer is on its way, and C typed while B's is: B goes once A is answered, so B's answer
  // cannot come before A's — the order in which B's refusal came first no longer arises; the orders the answers can come
  // in are these.
  /** A committed, B committed (waiting for A's answer), C typed; A then B answered late, as given. */
  async function twoAnswered(mode: Mode, a: boolean, b: boolean) {
    const f = await open(mode);
    await f.enter("1405/10/25");                                         // B
    await type(f.input(), "1405/11/05");                                 // C, not committed
    await pause(800);                                                    // the picker's pause over
    await f.answer(0, a);
    await f.answer(1, b);
    expect(f.commits).toEqual([A, B]);
    expect(f.input().value, "the date typed, not a date answered written over it").toBe(faDigits("1405/11/05"));
    expect(document.activeElement).toBe(f.input());
    if (mode !== "onCommit alone") expect(f.page()).toBe(C);            // onChange gave it the page
    return f;
  }

  for (const mode of ["onChange too", "a form"] as const) {
    it(`${mode}: A and B refused late in order while C is typed: A chosen again is sent again`, async () => {
      const f = await twoAnswered(mode, false, false);
      await f.enter("1405/09/20");                                       // A again
      expect(f.commits).toEqual([A, B, A]);
    });

    it(`${mode}: A and B refused late in order while C is typed: text the field refuses gives back the saved date`, async () => {
      const f = await twoAnswered(mode, false, false);
      await type(f.input(), "1405/12/30");                               // Esfand 1405 has 29 days
      await f.tab();
      expect(f.commits).toEqual([A, B]);                                 // nothing sent
      expect(f.input().value).toBe(faDigits("1405/09/12"));              // not ۱۴۰۵/۰۹/۲۰, refused too
      expect(f.page()).toBe(saved);
      expect(f.changes.at(-1)).toBe(saved);                              // onChange gave it back
    });

    it(`${mode}: A taken and B refused late while C is typed: text the field refuses gives back A`, async () => {
      const f = await twoAnswered(mode, true, false);
      await type(f.input(), "1405/12/30");
      await f.tab();
      expect(f.commits).toEqual([A, B]);
      expect(f.input().value).toBe(faDigits("1405/09/20"));
      expect(f.page()).toBe(A);
    });

    it(`${mode}: A refused and B taken late while C is typed: Enter sends C; A chosen again after it is sent too`, async () => {
      const f = await twoAnswered(mode, false, true);
      await press(f.input(), "Enter");
      await settle();
      expect(f.commits).toEqual([A, B, C]);
      await f.answer(2, true);
      await f.enter("1405/09/20");
      expect(f.commits).toEqual([A, B, C, A]);
    });
  }

  it("onCommit alone: A and B refused late in order while C is typed: C stays; A chosen again is sent, refused text gives back the saved date", async () => {
    const f = await twoAnswered("onCommit alone", false, false);
    expect(f.page()).toBe(saved);
    await f.enter("1405/09/20");
    expect(f.commits).toEqual([A, B, A]);
    const g = await twoAnswered("onCommit alone", false, false);
    await type(g.input(), "1405/12/30");
    await g.tab();
    expect(g.commits).toEqual([A, B]);
    expect(g.input().value).toBe(faDigits("1405/09/12"));
  });

  // H1. Half a date typed as the commit before is refused late: the draft still held the date refused, and the page's
  // date put back in its place was written over the text once the picker's pause was over.
  /** A committed, half a date typed, the picker's pause over, then A answered late. */
  async function halfThenAnswered(ok: boolean) {
    const f = await open("onCommit alone");
    await type(f.input(), "1405/1");
    await pause(800);
    await f.answer(0, ok);
    expect(f.input().value, "half a date, not the page's date written over it").toBe(faDigits("1405/1"));
    expect(document.activeElement).toBe(f.input());
    await pause(900);
    expect(f.input().value).toBe(faDigits("1405/1"));
    expect(f.page()).toBe(ok ? A : saved);
    return f;
  }

  it("onCommit alone: half a date typed as the commit before is refused late stays; completed, Enter sends it", async () => {
    const f = await halfThenAnswered(false);
    await f.enter("1405/10/25");
    expect(f.commits).toEqual([A, B]);
    await f.answer(1, true);
    expect(f.page()).toBe(B);
    expect(f.input().value).toBe(faDigits("1405/10/25"));
  });

  it("onCommit alone: half a date typed as the commit before is refused late stays; refused text or Escape then gives back the page's date", async () => {
    const f = await halfThenAnswered(false);
    await type(f.input(), "1405/12/30");
    await f.tab();
    expect(f.commits).toEqual([A]);
    expect(f.input().value).toBe(faDigits("1405/09/12"));

    const g = await halfThenAnswered(false);
    await act(async () => { g.input().click(); });                     // the calendar open again
    expect(calendar()).not.toBeNull();
    await escape(g.input());
    expect(g.input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(g.input());
    expect(g.commits).toEqual([A]);
  });

  it("onCommit alone: half a date typed as the commit before is taken and read back late stays; completed, Enter sends it", async () => {
    const f = await halfThenAnswered(true);
    await f.enter("1405/10/25");
    expect(f.commits).toEqual([A, B]);
  });
});

// ---- round 8: a record's dates, one on its way at a time, in whatever field they are chosen
// V11-1. A page shows a record in a new field as it shows it again (a tab or a drawer opened again, a list searched or
// paged). The date waiting in the field gone was sent once the commit before it was answered, after a newer date chosen
// in the new field meanwhile (which went at once), and the record kept the older date. V11-2. With nothing waiting, a
// date chosen in the new field went at once, beside the commit on its way: the record kept whichever the server applied
// last. Given the record's key, its dates go one at a time in the order they were chosen, whatever field they are chosen
// in; a field shown for the record meanwhile shows the newest date chosen for it and is told of the answers.
describe("JalaliDateInput, a record's commits one at a time in whatever field they are chosen", () => {
  const saved = "2026-12-03";                                        // ۱۴۰۵/۰۹/۱۲
  const A = "2026-12-11";                                            // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard
  const B = "2027-01-15";                                            // ۱۴۰۵/۱۰/۲۵
  const C = "2027-01-25";                                            // ۱۴۰۵/۱۱/۰۵
  let serial = 0;
  type Mode = "onCommit alone" | "onChange too";
  /**
   * A page that shows one record's date, in a new field each time it shows it again (`again`: as a tab or a drawer
   * opened again does), given the record's key (`keyed` false: not). Its commits are held until the test answers them
   * (true: taken — read back, with onCommit alone, unless `readBack` is false — false: refused, an error: the save
   * failed); `sync`: a filter's, which takes each date at once. `next` has the page render a new onCommit (its state
   * changed): `rounds` says which one each date went to; `set` sets the page's value itself (another control's). A —
   * half a date, then a day picked with the keyboard — is committed in the first field.
   */
  async function open(mode: Mode, { keyed = true, sync = false, strict = false, readBack = true } = {}) {
    const record = keyed ? `g1/u${++serial}` : undefined;
    const commits: Array<string | null> = [];
    const rounds: number[] = [];
    const answers: Array<(ok: boolean | Error) => void> = [];
    const controls = { again: () => {}, hide: () => {}, next: () => {}, set: (_: string | null) => {} };
    function Host() {
      const [v, setV] = useState<string | null>(saved);
      const [shown, setShown] = useState(1);
      const [here, setHere] = useState(true);
      const [round, setRound] = useState(1);
      controls.again = () => { setShown((n) => n + 1); setHere(true); };
      controls.hide = () => setHere(false);
      controls.next = () => setRound((r) => r + 1);
      controls.set = setV;
      const onCommit = (x: string | null) => {
        commits.push(x);
        rounds.push(round);
        if (sync) return void setV(x);
        return new Promise<boolean>((done, fail) => answers.push((ok) => {
          if (ok instanceof Error) return fail(ok);
          if (ok && readBack && mode === "onCommit alone") setV(x);
          done(ok);
        }));
      };
      return (
        <>
          {here && (mode === "onCommit alone"
            ? <JalaliDateInput key={shown} record={record} value={v} onCommit={onCommit} />
            : <JalaliDateInput key={shown} record={record} value={v} onChange={setV} onCommit={onCommit} />)}
          <span id="page">{v}</span>
          <Input id="next" />
        </>
      );
    }
    const div = await render(strict ? <StrictMode><Host /></StrictMode> : <Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const page = () => div.querySelector("#page")!.textContent || null;
    const tab = async () => { await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); }); await settle(); };
    /** The <i>th commit answered, once it has been sent. */
    const answer = async (i: number, ok: boolean | Error) => {
      await waitFor(() => answers.length > i, `commit ${i + 1} sent`);
      await act(async () => { answers[i](ok); });
      await settle();
    };
    /** A date typed in the field (all of its text replaced) and Enter. */
    const enter = async (text: string) => {
      await act(async () => { input().focus(); });
      await type(input(), text);
      await press(input(), "Enter");
      await settle();
    };
    /** The person leaves the field, and the page shows the record again: a new field. */
    const again = async () => {
      await tab();
      await act(async () => { controls.again(); });
      await settle();
    };
    await act(async () => { input().focus(); });
    await type(input(), "1405/1");
    await press(input(), "ArrowDown");
    await act(async () => { dayOf(20).focus(); });
    await press(dayOf(20), "Enter");
    await settle();
    expect(commits).toEqual([A]);
    return {
      record, input, page, commits, rounds, answer, enter, tab, again,
      hide: () => act(async () => { controls.hide(); }),
      next: () => act(async () => { controls.next(); }),
      set: async (x: string | null) => { await act(async () => { controls.set(x); }); await settle(); },
    };
  }

  for (const first of ["taken", "refused"] as const)
    it(`onCommit alone: A on its way, B waiting, the field shown again shows B; C chosen there takes B's place, sent once A is ${first}`, async () => {
      const f = await open("onCommit alone");
      await f.enter("1405/10/25");                                       // B, waiting for A's answer
      expect(f.commits).toEqual([A]);
      await f.again();                                                   // the record in a new field
      expect.soft(f.input().value, "B, the date the record is to end with").toBe(faDigits("1405/10/25"));
      await f.enter("1405/11/05");                                       // C
      expect.soft(f.commits, "C waits for A's answer").toEqual([A]);
      await f.answer(0, first === "taken");
      expect(f.commits, "C in B's place once A is answered: B never sent").toEqual([A, C]);
      expect(f.input().value).toBe(faDigits("1405/11/05"));
      await f.answer(1, true);
      expect(f.page()).toBe(C);
      expect(f.input().value).toBe(faDigits("1405/11/05"));
      await f.tab();                                                     // leaving sends nothing more
      expect(f.commits).toEqual([A, C]);
      expect(recordsKept().saving, "nothing kept once the record's dates are answered").toEqual([]);
      await f.hide();
      expect(recordsKept(), "nor once no field shows it").toEqual({ saving: [], shown: [] });
    });

  for (const mode of ["onCommit alone", "onChange too"] as const)
    for (const first of ["taken", "refused"] as const)
      it(`${mode}: nothing waiting, A on its way, the field shown again: C chosen there waits for A's answer (${first}), and the record ends with C`, async () => {
        const f = await open(mode);
        await f.again();
        expect.soft(f.input().value, "A, on its way").toBe(faDigits("1405/09/20"));
        await f.enter("1405/11/05");                                     // C
        expect(f.commits, "C waits for A's answer").toEqual([A]);
        await f.answer(0, first === "taken");
        expect(f.commits).toEqual([A, C]);
        await f.answer(1, true);
        expect(f.page()).toBe(C);
        expect(f.input().value).toBe(faDigits("1405/11/05"));
        await f.tab();
        expect(f.commits).toEqual([A, C]);
        expect(recordsKept().saving).toEqual([]);
      });

  it("onCommit alone in StrictMode (as the app renders): B waiting, the field shown again, C chosen there: C sent once A is answered, in B's place", async () => {
    const f = await open("onCommit alone", { strict: true });
    await f.enter("1405/10/25");
    await f.again();
    expect.soft(f.input().value).toBe(faDigits("1405/10/25"));
    await f.enter("1405/11/05");
    expect.soft(f.commits).toEqual([A]);
    await f.answer(0, true);
    expect(f.commits).toEqual([A, C]);
    await f.answer(1, true);
    expect(f.page()).toBe(C);
    expect(f.input().value).toBe(faDigits("1405/11/05"));
    await f.hide();
    expect(recordsKept()).toEqual({ saving: [], shown: [] });
  });

  it("onCommit alone: the field shown again while A is on its way is told of A's refusal: the page's date at once", async () => {
    const f = await open("onCommit alone");
    await f.again();
    expect.soft(f.input().value, "A, on its way").toBe(faDigits("1405/09/20"));
    await f.answer(0, false);
    expect(f.input().value).toBe(faDigits("1405/09/12"));
    expect(f.page()).toBe(saved);
    await f.enter("1405/09/20");                                         // A chosen again once refused: sent again
    expect(f.commits).toEqual([A, A]);
    await f.answer(1, true);
    expect(f.input().value).toBe(faDigits("1405/09/20"));
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: the field shown again keeps showing B, waiting, as A is read back; then what the page holds once B is answered", async () => {
    for (const second of ["taken", "refused"] as const) {
      const f = await open("onCommit alone");
      await f.enter("1405/10/25");                                       // B, waiting for A's answer
      await f.again();
      await f.answer(0, true);                                           // A taken and read back: B sent
      expect(f.page()).toBe(A);
      expect(f.commits).toEqual([A, B]);
      expect(f.input().value, "B, being saved, not A").toBe(faDigits("1405/10/25"));
      await f.answer(1, second === "taken");
      expect(f.page()).toBe(second === "taken" ? B : A);
      expect(f.input().value).toBe(faDigits(second === "taken" ? "1405/10/25" : "1405/09/20"));
      expect(recordsKept().saving).toEqual([]);
    }
  });

  // as round 7's V10-2, in the field shown again: the record's A, taken, is what it holds
  it("onCommit alone: a page that answers before it reads back: A taken, the field shown again, B refused over half a date: refused text gives back A", async () => {
    const f = await open("onCommit alone", { readBack: false });
    await f.enter("1405/10/25");                                         // B, waiting for A's answer
    await f.answer(0, true);                                             // A taken, the page's value still the saved date
    expect(f.commits).toEqual([A, B]);
    await f.again();
    expect(f.input().value, "B, on its way").toBe(faDigits("1405/10/25"));
    await act(async () => { f.input().focus(); });
    await type(f.input(), "1405/11");                                    // half of the next date
    await pause(800);
    await f.answer(1, false);                                            // B refused
    expect(f.input().value).toBe(faDigits("1405/11"));
    await type(f.input(), "1405/12/30");                                 // Esfand 1405 has 29 days
    await f.tab();
    expect(f.input().value, "A, which the record holds, not the page's date from before it").toBe(faDigits("1405/09/20"));
    expect(f.commits).toEqual([A, B]);
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: a date the page sets while A is on its way is what the record holds: the saved date chosen after it is sent once A is refused", async () => {
    const f = await open("onCommit alone");
    await f.set("2027-03-01");                                           // ۱۴۰۵/۱۲/۱۰, another control's
    expect(f.input().value).toBe(faDigits("1405/12/10"));
    await f.enter("1405/09/12");                                         // the saved date, waiting for A's answer
    expect(f.commits).toEqual([A]);
    await f.answer(0, false);
    expect(f.commits, "the record holds ۱۴۰۵/۱۲/۱۰ by then: the date chosen is sent").toEqual([A, saved]);
    await f.answer(1, true);
    expect(f.page()).toBe(saved);
    expect(f.input().value).toBe(faDigits("1405/09/12"));
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: a date typed in the field shown again stays as A is read back late; Enter sends it", async () => {
    const f = await open("onCommit alone");
    await f.again();
    await act(async () => { f.input().focus(); });
    await type(f.input(), "1405/10/25");                                 // B, typed, not committed
    await pause(800);                                                    // the picker's pause over
    await f.answer(0, true);                                             // A taken and read back
    expect(f.page()).toBe(A);
    expect(f.input().value, "the date typed, not A written over it").toBe(faDigits("1405/10/25"));
    await press(f.input(), "Enter");
    await settle();
    expect(f.commits).toEqual([A, B]);
    await f.answer(1, true);
    expect(f.page()).toBe(B);
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: a date waiting is sent once the commit before fails, the field shown again showing it; the failure is not swallowed", async () => {
    const f = await open("onCommit alone");
    await f.enter("1405/10/25");                                         // B, waiting for A's answer
    await f.again();
    expect.soft(f.input().value).toBe(faDigits("1405/10/25"));
    const failure = new Error("network");
    const surfaced: unknown[] = [];
    const seen = (e: unknown) => { surfaced.push(e); };
    process.on("unhandledRejection", seen);
    try {
      await f.answer(0, failure);
      await waitFor(() => surfaced.length > 0, "the failure surfaced");
    } finally {
      process.off("unhandledRejection", seen);
    }
    expect(surfaced).toEqual([failure]);
    expect(f.commits, "B sent once A's save failed").toEqual([A, B]);
    await f.answer(1, true);
    expect(f.page()).toBe(B);
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    expect(recordsKept().saving).toEqual([]);
  });

  // Round 7 sent a date waiting to the onCommit of the render it was chosen in, whose state may be old by then (the
  // record's own is the same however late). The record's newest onCommit has the newest state.
  it("onCommit alone: a date waiting goes to the page's newest onCommit for the record, from a field gone too", async () => {
    const f = await open("onCommit alone");
    await f.next();                                                      // the page's state changes: round 2
    await f.enter("1405/10/25");                                         // B, chosen in round 2, waiting
    await f.again();
    await f.next();                                                      // round 3
    await f.answer(0, true);
    expect(f.commits).toEqual([A, B]);
    expect(f.rounds, "B to the newest onCommit").toEqual([1, 3]);
    await f.answer(1, true);
    expect(f.page()).toBe(B);
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: another record in the field's place is another field: its date goes at once; the first record's waiting date still goes to it", async () => {
    const other = "2027-03-01";                                          // ۱۴۰۵/۱۲/۱۰, the second record's
    const group = `g2/u${++serial}`;
    const sent: Array<[string, string | null]> = [];
    const answers: Array<(ok: boolean) => void> = [];
    let values: Record<string, string | null> = {};
    let show = (_: string) => {};
    function Host() {
      const [record, setRecord] = useState("r1");
      const [all, setAll] = useState<Record<string, string | null>>({ r1: saved, r2: other });
      values = all;
      show = setRecord;
      const onCommit = (x: string | null) => {
        sent.push([record, x]);
        return new Promise<boolean>((done) => answers.push((ok) => { if (ok) setAll((v) => ({ ...v, [record]: x })); done(ok); }));
      };
      return (
        <>
          <JalaliDateInput record={`${group}/${record}`} value={all[record]} onCommit={onCommit} />
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    const enter = async (text: string) => {
      await act(async () => { input().focus(); });
      await type(input(), text);
      await press(input(), "Enter");
      await settle();
    };
    await enter("1405/09/20");                                           // A
    await enter("1405/10/25");                                           // B, waiting for A's answer
    expect(sent).toEqual([["r1", A]]);
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
    await settle();
    await act(async () => { show("r2"); });                              // the second record in the field's place
    await settle();
    expect(input().value).toBe(faDigits("1405/12/10"));
    await enter("1405/11/05");                                           // C, the second record's
    expect(sent, "the second record's date at once").toEqual([["r1", A], ["r2", C]]);
    await act(async () => { answers[1](true); });                        // answered before the first record's
    await settle();
    await act(async () => { answers[0](true); });
    await settle();
    expect(sent, "B to the record it was chosen for").toEqual([["r1", A], ["r2", C], ["r1", B]]);
    await act(async () => { answers[2](true); });
    await settle();
    expect(values).toEqual({ r1: B, r2: C });
    expect(input().value).toBe(faDigits("1405/11/05"));
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone: another record in the field's place is another field: its value is not read as the late answer of a date chosen for the one before", async () => {
    const other = "2027-03-01";                                          // ۱۴۰۵/۱۲/۱۰, the second record's
    const group = `g3/u${++serial}`;
    const sent: Array<[string, string | null]> = [];
    const answers: Array<(ok: boolean) => void> = [];
    let show = (_: string) => {};
    let set = (_: string, __: string | null) => {};
    function Host() {
      const [record, setRecord] = useState("r1");
      const [all, setAll] = useState<Record<string, string | null>>({ r1: saved, r2: other });
      show = setRecord;
      set = (r, x) => setAll((v) => ({ ...v, [r]: x }));
      const onCommit = (x: string | null) => {
        sent.push([record, x]);
        return new Promise<boolean>((done) => answers.push(done));
      };
      return (
        <>
          <JalaliDateInput record={`${group}/${record}`} value={all[record]} onCommit={onCommit} />
          <Input id="next" />
        </>
      );
    }
    const div = await render(<Host />);
    const input = () => div.querySelector<HTMLInputElement>("input:not(#next)")!;
    await act(async () => { input().focus(); });
    await type(input(), "1405/09/20");
    await press(input(), "Enter");                                       // A, the first record's, on its way
    await settle();
    await act(async () => { div.querySelector<HTMLInputElement>("#next")!.focus(); });
    await settle();
    await act(async () => { show("r2"); });                              // the second record in the field's place
    await settle();
    await act(async () => { input().focus(); });
    await type(input(), "1405/10/25");                                   // B being chosen for it
    await pause(800);
    expect(input().value).toBe(faDigits("1405/10/25"));
    await act(async () => { set("r2", A); });                            // the page's value for it becomes A's date
    await settle();
    expect(input().value, "the page's own value, shown over the date being chosen").toBe(faDigits("1405/09/20"));
    expect(sent).toEqual([["r1", A]]);
    await act(async () => { answers[0](true); });
    await settle();
    expect(input().value).toBe(faDigits("1405/09/20"));
    expect(recordsKept().saving).toEqual([]);
  });

  it("onCommit alone without a record: a field shown again begins anew, each field's dates one at a time (round 7)", async () => {
    const f = await open("onCommit alone", { keyed: false });
    await f.enter("1405/10/25");                                         // B, waiting in the first field
    await f.again();
    expect(f.input().value, "the page's date").toBe(faDigits("1405/09/12"));
    await f.enter("1405/11/05");                                         // C, the new field's own: sent at once
    expect(f.commits).toEqual([A, C]);
    await f.answer(0, true);
    expect(f.commits, "B still sent once A is answered").toEqual([A, C, B]);
    await f.answer(1, true);
    await f.answer(2, true);
    expect(f.page()).toBe(B);
  });

  it("a filter's onCommit given a record still has each date at once, in the field shown again too, and keeps nothing", async () => {
    const f = await open("onCommit alone", { sync: true });
    await f.enter("1405/10/25");
    await f.again();
    expect(f.input().value).toBe(faDigits("1405/10/25"));
    await f.enter("1405/11/05");
    expect(f.commits).toEqual([A, B, C]);
    expect(f.page()).toBe(C);
    expect(recordsKept().saving).toEqual([]);
  });
});
