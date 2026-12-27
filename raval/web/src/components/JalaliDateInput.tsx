import { useEffect, useId, useLayoutEffect, useRef, useState, type AriaAttributes, type ChangeEvent, type Ref } from "react";
import { flushSync } from "react-dom";
import { Input, theme, type InputProps, type InputRef } from "antd";
import * as PickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import * as DateObjectModule from "react-date-object";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { SETTLE_EVENT } from "@/app/shortcuts";
import { parseInstant, tehranInstant, tehranOffset, toGregorian, toJalaali } from "@/lib/jalali";
import { enDigits } from "@/lib/persian";

// These packages are CommonJS. Depending on the bundler's interop (Vite dev vs. the production build) the default
// import is the component or the whole module.exports object ({ default: … }); unwrap until the real export is
// reached — a plain default import crashes the production build with React error #130.
const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DatePicker = unwrap(PickerModule) as typeof PickerModule.default;
const TimePicker = unwrap(TimePickerModule) as typeof TimePickerModule.default;
const DateObject = unwrap(DateObjectModule) as typeof DateObjectModule.default;
const persian_fa = unwrap(PersianFaModule);

/** Years a date may have (Gregorian, ≈ Jalali 1179–1678): the server refuses others too (FormValidator). */
export const MIN_YEAR = 1800;
export const MAX_YEAR = 2299;

const leap = (jy: number) => {
  const r = (((jy + 1595) % 33) + 33) % 33;
  return r % 4 === 0 && r !== 32;
};

/**
 * The picker's calendar: the 33-year arithmetic of lib/jalali (toJalaali, toGregorian), which the server, SQL and
 * formatJalali read, in react-date-object's form. Its own "persian" calendar is astronomical and starts some years (1309,
 * 1342, 1474 …) a day later. Day numbers are those of react-date-object's Gregorian calendar (weekdays, conversions).
 */
export const JALALI_CALENDAR = {
  name: "raval_jalali",
  startYear: 1,
  yearLength: 365,
  epoch: 1948318,
  century: 14,
  weekStartDayIndex: 0,
  getMonthLengths: (isLeap: boolean) => [31, 31, 31, 31, 31, 31, 30, 30, 30, 30, 30, isLeap ? 30 : 29],
  isLeap: leap,
  getLeaps(year: number) {
    const leaps: number[] = [];
    for (let y = 1; y <= year; y++) if (leap(y)) leaps.push(y);
    return leaps;
  },
  getDayOfYear: ({ month: { index }, day }: { month: { index: number }; day: number }) => (index <= 6 ? 31 * index : 186 + 30 * (index - 6)) + day,
  /** Days from 1/1/1 (1) to a date: the arithmetic's day count (toGregorian). */
  getAllDays(date: { year: number; month: { index: number }; day: number }) {
    const y = date.year + 1595;
    return 365 * y + Math.floor(y / 33) * 8 + Math.floor(((y % 33) + 3) / 4) + this.getDayOfYear(date) - 582927;
  },
  guessYear: (days: number, year: number) => ~~((days + 0.5) / 365.2424) + (year > 0 ? 1 : -1),
};

const pad = (n: number) => String(n).padStart(2, "0");

/** A Tehran wall-clock day (Gregorian) and time as a date of the picker. */
function wallObject(y: number, m: number, d: number, hour = 0, minute = 0) {
  const j = toJalaali(y, m, d);
  return new DateObject({ calendar: JALALI_CALENDAR as any, locale: persian_fa, year: j.jy, month: j.jm, day: j.jd, hour, minute });
}

/**
 * The picker's date of a value or bound: a date ("yyyy-mm-dd") is its own day; an instant (ISO; one written without a
 * zone is Tehran's wall clock) or a Date is its Tehran wall-clock time — its Tehran day in a date-only input (a minimum of
 * «now» must still allow today). Never the browser's own time zone.
 */
export function valueObject(v: string | Date, withTime: boolean | undefined) {
  let t: number;
  if (typeof v === "string") {
    const s = enDigits(v).trim();
    const day = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s);
    if (day) return wallObject(+day[1], +day[2], +day[3]);
    t = parseInstant(s);
  } else t = v.getTime();
  if (isNaN(t)) return null;
  const w = new Date(t + tehranOffset(t) * 60_000);
  return withTime
    ? wallObject(w.getUTCFullYear(), w.getUTCMonth() + 1, w.getUTCDate(), w.getUTCHours(), w.getUTCMinutes())
    : wallObject(w.getUTCFullYear(), w.getUTCMonth() + 1, w.getUTCDate());
}

/** Text in the field's format, whatever day it names: a date («1405/9/12»), or a date and a whole time («… 14:30»). */
const wholeText = (text: string, withTime: boolean | undefined) =>
  (withTime ? /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})\s+(\d{1,2}):(\d{2})$/ : /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})$/).exec(text);

/**
 * The value to store for what the picker reports, or undefined to keep the current value. `typed` is the input's text
 * while the person types: only a whole date in the field's format («۱۴۰۵/۰۹/۱۲», «1405/9/12 14:30») that the calendar
 * reads back unchanged is taken — half-typed text and overflowing dates (1405/13/40, «1405/09/101405/09/12» → 2304)
 * never reach the value. Dates picked in the calendar are taken as they are; an empty input clears the value. A time is
 * Tehran's wall clock, whatever the browser's time zone.
 */
export function pickedValue(d: any, withTime: boolean | undefined, typed?: string): string | null | undefined {
  const text = typed === undefined ? undefined : enDigits(typed).trim();
  if (!d) return text ? undefined : null;
  if (!d.isValid) return undefined;
  if (d.calendar?.name !== JALALI_CALENDAR.name) d = new DateObject(d).convert(JALALI_CALENDAR as any);
  if (text !== undefined) {
    const m = wholeText(text, withTime);
    if (!m) return undefined;
    const [y, mo, day, h, mi] = m.slice(1).map(Number);
    if (d.year !== y || d.month?.number !== mo || d.day !== day) return undefined;
    if (withTime && (d.hour !== h || d.minute !== mi)) return undefined;
  }
  const g = toGregorian(d.year, d.month.number, d.day);
  if (g.gy < MIN_YEAR || g.gy > MAX_YEAR) return undefined;
  const day = `${g.gy}-${pad(g.gm)}-${pad(g.gd)}`;
  return withTime ? tehranInstant(day, d.hour * 60 + d.minute) : day;
}

const DATE = "YYYY/MM/DD";
const DATE_TIME = "YYYY/MM/DD HH:mm";

/**
 * A value as a field shows it: its Tehran day (and time) in the field's format, "" for none. Two values a field shows
 * the same are one value («2026-12-03T11:00:00Z» and «2026-12-03T11:00:00.000Z»).
 */
const shown = (v: string | null | undefined, withTime: boolean | undefined) =>
  (v ? valueObject(v, withTime)?.format(withTime ? DATE_TIME : DATE) : "") ?? "";

