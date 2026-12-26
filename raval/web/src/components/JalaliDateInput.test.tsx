// JalaliDateInput: focusing an empty input leaves it empty, typing commits only whole dates (never the overflowing
// «1405/09/101405/09/12» → 2304), clearing clears, and Escape closes the calendar without reaching the drawer around it.
// Its calendar is the 33-year arithmetic (lib/jalali, the server's and SQL's), its times Tehran's clock in any time zone.
// Its input is AntD's: the theme's look and states, and inside a Form.Item the item's id, ref and error status. Once the
// calendar closes the input shows the value, whatever was typed; the calendar is drawn over the page, out of the boxes
// that clip (a table's cell), above the drawer or dialog it opens from, whose focus and clicks it keeps.
import { act, useState, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Drawer, Form, Input, Modal, Table, theme as antdTheme, type FormInstance } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import * as DateObjectModule from "react-date-object";
import * as GregorianModule from "react-date-object/calendars/gregorian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { appConfig, theme } from "@/app/theme";
import { tehranDay, toGregorian, toJalaali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import { addDays } from "@/modules/forms/views/dates";
import { setupDom, waitFor } from "@/modules/process/testing";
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
  // typed. The input must show the value then, or a person sees one date and saves another.
  const cases: Array<[before: string | null, withTime: boolean, typed: string, shown: string, after: string | null]> = [
    ["2027-02-22", false, "1405/12/30", "1405/12/03", "2027-02-22"],                 // the picker's ۱۴۰۶/۰۱/۰۱
    [null, false, "1405/07/31", "1405/07/03", "2026-09-25"],                         // Mehr has 30; «…/۰۷/۳» is whole on the way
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
