import { useRef } from "react";
import * as PickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import * as DateObjectModule from "react-date-object";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { fromTehran, tehranInstant, tehranOffset, toGregorian, toJalaali } from "@/lib/jalali";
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
    t = /^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?$/.test(s) ? fromTehran(Date.parse(s.replace(" ", "T") + "Z")) : Date.parse(s);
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
 * Jalali date (and optional time) input. The value is ISO: "yyyy-mm-dd" for dates, a UTC instant for date-times —
 * the same as the server stores; only the display is Jalali (the 33-year arithmetic) in Tehran time. Focusing an empty
 * input leaves it empty (the picker would otherwise fill in today), typing commits only whole dates, and Escape closes
 * the calendar without closing the drawer or dialog around it.
 */
export function JalaliDateInput({ value, onChange, withTime, disabled, placeholder, minDate, maxDate }: {
  value?: string | null;
  onChange?: (v: string | null) => void;
  withTime?: boolean;
  disabled?: boolean;
  placeholder?: string;
  /** earliest and latest days the calendar offers (ISO or a Date), e.g. a validity end no earlier than today */
  minDate?: string | Date;
  maxDate?: string | Date;
}) {
  const picker = useRef<any>(null);
  const open = useRef(false);
  const current = value ? valueObject(value, withTime) : null;
  return (
    <div
      style={{ width: "100%" }}
      onKeyDown={(e) => {
        if (e.key !== "Escape" || !open.current) return;
        e.stopPropagation();
        picker.current?.closeCalendar?.();
      }}
    >
      <DatePicker
        ref={picker}
        calendar={JALALI_CALENDAR as any}
        locale={persian_fa}
        calendarPosition="bottom-right"
        value={current}
        disabled={disabled}
        placeholder={placeholder}
        format={withTime ? "YYYY/MM/DD HH:mm" : "YYYY/MM/DD"}
        plugins={withTime ? [<TimePicker key="t" position="bottom" hideSeconds />] : []}
        inputClass="ant-input"
        style={{ width: "100%", height: 32 }}
        containerStyle={{ width: "100%" }}
        minDate={minDate ? valueObject(minDate, withTime) ?? undefined : undefined}
        maxDate={maxDate ? valueObject(maxDate, withTime) ?? undefined : undefined}
        onOpenPickNewDate={false}
        onOpen={() => { open.current = true; }}
        onClose={() => { open.current = false; }}
        onChange={(d: any, options?: { isTyping?: boolean; input?: HTMLElement }) => {
          const typed = options?.isTyping ? (options.input as HTMLInputElement | undefined)?.value ?? "" : undefined;
          const next = pickedValue(d, withTime, typed);
          if (next !== undefined && next !== (value ?? null)) onChange?.(next);
        }}
      />
    </div>
  );
}