/**
 * The value a field's text stands for, read as the picker reads what is typed: null for no text, undefined for text that
 * is no whole date in the field's format (half a date, a day its month does not have, a time not whole).
 */
function typedValue(text: string, withTime: boolean | undefined): string | null | undefined {
  const t = enDigits(text).trim();
  if (!t) return null;
  return pickedValue(new DateObject({ calendar: JALALI_CALENDAR as any, locale: persian_fa, format: withTime ? DATE_TIME : DATE, date: t }), withTime, t);
}

/**
 * Whether a value lies within the field's minDate and maxDate as the picker reads them — a date's bounds are its Tehran
 * days, a date-time's their Tehran minutes — which it refuses to take outside them.
 */
function inBounds(v: string, withTime: boolean | undefined, minDate?: string | Date, maxDate?: string | Date) {
  const bound = (b?: string | Date) => (b ? pickedValue(valueObject(b, withTime), withTime) : null);
  const at = (x: string) => (withTime ? Date.parse(x) : x);
  const [lo, hi] = [bound(minDate), bound(maxDate)];
  return !(lo && at(v) < at(lo)) && !(hi && at(v) > at(hi));
}

/**
 * What a field's text is to it: "value" (it stands for the value), "refused" (text the field does not take — half a
 * date, a day its month lacks, a date outside minDate and maxDate or the plausible years) or "other" (a whole date
 * other than the value: a value the page set while the person typed).
 */
function readText(text: string, value: string | null, withTime: boolean | undefined, minDate?: string | Date, maxDate?: string | Date) {
  const typed = typedValue(text, withTime);
  if (typed !== undefined && shown(typed, withTime) === shown(value, withTime)) return "value";
  if (typed === undefined || (typed !== null && !inBounds(typed, withTime, minDate, maxDate))) return "refused";
  return "other";
}

/**
 * Whether the input says a whole date in the field's format, other than the value, that the field refuses (a day its
 * month lacks, a date outside the bounds): the input warns while it stays. Half a date, still being typed, says nothing,
 * and nor does the value itself, a date outside the bounds the page gave it.
 */
const warns = (text: string, value: string | null, withTime: boolean | undefined, minDate?: string | Date, maxDate?: string | Date) =>
  !!wholeText(enDigits(text).trim(), withTime) && readText(text, value, withTime, minDate, maxDate) === "refused";

/**
 * The text in the picker's input while the person types: the picker reports its own input as `input`, but with `render`
 * the element around what render drew.
 */
const typedText = (el?: HTMLElement | null) => (el instanceof HTMLInputElement ? el : el?.querySelector("input"))?.value;

/**
 * Digits typed on an Arabic keyboard (٠–٩) as the Persian ones (۰–۹), in the text of a change before the picker reads
 * it: the picker reads Persian and Latin digits only (and shows both as Persian), so a date typed in Arabic ones was no
 * date to it. The caret stays where it was: the picker puts it back where the change's input says. AntD's Input gives a
 * change a copy of its input, whose setSelectionRange is the input's own — so its selection is set as properties.
 */
function persianDigits(input: HTMLInputElement) {
  const text = input.value.replace(/[٠-٩]/g, (d) => String.fromCharCode(d.charCodeAt(0) - 0x660 + 0x6f0));
  if (text === input.value) return;
  const [start, end] = [input.selectionStart, input.selectionEnd];
  input.value = text;
  if (start === null || end === null) return;
  input.selectionStart = start;
  input.selectionEnd = end;
}

/**
 * The calendar's z-index: above every layer the input is in — a dialog, a drawer, a popover, nested ones higher (AntD
 * raises a nested overlay's z-index) — and at least AntD's popups' (zIndexPopupBase + 50, its date picker's). The
 * calendar is drawn at the end of the page's body, so this alone stacks it.
 */
function layerAbove(el: Element | null, popupBase: number) {
  let z = popupBase;
  for (let n = el?.parentElement; n; n = n.parentElement) {
    const own = parseInt(getComputedStyle(n).zIndex, 10);
    if (!isNaN(own)) z = Math.max(z, own);
  }
  return z + 50;
}

/** The day the calendar's days give focus to, as the picker's own keys choose it: the chosen day, else today, else its first. */
function gridDay(calendar: Element) {
  for (const day of [".rmdp-selected", ".rmdp-today", ".rmdp-day:not(.rmdp-day-hidden):not(.rmdp-disabled)"]) {
    const el = calendar.querySelector<HTMLElement>(`[data-active='true'] ${day}`);
    if (el) return el;
  }
  return null;
}

/** Focus to the calendar's days: one stop, between whose days the picker's arrow keys move. */
function focusGrid(calendar: Element) {
  const day = gridDay(calendar);
  calendar.querySelectorAll(".rmdp-day[tabindex='0']").forEach((el) => el.setAttribute("tabindex", "-1"));
  day?.setAttribute("tabindex", "0");
  day?.focus();
}

/**
 * Where Tab goes in the calendar: its header (the month's arrows, the month, the year), its days (one stop) and the hour
 * and the minute — not the time's arrow buttons: their fields take ArrowUp and ArrowDown.
 */
function tabStops(calendar: Element) {
  const day = gridDay(calendar);
  const header = [...calendar.querySelectorAll<HTMLElement>(".rmdp-header button, .rmdp-header [tabindex='0']")];
  const time = [...calendar.querySelectorAll<HTMLElement>(".rmdp-time-picker input")];
  return { stops: day ? [...header, day, ...time] : [...header, ...time], day };
}

/**
 * The calendar's hour and minute: the TimePicker plugin draws them, and what is typed into them and their arrow keys are
 * read here. The plugin reads a field by replacing each Persian digit once, which misses a digit that repeats: once «0»
 * was typed the field showed «۰۰», and «9» typed after it was no number to it, so 09 could not be typed; ArrowUp on «۰۰»
 * did nothing and on «۲۲» set 00. A digit typed comes in from the right, as in a clock's field («۰۰» and 9 → 09, «۰۱» and
 * 5 → 15; one that makes no hour or minute starts it again: «۱۵» and 3 → 03), Persian or Latin; what deleting or typing
 * over the whole field leaves is taken as it is; ArrowUp and ArrowDown step it as its arrow buttons do. A step stays
 * within the day, as a clock's fields go round (23 and up is 00, 00 and down is 59 of the same hour): the plugin
 * carried it over to the date (۲۳:۴۵ and up was the next day's ۰۰:۴۵), so its buttons step here too. Before a day is
 * picked the time is the calendar's own, which the day picked next takes: the input stays empty until then.
 */
