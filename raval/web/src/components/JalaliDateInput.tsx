import { useRef, useState, type AriaAttributes, type ChangeEvent, type Ref } from "react";
import { Input, theme, type InputProps, type InputRef } from "antd";
import * as PickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import * as DateObjectModule from "react-date-object";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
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
    const m = (withTime ? /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})\s+(\d{1,2}):(\d{2})$/ : /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})$/).exec(text);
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

/**
 * The text in the picker's input while the person types: the picker reports its own input as `input`, but with `render`
 * the element around what render drew.
 */
const typedText = (el?: HTMLElement | null) => (el instanceof HTMLInputElement ? el : el?.querySelector("input"))?.value;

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
 * as AntD's pickers close; whenever it closes after text it did not take (half a date, a day the month does not have, a
 * year out of range), the input shows the value again — the picker itself would show the date that text rolls over to.
 * Enter after such text closes it too, and does not submit the form around it.
 */
export function JalaliDateInput({ value, onChange, withTime, disabled, placeholder, minDate, maxDate, id, status, ref, ...aria }: {
  value?: string | null;
  onChange?: (v: string | null) => void;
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
} & AriaAttributes) {
  const { token } = theme.useToken();
  const box = useRef<HTMLDivElement>(null);
  const picker = useRef<any>(null);
  const open = useRef(false);
  // focus is in the input or the calendar (React's focus events come back through the portal)
  const within = useRef(false);
  // the picker shows text it was given and the value did not take: its own date for it, not the value
  const refused = useRef(false);
  // a new picker shows the value's text: the picker has no other way to be told its text
  const [generation, setGeneration] = useState(0);
  const [layer, setLayer] = useState(token.zIndexPopupBase + 50);
  const current = value ? valueObject(value, withTime) : null;
  return (
    <div
      ref={box}
      style={{ width: "100%" }}
      onKeyDown={(e) => {
        if (!open.current) return;
        if (e.key === "Escape") {
          e.stopPropagation();
          picker.current?.closeCalendar?.();
        } else if (e.key === "Enter" && refused.current) {
          // a form would send the value, not the text: nothing is sent, and the input shows the value
          e.preventDefault();
          picker.current?.closeCalendar?.();
        }
      }}
      onFocus={() => { within.current = true; }}
      onBlur={(e) => {
        within.current = false;
        // no element takes focus: a click on the calendar's own parts or outside, which the picker itself handles
        if (!e.relatedTarget || !open.current) return;
        setTimeout(() => { if (!within.current && open.current) picker.current?.closeCalendar?.(); });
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
        className="raval-calendar"
        value={current}
        // the picker opens no calendar while disabled; the input says so itself
        disabled={disabled}
        format={withTime ? "YYYY/MM/DD HH:mm" : "YYYY/MM/DD"}
        plugins={withTime ? [<TimePicker key="t" position="bottom" hideSeconds />] : []}
        // the picker's text (Persian digits as it shows them), its opening on focus and its parsing of what is typed
        render={(text: string, openCalendar: () => void, typing: (e: ChangeEvent) => void) => (
          <Input ref={ref} id={id} value={text} onFocus={openCalendar} onChange={typing} disabled={disabled} placeholder={placeholder}
            status={status} autoComplete="off" {...aria} />
        )}
        containerStyle={{ width: "100%" }}
        minDate={minDate ? valueObject(minDate, withTime) ?? undefined : undefined}
        maxDate={maxDate ? valueObject(maxDate, withTime) ?? undefined : undefined}
        onOpenPickNewDate={false}
        onOpen={() => {
          open.current = true;
          setLayer(layerAbove(box.current, token.zIndexPopupBase));
        }}
        onClose={() => {
          open.current = false;
          if (!refused.current) return;
          refused.current = false;
          setGeneration((g) => g + 1);
        }}
        onChange={(d: any, options?: { isTyping?: boolean; input?: HTMLElement }) => {
          const typed = options?.isTyping ? typedText(options.input) ?? "" : undefined;
          const next = pickedValue(d, withTime, typed);
          refused.current = next === undefined;
          if (next !== undefined && next !== (value ?? null)) onChange?.(next);
        }}
      />
    </div>
  );
}