function TimeFields(props: any) {
  const { state, handleChange, minDate, maxDate } = props;
  // the date the fields show and set, as the plugin's: the chosen one, else the calendar's own
  const at = () => (state.multiple || state.range ? state.focused : state.selectedDate) || state.date;
  const set = (name: "hour" | "minute", value: number) => {
    const size = name === "hour" ? 24 : 60;
    const n = ((value % size) + size) % size;
    const date = at();
    const next = new DateObject(date).set(name, n);
    if ((minDate && next < minDate) || (maxDate && next > maxDate)) return;
    date[name] = n;
    // the calendar's own date keeps the time too: a day picked takes the chosen date's hour and minute, or the calendar's
    // where they are 0 (the picker's «hour || …»), so a time set to 00 would otherwise go back to the earlier one
    if (state.date !== date) state.date.set({ hour: date.hour, minute: date.minute });
    handleChange(state.selectedDate, { ...state, selectedDate: state.selectedDate, focused: state.focused });
  };
  const field = (target: EventTarget) => {
    const el = target as HTMLInputElement;
    return el.tagName === "INPUT" && (el.name === "hour" || el.name === "minute") ? (el.name as "hour" | "minute") : null;
  };
  return (
    <div
      style={{ display: "contents" }}
      onChangeCapture={(e) => {
        const name = field(e.target);
        if (!name) return;
        e.stopPropagation();
        const el = e.target as HTMLInputElement;
        const digits = enDigits(el.value);
        // anything but digits: the field keeps its number
        if (/\D/.test(digits)) return;
        const caret = Math.min(el.selectionStart ?? digits.length, digits.length);
        const typed = digits.slice(Math.max(0, caret - 1), caret);
        // the field shows two digits: a third is one typed into it
        let n = digits.length > 2 && typed ? Number((digits.slice(0, caret - 1) + digits.slice(caret)).slice(-1) + typed) : Number(digits || 0);
        if (n > (name === "hour" ? 23 : 59)) n = Number(typed || digits.slice(-1));
        set(name, n);
      }}
      onKeyDownCapture={(e) => {
        const name = field(e.target);
        if (!name || (e.key !== "ArrowUp" && e.key !== "ArrowDown")) return;
        e.stopPropagation();
        e.preventDefault();
        set(name, at()[name] + (e.key === "ArrowUp" ? 1 : -1));
      }}
      onClickCapture={(e) => {
        // the plugin's arrow buttons above and below the hour and the minute
        const button = (e.target as HTMLElement).closest?.(".rmdp-arrow-container");
        const own = button?.parentElement?.querySelector("input");
        const name = own ? field(own) : null;
        if (!button || !name) return;
        e.stopPropagation();
        e.preventDefault();
        set(name, at()[name] + (button.classList.contains("rmdp-up") ? 1 : -1));
      }}
    >
      <TimePicker {...props} />
    </div>
  );
}

/**
 * Names the calendar for the input's aria-controls and for a screen reader (the picker gives its dialog neither): drawn
 * inside it, as the picker draws its children.
 */
function CalendarName({ id }: { id: string }) {
  const mark = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    const dialog = mark.current?.closest(".rmdp-wrapper");
    dialog?.setAttribute("id", id);
    dialog?.setAttribute("aria-label", "تقویم");
  });
  return <span ref={mark} hidden />;
}

/**
 * The calendar's today — its mark, and the day the keys go to in a month with no date chosen (ArrowDown, Tab) — is
 * Tehran's day. The picker takes its own once, from the browser's clock and zone: east or west of Tehran near midnight it
 * marked tomorrow or yesterday. A plugin of the picker's own «mapDays» kind is handed the calendar's state while the
 * calendar renders: it sets its today to Tehran's day whenever that is another, and gives the days nothing — it draws
 * nothing (a plugin that draws, even nothing, has the calendar draw a border for it).
 */
const TEHRAN_TODAY = {
  type: "mapDays",
  fn({ state, setState }: { state: any; setState: (next: (s: any) => any) => void }) {
    const today = valueObject(new Date(), false);
    const now = state.today;
    if (today && !(now && now.year === today.year && now.monthIndex === today.monthIndex && now.day === today.day))
      setState((s) => ({ ...s, today }));
    return () => undefined;
  },
};

/** A modifier's own keydown, which comes before the key it modifies (Shift before Shift+Tab). */
const MODIFIERS = ["Shift", "Control", "Alt", "AltGraph", "Meta", "OS", "CapsLock"];

/** What JalaliDateInput takes. */
export type JalaliDateInputProps = {
  value?: string | null;
  onChange?: (v: string | null) => void;
  /**
   * The value once the person is done with the field — its calendar closes (a day picked, Escape, a click elsewhere) or
   * focus leaves it, or Enter — if it differs from the value they began with: for a page that acts on the date at once (a
   * save, a query), where onChange would act on each whole date typed on the way («۱۴۰۵/۱۱/۲» before «۱۴۰۵/۱۱/۲۸»).
   * One commit is on its way at a time — of the record, whichever field the person chose it in, when the page gives the
   * field its `record` (see there); else of the field: while the page's answer is a promise not settled yet (a save), a
   * date chosen meanwhile waits for it, and of the dates chosen meanwhile only the newest is sent once it has come — not
   * the date on its way, chosen again (its answer is that date's), nor one the page holds by then; neither a refusal nor
   * a promise that fails (its error left to surface) keeps the newest from being sent, and a field that goes away
   * meanwhile still has it sent. The page takes the dates in the order they were chosen, the last one last. An answer
   * that is not a promise (a filter, which takes the date at once) holds nothing. Each date goes to the onCommit the page
   * gave as it was chosen, however late it is sent: to the record it was chosen for, not to one the page shows in the
   * field by then — with a `record`, a date waiting goes to the newest onCommit the page gave for that record, whose
   * state is the newest (one an earlier save changed). A field stands for one record: a page that shows another record
   * in its place gives it that record's key (a `record` does that too), so that the dates chosen for the one before, and
   * the answers to them, stay with the field of the one before.
   * Given without onChange, the field keeps the date being chosen itself and shows the page's value until then; a commit
   * the page refuses (false, or a promise of false) shows the page's value again, at once, whether the person has left
   * the field or is still in it, as long as the field still says the date refused. What they have typed since (while the
   * page's answer was on its way) stays theirs, a date or half of one: a date is sent when they are done with it, half of
   * one is theirs to finish; only what they begin with changes — Escape or text the field refuses then gives back the
   * page's value. The date refused, chosen again, is sent again. A commit the page takes and reads back late (its value
   * becomes the date committed once they have chosen another since) leaves what they typed since to them alike. The field
   * tells a value the page reads back from one it sets by the dates committed: a date committed is remembered until the
   * page's value becomes it (read back), the page refuses it, or the page's value becomes a date committed after it; the
   * page's value becoming a date remembered, once the person has chosen another since choosing it, is that commit's late
   * answer. A page that took a commit without reading it back and then set that same date itself would be read so too:
   * no page may do that (each reads back what it saves, or acts on the date at once).
   * Given with onChange, the page keeps the value as onChange gives it (the input shows the value): a date the page
   * puts back as it refuses the commit, in the same keystroke as the day picked too, is shown. A date it refuses and
   * keeps is not sent again as the person leaves it; a date they choose after it, typed while the answer was on its way
   * and given in onChange meanwhile, is sent when they are done with it, and so is the date refused, chosen again then;
   * text the field refuses then gives back the newest date the page did not refuse (not a date refused before it).
   */
  onCommit?: (v: string | null) => unknown;
  /**
   * What a page whose onCommit saves the date saves it to — one date of one record: a group member's expiry,
   * «<group>/<member>» (two dates of a record are two keys) — for its saves to go one at a time, in the order the dates
   * were chosen, whichever field the person chose them in. A page shows a record in a new field when it shows it again (a
   * tab or a drawer opened again, a list searched or paged), and the field before, gone, still has its date sent once the
   * save before it is answered (see onCommit): a date chosen in the new field meanwhile waits for that answer as one
   * chosen in the field before would, in place of the date waiting from there, so the record ends with the newest date
   * chosen for it. A field shown for a record while a save of it is on its way shows the newest date chosen for it, the
   * one the record is to end with (with onChange, the value the page gives it), and is told of the answers as the field
   * it was chosen in would be. Another record in the field's place is another field: nothing of the one before carries
   * over. Nothing is kept for a record once nothing of it is on its way or waits. Without it the dates of one field go
   * one at a time, and a field shown again begins anew.
   */
  record?: string;
  withTime?: boolean;
  disabled?: boolean;
  placeholder?: string;
  /** earliest and latest days the calendar offers (ISO or a Date), e.g. a validity end no earlier than today */
  minDate?: string | Date;
  maxDate?: string | Date;
  /** the input's id (a Form.Item gives its field's, which its label points at) */
  id?: string;
  /** an error or a warning outside a Form.Item (inside one the item's validation status is taken) */
  status?: InputProps["status"];
  ref?: Ref<InputRef>;
} & AriaAttributes;

/**
 * Jalali date (and optional time) input. The value is ISO: "yyyy-mm-dd" for dates, a UTC instant for date-times —
 * the same as the server stores; only the display is Jalali (the 33-year arithmetic) in Tehran time. Focusing an empty
 * input leaves it empty (the picker would otherwise fill in today), typing commits only whole dates, and Escape closes
 * the calendar without closing the drawer or dialog around it.
 *
 * The input is AntD's Input, drawn through the picker's `render` (the picker's own input with AntD's class name has none
 * of AntD's style: AntD scopes it to its components and injects it only when one renders): the theme's border, radius,
 * font, height, hover and focus, the disabled look and the placeholder's colour, as every other input of a form. Inside a
 * Form.Item it takes the item's id (its label's target), ref (the form focuses it), aria attributes and status (an error's
 * red ring), as AntD's inputs do. The calendar's look is brand.css's.
 *
 * The calendar is drawn over the page (a portal at the end of the body, as AntD draws its popups) on a layer above what
 * holds the input: inside the input's box it was cut off by any box that clips — every table does (a grid's cell, a row's
 * expanded part), a drawer's body scrolls. AntD's dialogs, drawers and popovers take focus and clicks in it as theirs
 * (React's events reach them through the portal). Focus that leaves the field (Tab, another field) closes the calendar,
 * as AntD's pickers close; a press on the calendar keeps focus where it was (as on AntD's), so Escape still reaches the
 * field and not the dialog around it. Whenever the calendar closes, or focus leaves the field, while the input says
 * something other than the value, the input shows a value again: the picker itself would show the date that text rolls
 * over to, or keep the text.
 *
 * Text the field does not take — half a date, a day its month lacks (Esfand 1405 has 29: «۱۴۰۵/۱۲/۳۰»), a day outside
 * minDate and maxDate (the picker takes none of these) — is not the person's date. Once they are done with the field the
 * value they began with comes back, in the input and for the page, and nothing is committed — as focus leaves, before
 * the click that took it acts (a submit button's, which sends its form at the click): the whole dates the picker
 * took on the way («۱۴۰۵/۱۲/۳» before «۱۴۰۵/۱۲/۳۰»), which onChange gave the page for a form's checks while typing, are
 * not kept. While such a whole date stays in the input, the input shows a warning's ring (half a date, still being typed,
 * none). Enter after such text submits nothing — the form around it would send the value and not the text — and brings
 * the value back; the next Enter is the form's. A value the page set while the person typed is the one shown and kept.
 * A day picked in the calendar after such text, or after half a date, is the date chosen, and committed. Digits typed on
 * an Arabic keyboard are read as the Persian ones.
 *
 * The picker is given a new date only for a value from outside: not on every render, nor for a value it sent coming back
 * (a page that saves it and reads it back), either of which it would write over the text being typed. A value from
 * outside once the person is done with the date — a commit the page refuses — is shown at once, also to someone still in
 * the field (a day picked with the keyboard, or Enter, right after typing: the picker, in the pause it gives each
 * keystroke, would keep the date refused); so is the page's value when, once the person is done, it does not hold the
 * date the field sent it, which it may never have rendered (refused in the keystroke that picked the day, or not taken in
 * onChange). The calendar stays as it was: open, it opens again, as after an Enter the page takes, so the next Escape
 * still closes only the calendar. A refusal that comes once the person has typed again (a save answered late, the next
 * date, or half of one, typed meanwhile) leaves what they typed to them: it is not written over, and a date is committed
 * as any other; so does the page's value read back late, with onCommit alone, when it is the date committed before. The
 * person then begins again with the newest date the page did not refuse. Commits whose answers are promises go one at a
 * time, the newest date chosen meanwhile once the answer has come (see onCommit): a record's, given its `record`, in
 * whatever field the person chose them.
 *
 * A page's Ctrl+S (app/shortcuts) has the field settle as on being left, focus kept in its input: the calendar closes, as
 * Escape closes it, or the input shows the value again (the one the person began with after text the field refuses), and
 * the page saves what that leaves. The calendar's today (its mark, and the day the keys go to with no date chosen) is
 * Tehran's day.
 *
 * A date-time calendar stays open once a day is picked, for its time (the picker closes it on every day picked); a click
 * elsewhere, Escape or focus leaving the field close it, as a date's. The input is a combobox whose popup is a dialog, as
 * ARIA's date picker: ArrowDown takes focus to the calendar's days (opening it first if it is closed), where the picker's
 * arrow keys move between them and Space or Enter picks one; Tab goes on to the hour and the minute and after them back
 * to the input (Shift+Tab to the header); Escape there, or Enter in the time, closes the calendar and gives focus back to
 * the input. Typing the date and time into the input is the other way.
 */
export function JalaliDateInput(props: JalaliDateInputProps) {
  // another record is another field (see `record`)
  return props.onCommit && !props.onChange
    ? <DraftedField key={props.record} {...props} onCommit={props.onCommit} />
    : <DateField key={props.record} {...props} />;
}

/**
 * The dates chosen to commit so far, in every field: the <n>th chosen anywhere is commit <n>, sent or not (one waiting may
 * be replaced). By them a field that keeps the date being chosen itself (DraftedField) tells whether the person has
 * chosen another date since a commit — in any field of its record.
 */
let chosen = 0;

/**
 * A date the person chose, to send: <n>, its number among the dates chosen (`chosen`); <to>, the page's onCommit as it
 * was chosen — the record it was chosen for, however late it is sent.
 */
type Commit = { v: string | null; n: number; to?: (v: string | null) => unknown };

/** A field as the dates committed in it, or in another field of its record, are sent and answered. */
type Listener = {
  /** a date sent to the page */
  sent(c: Commit): void;
  /** the page's answer to a date sent */
  answered(c: Commit, answer: unknown): void;
};

/**
 * Where the dates chosen in a field go, one on its way at a time: the field's own, or — given a `record` — the record's,
 * which every field that shows it shares.
 */
type Queue = {
  /** the date on its way: the page's answer a promise not settled yet */
  sending: Commit | null;
  /** the newest date chosen meanwhile, sent once that answer has come */
  waiting: Commit | null;
  /** the newest date the page holds that it has not refused: its value from outside, or a date it took */
  base: string | null;
  /** the page's newest onCommit for a record: the one a date waiting goes to */
  page?: (v: string | null) => unknown;
  /** the fields told of the dates sent and of the page's answers */
  fields(): Iterable<Listener>;
  /** whether two values are one date, as the field shows them */
  same(a: string | null | undefined, b: string | null | undefined): boolean;
  /** nothing on its way and nothing waiting any more */
  idle(): void;
};

/** The queues of the records with a date on its way or waiting: none is kept once nothing of its record is. */
const queues = new Map<string, Queue>();
/** The fields that show each record now. */
const showing = new Map<string, Set<Listener>>();

/** What is kept of records (for tests): those with a date on its way or waiting, and those a field shows now. */
export const recordsKept = () => ({ saving: [...queues.keys()], shown: [...showing.keys()] });

/** A record's queue, while a date of it is on its way or waits: the fields that show the record are told of each. */
function recordQueue(record: string, base: string | null, withTime: boolean | undefined) {
  const q: Queue = {
    sending: null,
    waiting: null,
    base,
    fields: () => showing.get(record) ?? [],
    same: (a, b) => shown(a, withTime) === shown(b, withTime),
    idle: () => {
      if (!q.sending && !q.waiting && queues.get(record) === q) queues.delete(record);
    },
  };
  queues.set(record, q);
  return q;
}

/** A date the person chose: sent, or — while the one before is on its way — waiting, in place of a date waiting before it. */
function enqueue(q: Queue, c: Commit) {
  if (q.sending) q.waiting = c;
  else send(q, c);
}

/**
 * A date sent to the page: to its onCommit as it was chosen, a record's waiting date to the page's newest for the record.
 * An answer that is a promise (a save) holds the dates chosen after it until it settles; one that is not (a filter, which
 * takes the date at once) holds nothing. Its answer is read, then the date waiting is sent.
 */
function send(q: Queue, c: Commit) {
  for (const f of [...q.fields()]) f.sent(c);
  const answer = (q.page ?? c.to)?.(c.v);
  const later = pending(answer);
  q.sending = later ? c : null;
  const done = () => {
    q.sending = null;
    const next = q.waiting;
    q.waiting = null;
    // the date waiting, unless it is the one just answered (chosen again meanwhile: its answer is that one's) or the
    // page holds it by now (the date before the one answered, chosen again, the one answered refused)
    if (next && !q.same(next.v, c.v) && !q.same(next.v, q.base)) send(q, next);
    else q.idle();
  };
  Promise.resolve(answer).then(
    (a) => {
      if (a !== false) q.base = c.v;
      for (const f of [...q.fields()]) f.answered(c, a);
      if (later) done();
    },
    (e) => {
      if (later) done();
      throw e;
    },
  );
  if (!later) q.idle();
}

/**
 * What DraftedField gives its DateField: the page's value, and what becomes of the dates committed. DateField decides
 * when a date is sent (one at a time), sends it to the page's onCommit and decides what an answer does to the field.
 */
type Ledger = {
  /** the page's value */
  current: string | null;
  /** the <n>th date chosen, being sent to the page */
  sent(v: string | null, n: number): void;
  /** the <n>th date chosen, refused by the page */
  refused(n: number): void;
  /** the date refused, if the field still keeps it, gives way to the page's value */
  back(v: string | null): void;
};

/**
 * The field of a page that acts on the date only once it is chosen (onCommit without onChange): the date being chosen is
 * the field's own, each whole date typed on the way included. A value from the page (read back, cleared, set by another
 * control) replaces it; a commit the page refuses brings the page's value back in place of the date refused, if the field
 * still says that date. Neither comes over what the person has typed since the commit the page answers, its answer coming
 * late (a save on its way): a date (or half of one) that is theirs to commit or put right. A value the page reads back is
 * told from one it sets by the dates committed: the page's value becoming one of them that it has not given back yet, once
 * the person has chosen another date since choosing it, is the late answer of that commit (and of those before it); any
 * other value is the page's own. A date committed is remembered until it is read back, refused, or a later one is read
 * back: a page that took a commit without reading it back, and then set that same date itself, would be read as answering
 * it late — no page does (each reads back what it saves, or acts on the date at once). A field shown for a record while a
 * date of it is on its way (chosen in a field gone since) begins with the newest date chosen for the record, the one it
 * is to end with, and remembers the date on its way: the page's value becoming that date is its late answer too.
 */
function DraftedField({ value, onCommit, ...props }: JalaliDateInputProps & { onCommit: (v: string | null) => unknown }) {
  const page = value ?? null;
  // as the field is shown, of its record: the date on its way and the newest date chosen (the one waiting, else that one)
  const [joined] = useState(() => {
    const q = props.record ? queues.get(props.record) : undefined;
    return { sending: q?.sending ?? null, newest: q?.waiting ?? q?.sending ?? null };
  });
  // the date being chosen; <after>, for a date the person chose (none for the page's value): the dates chosen to commit
  // before it
  const [draft, setDraft] = useState<{ value: string | null; after?: number }>(() =>
    joined.newest ? { value: joined.newest.v, after: chosen } : { value: page });
  const [seen, setSeen] = useState(page);
  // the dates committed (the <n>th chosen) neither read back nor refused yet, oldest first
  const [sent, setSent] = useState<Array<{ value: string | null; n: number }>>(() =>
    joined.sending ? [{ value: joined.sending.v, n: joined.sending.n }] : []);
  if (page !== seen) {
    setSeen(page);
    // a date committed, read back: that commit is answered, and so are those before it
    const i = sent.findIndex((s) => shown(s.value, props.withTime) === shown(page, props.withTime));
    if (i >= 0) setSent(sent.slice(i + 1));
    // read back once the person has chosen another date since choosing it, the answer came late: the date chosen since
    // stays theirs. Any other value from the page replaces the date being chosen.
    const late = i >= 0 && draft.after !== undefined && draft.after >= sent[i].n;
    if (!late) setDraft({ value: page });
  }
  const [ledger] = useState(() => {
    const l: Ledger = {
      current: page,
      sent: (v, n) => setSent((s) => [...s, { value: v, n }]),
      refused: (n) => setSent((s) => s.filter((c) => c.n !== n)),
      back: (v) => setDraft((d) => (d.value === v ? { value: l.current } : d)),
    };
    return l;
  });
  ledger.current = page;
  return (
    <DateField {...props} value={draft.value} onChange={(v) => setDraft({ value: v, after: chosen })} onCommit={onCommit} page={ledger} />
  );
}

/** Whether an answer is a promise (or another thenable): one still on its way. */
const pending = (answer: unknown): answer is PromiseLike<unknown> =>
  !!answer && (typeof answer === "object" || typeof answer === "function") && typeof (answer as PromiseLike<unknown>).then === "function";

/**
 * The field itself. <page>, where the field keeps the date being chosen itself (DraftedField), remembers the dates
 * committed and holds the page's own value: what a commit the page refuses leaves the person to begin with again.
 */
function DateField({ value, onChange, onCommit, record, page, withTime, disabled, placeholder, minDate, maxDate, id, status, ref, ...aria }:
  JalaliDateInputProps & { page?: Ledger }) {
  const { token } = theme.useToken();
  const box = useRef<HTMLDivElement>(null);
  const picker = useRef<any>(null);
  // the picker's opening of its calendar, as its render gives it
  const opener = useRef<() => void>(() => undefined);
  const open = useRef(false);
  // focus is in the input or the calendar (React's focus events come back through the portal)
  const within = useRef(false);
  // a close made with the keyboard (which blurs the input, as every close does) gives focus back to the input, which
  // then does not open the calendar again
  const byKey = useRef(false);
  const refocus = useRef(false);
  const quiet = useRef(false);
  // a day or a time picked in the calendar just now: the picker closes the calendar on every day picked, in the same
  // click or keystroke, before the input shows that day
  const picked = useRef(false);
  // the picker is closing its calendar: it blurs the input after onClose, which is not the person leaving the field
  const closing = useRef(false);
  // the value when the person began with the field, for onCommit and for text the field does not take
  const began = useRef<string | null | undefined>(undefined);
  // the person is done with the date (a commit) and still in the field, nothing changed since: a value from outside now —
  // the page refusing that commit, or keeping another date — is to be shown at once, which the picker, still in the
  // pause it gives each keystroke, would not do (a day picked with the keyboard, or Enter, right after typing)
  const committed = useRef(false);
  // the calendar was open as a new picker took the old one's place for a value from outside, the person still in the
  // field: the new picker opens it again — the field as it was, an Enter the page refuses as one it takes
  const reopen = useRef(false);
  // the newest date the page holds that it has not refused: its value from outside, or a date it took — what a person
  // whose commit is refused late, having chosen another since, begins with again (shown for a record while a date of it
  // is on its way, the record's)
  const [base] = useState(() => {
    const q = record ? queues.get(record) : undefined;
    return { current: q ? q.base : value ?? null };
  });
  // the page's onCommit as it last rendered it: the one a date chosen now goes to, whenever it is sent
  const latestCommit = useRef(onCommit);
  latestCommit.current = onCommit;
  // the field as the dates committed in it (or in another field of its record) are sent and answered: what this render
  // does then
  const told = useRef<Listener>(null!);
  const [listener] = useState<Listener>(() => ({ sent: (c) => told.current.sent(c), answered: (c, a) => told.current.answered(c, a) }));
  // without a record, the field's own dates go one at a time
  const [own] = useState<Queue>(() => ({
    sending: null,
    waiting: null,
    get base() {
      return base.current;
    },
    set base(v) {
      base.current = v;
    },
    fields: () => [listener],
    same: (a, b) => shown(a, withTime) === shown(b, withTime),
    idle: () => undefined,
  }));
  // a new picker shows the value's text: the picker has no other way to be told its text
  const [generation, setGeneration] = useState(0);
  const [layer, setLayer] = useState(token.zIndexPopupBase + 50);
  const [expanded, setExpanded] = useState(false);
  // the calendar's own class and id: the picker draws it at the end of the page
  const calendarId = "raval-calendar-" + useId().replace(/[^\w-]/g, "");
  const current = useRef<string | null>(null);
  current.current = value ?? null;

  // The date the picker is given, and the value it holds (given, or sent by it): a new date only for a value from outside
  // — the picker takes every new date as a value and writes it over the text being typed, once a pause in the typing has
  // passed, so neither a render nor a value it sent coming back later may give it one.
  const key = shown(value, withTime);
  const given = useRef<{ key: string; generation: number; date: any } | null>(null);
  const holds = useRef<{ key: string; value: string | null }>({ key, value: value ?? null });
  const outside = !!given.current && key !== given.current.key && key !== holds.current.key;
  // Once the person is done with the date, a page that does not hold what the picker sent it refused it, though the page
  // may never have rendered that date: a commit refused in the same event as the day picked that it answers (onChange
  // and the refusal in one update), a date not taken in onChange.
  const refused = !!given.current && committed.current && key !== holds.current.key;
  if (given.current?.generation === generation && (refused || (outside && (!within.current || committed.current || (!value && !given.current.date))))) {
    // A value from outside the picker would not show: in a field the person has left within the typing's pause (a save
    // refused, a value read back), in one they are still in after a commit with nothing changed since (a save refused
    // after a day picked with the keyboard or Enter, right after typing), or no value where the picker was given none
    // before either (it would go on showing the date typed into it). A new picker shows it; one the person is in keeps
    // focus, and its calendar if it was open.
    reopen.current = open.current && within.current;
    committed.current = false;
    open.current = false;
    setExpanded(false);
    setGeneration(generation + 1);
    if (within.current) refocus.current = true;
  }
  if (!given.current || given.current.generation !== generation || outside) {
    given.current = { key, generation, date: value ? valueObject(value, withTime) : null };
    holds.current = { key, value: value ?? null };
    // a value the page set is not one the person chose
    if (began.current !== undefined) began.current = value ?? null;
    if (outside) {
      base.current = value ?? null;
      const q = record ? queues.get(record) : undefined;
      if (q) q.base = value ?? null;
    }
  } else given.current.key = key;

  const input = () => box.current?.querySelector("input") ?? null;
  const calendar = () => document.getElementById(calendarId) ?? document.querySelector<HTMLElement>(`.rmdp-wrapper.${calendarId}`);
  /** What the input's text is: the value (what a form sends), text the field refuses, or a date the page set meanwhile. */
  const text = () => readText(input()?.value ?? "", current.current, withTime, minDate, maxDate);
  const same = (a: string | null | undefined, b: string | null | undefined) => shown(a, withTime) === shown(b, withTime);
  /**
   * The person is done with the date: it is sent, if it is not the one they began with — or waits for the one on its way
   * — to the page's onCommit as it is now. A record's date goes after the record's dates on their way, whichever field
   * they were chosen in; the field's own, without a record.
   */
  const commit = () => {
    const [v, from] = [holds.current.value, began.current];
    began.current = within.current ? v : undefined;
    committed.current = within.current;
    if (from === undefined || same(v, from)) return;
    const c: Commit = { v, n: ++chosen, to: latestCommit.current };
    enqueue(record ? queues.get(record) ?? recordQueue(record, base.current, withTime) : own, c);
  };
  /**
   * The page's answer to a date sent. One it takes (anything but false) is the newest date it holds (a page reads back
   * what it took). One it refuses (false) leaves the person to begin again with the newest date the page did not refuse
   * — if they are still in the field and have chosen nothing since (a date chosen meanwhile is theirs, and sent) — and,
   * where the field keeps the date being chosen itself (<page>), shows the page's value in place of the date refused, at
   * once, as long as the input still says that date: what they have typed since, a date or half of one, stays theirs to
   * go on with (Escape or text the field refuses then gives back the page's value). Where the page keeps the value
   * (onChange), a date it puts back reaches `began` as any value it sets; one it keeps, the field still holding it, is the
   * one they begin with (leaving sends it no second time); once they have chosen another — whose onChange made it the
   * page's value too — they begin again with the newest date the page did not refuse, so the date chosen is sent, and so
   * is a date refused, chosen again (not the one before the date refused, which may have been refused too).
   */
  const answered = (v: string | null, n: number, answer: unknown) => {
    if (answer !== false) {
      base.current = v;
      return;
    }
    page?.refused(n);
    const left = began.current === undefined;
    const mine = !left && same(began.current, v);
    if (page) {
      if (mine) began.current = base.current;
      if ((left || mine) && readText(input()?.value ?? "", v, withTime, minDate, maxDate) === "value") page.back(v);
    } else if (mine && !same(holds.current.value, v)) began.current = base.current;
  };
  told.current = { sent: (c) => page?.sent(c.v, c.n), answered: (c, a) => answered(c.v, c.n, a) };
  /**
   * Text the field refuses, once the person is done with it: the value they began with again, in the input and for the
   * page, and nothing committed — not the whole date the picker took on the way to that text. The picker holds it as it
   * comes back: a value the field gives, not one from outside.
   */
  const restore = () => {
    const back = began.current === undefined ? current.current : began.current;
    holds.current = { key: shown(back, withTime), value: back };
    if (!same(back, current.current)) onChange?.(back);
    setGeneration((g) => g + 1);
    began.current = within.current ? back : undefined;
  };
  /** The calendar closed, or focus left the field: the input shows the value again if it says something else. */
  const settle = () => {
    const now = text();
    if (now === "refused") return restore();
    if (now === "other") setGeneration((g) => g + 1);
    commit();
  };
  const closeByKey = () => {
    byKey.current = true;
    picker.current?.closeCalendar?.();
    byKey.current = false;
  };
  /** Focus to the input, the calendar left as it is. */
  const focusInput = () => {
    quiet.current = true;
    input()?.focus();
    quiet.current = false;
  };
  /**
   * Focus to the calendar's days once they can take it: the picker draws an opened calendar over a few renders, and the
   * popper keeps it hidden until it has placed it — a while on a busy page, in a nested drawer — where focus() does
   * nothing. Tried each frame until a day has focus, for a second at most, while the calendar is open and focus is
   * still the input's.
   */
  const enterDays = () => {
    const field = input();
    const until = performance.now() + 1000;
    const attempt = () => {
      if (!open.current || document.activeElement !== field) return;
      const cal = calendar();
      if (cal) {
        focusGrid(cal);
        if (cal.contains(document.activeElement)) return;
      }
      if (performance.now() < until) requestAnimationFrame(attempt);
    };
    attempt();
  };

  // after a close made with the keyboard, and the new picker after one: focus back to the input; a new picker for a value
  // from outside opens the calendar the old one had open
  useLayoutEffect(() => {
    if (reopen.current) {
      reopen.current = false;
      opener.current();
    }
    if (!refocus.current) return;
    refocus.current = false;
    if (document.activeElement !== input()) focusInput();
  });

  // A record's field is told of the record's dates sent and answered while it shows the record, whichever field they were
  // chosen in; and a date of it waiting goes to the page's newest onCommit for it, whose state is the newest.
  useLayoutEffect(() => {
    if (!record) return;
    const fields = showing.get(record) ?? new Set<Listener>();
    showing.set(record, fields.add(listener));
    return () => {
      fields.delete(listener);
      if (!fields.size && showing.get(record) === fields) showing.delete(record);
    };
  }, [record, listener]);
  useLayoutEffect(() => {
    const q = record ? queues.get(record) : undefined;
    if (q) q.page = onCommit;
  });

  // A page's shortcut (Ctrl+S, app/shortcuts) asks the field the person is in to settle as on being left, focus kept in
  // it: the calendar closes, as Escape closes it, or the input shows the value again (the one they began with after text
  // the field refuses). Rendered at once, so the save that follows reads the page as the field left it.
  useEffect(() => {
    const onSettle = (e: Event) => {
      const at = e.target as Node;
      if (!box.current?.contains(at) && !calendar()?.contains(at)) return;
      e.preventDefault();
      flushSync(() => {
        if (open.current) return closeByKey();
        // a new picker for the value (refused text, a date the page set): focus to its input
        refocus.current = text() !== "value";
        settle();
      });
    };
    document.addEventListener(SETTLE_EVENT, onSettle);
    return () => document.removeEventListener(SETTLE_EVENT, onSettle);
  });

  return (
    <div
      ref={box}
      style={{ width: "100%" }}
      onKeyDownCapture={(e) => {
        const cal = calendar();
        const target = e.target as HTMLElement;
        if (!cal?.contains(target)) return;
        const day = target.classList.contains("rmdp-day");
        if (day && MODIFIERS.includes(e.key)) {
          // a modifier's own keydown on a day (Shift before Shift+Tab; Alt+Shift, the keyboard's language): the picker's
          // keys send focus from the day to the header's first arrow on every key but Space and the arrows, and the Tab
          // that follows went from there back to the input
          e.stopPropagation();
        } else if (e.key === "Escape" || (e.key === "Enter" && target.tagName === "INPUT")) {
          // Escape anywhere in the calendar, Enter in the hour or the minute: it closes, focus back to the input (the
          // picker's own keys would send Escape from a day to its header)
          e.preventDefault();
          e.stopPropagation();
          closeByKey();
        } else if (e.key === "Tab") {
          // through the calendar's stops and back to the input: the picker's own keys send Tab from a day to its header,
          // and after the calendar, which is drawn at the end of the page, focus would leave the page
          e.preventDefault();
          e.stopPropagation();
          const { stops, day: grid } = tabStops(cal);
          const at = grid && day ? stops.indexOf(grid) : stops.indexOf(target);
          const to = at < 0 ? undefined : stops[at + (e.shiftKey ? -1 : 1)];
          if (!to) focusInput();
          else if (to === grid) focusGrid(cal);
          else to.focus();
        } else if ((e.key === "Enter" || e.key === " ") && day) {
          // a day picked with the keyboard (the picker's own keys send Enter to the header)
          e.preventDefault();
          e.stopPropagation();
          byKey.current = true;
          target.click();
          byKey.current = false;
        }
      }}
      onKeyDown={(e) => {
        if (e.target !== input()) return;
        if (e.key === "Escape") {
          if (!open.current) return;
          e.stopPropagation();
          closeByKey();
        } else if (e.key === "Enter") {
          if (text() === "value") commit();
          else {
            // a form would send the value, not the text: nothing is sent, and the input shows the value — the one the
            // person began with after text the field refuses, which the next Enter sends
            e.preventDefault();
            if (open.current) closeByKey();
            else {
              refocus.current = true;
              settle();
            }
          }
        } else if (e.key === "ArrowDown") {
          // into the calendar's days (Alt+ArrowDown too), opening it first if it is closed
          e.preventDefault();
          if (!open.current) opener.current();
          enterDays();
        }
      }}
      onMouseDown={(e) => {
        // a press on the calendar (a day, an arrow, its padding) keeps focus where it is — the input, or the hour or the
        // minute being typed — as AntD's pickers keep it: Escape then still reaches the field, not the dialog around it
        const target = e.target as HTMLElement;
        if (!box.current?.contains(target) && target.tagName !== "INPUT") e.preventDefault();
      }}
      onFocus={() => {
        if (!within.current && began.current === undefined) began.current = holds.current.value;
        within.current = true;
      }}
      onBlur={(e) => {
        within.current = false;
        const to = e.relatedTarget;
        const ours = (n: Node | null) => !!n && (!!box.current?.contains(n) || !!calendar()?.contains(n));
        if (!ours(to) && !closing.current && document.hasFocus() && (e.target as Node).isConnected) {
          // the person left the field for another element, or pressed somewhere else on the page: done with it now,
          // before that press's click — a submit button sends its form at the click, and the value the field puts back
          // after text it refuses would come too late (not when the page itself lost focus, nor in the picker's own close)
          if (open.current) picker.current?.closeCalendar?.();
          else settle();
          return;
        }
        // focus moving between the input and the calendar comes back to the field (React's focus events come through
        // the portal); a page that lost focus, or the picker's close, is done with once that has had its turn
        setTimeout(() => {
          if (within.current) return;
          if (!open.current) settle();
          else if (to) picker.current?.closeCalendar?.();
        });
      }}
    >
      <DatePicker
        key={generation}
        ref={picker}
        calendar={JALALI_CALENDAR as any}
        locale={persian_fa}
        calendarPosition="bottom-right"
        portal
        zIndex={layer}
        // the calendar and its arrow: brand.css gives them the theme's colours
        className={`raval-calendar ${calendarId}`}
        value={given.current.date}
        // an empty calendar opens on Tehran's month (and clock, in its time fields), whatever the browser's time zone
        currentDate={holds.current.value ? undefined : valueObject(new Date(), withTime) ?? undefined}
        // the picker opens no calendar while disabled; the input says so itself
        disabled={disabled}
        format={withTime ? DATE_TIME : DATE}
        // today is Tehran's day (TEHRAN_TODAY, a plugin that draws nothing); a date-time's hour and minute below the days
        plugins={(withTime ? [TEHRAN_TODAY, <TimeFields key="t" position="bottom" hideSeconds />] : [TEHRAN_TODAY]) as any}
        // the picker's text (Persian digits as it shows them), its opening and its parsing of what is typed
        render={(shownText: string, openCalendar: () => void, typing: (e: ChangeEvent) => void) => {
          opener.current = openCalendar;
          // a whole date the field refuses, typed into it: the input says so while it stays
          const warn = warns(shownText, value ?? null, withTime, minDate, maxDate);
          return (
            <Input ref={ref} id={id} value={shownText} onChange={(e) => { committed.current = false; persianDigits(e.target); typing(e); }}
              disabled={disabled} placeholder={placeholder} status={warn ? "warning" : status} autoComplete="off"
              role="combobox" aria-haspopup="dialog" aria-expanded={expanded}
              aria-controls={expanded ? calendarId : undefined}
              onFocus={() => { if (!quiet.current) openCalendar(); }}
              // a click on the input opens a calendar Escape closed, focus having stayed in the input
              onClick={() => { if (!open.current) openCalendar(); }}
              {...aria} aria-invalid={warn || aria["aria-invalid"]} />
          );
        }}
        containerStyle={{ width: "100%" }}
        minDate={minDate ? valueObject(minDate, withTime) ?? undefined : undefined}
        maxDate={maxDate ? valueObject(maxDate, withTime) ?? undefined : undefined}
        onOpenPickNewDate={false}
        onOpen={() => {
          open.current = true;
          setExpanded(true);
          setLayer(layerAbove(box.current, token.zIndexPopupBase));
        }}
        onClose={() => {
          closing.current = true;
          queueMicrotask(() => { closing.current = false; });
          const pick = picked.current;
          picked.current = false;
          // a day picked in a date-time calendar: it stays open for the time
          if (pick && withTime) return false;
          open.current = false;
          setExpanded(false);
          if (byKey.current) refocus.current = true;
          // A date's day picked is the date chosen: the picker shows it as it closes. The input still holds the text
          // typed before the pick (text the field refuses, half a date) and the page's value is still the one from
          // before it, so neither is read: as refused text it brought back the value the person began with over the day.
          if (pick) commit();
          else settle();
        }}
        onChange={(d: any, options?: { isTyping?: boolean; input?: HTMLElement }) => {
          // the person changes the date again (typing, a day or a time picked): not done with it until the next commit
          committed.current = false;
          const typed = options?.isTyping ? typedText(options.input) ?? "" : undefined;
          const next = pickedValue(d, withTime, typed);
          if (typed === undefined && (withTime || (d && next !== undefined))) {
            // picked in the calendar, a day or a time: the close that follows a day picked keeps a date-time calendar
            // open (whatever the day), and commits a date's day — one the field takes, not the text cleared
            picked.current = true;
            queueMicrotask(() => { picked.current = false; });
          }
          if (next === undefined) return;
          holds.current = { key: shown(next, withTime), value: next };
          if (next !== (value ?? null)) onChange?.(next);
        }}
      >
        <CalendarName id={calendarId} />
      </DatePicker>
    </div>
  );
}
