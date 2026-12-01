import { useRef } from "react";
import * as PickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import * as DateObjectModule from "react-date-object";
import * as PersianModule from "react-date-object/calendars/persian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { enDigits } from "@/lib/persian";

// These packages are CommonJS. Depending on the bundler's interop (Vite dev vs. the production build) the default
// import is the component or the whole module.exports object ({ default: … }); unwrap until the real export is
// reached — a plain default import crashes the production build with React error #130.
const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DatePicker = unwrap(PickerModule) as typeof PickerModule.default;
const TimePicker = unwrap(TimePickerModule) as typeof TimePickerModule.default;
const DateObject = unwrap(DateObjectModule) as typeof DateObjectModule.default;
const persian = unwrap(PersianModule);
const persian_fa = unwrap(PersianFaModule);

/** Years a date may have (Gregorian, ≈ Jalali 1179–1678): the server refuses others too (FormValidator). */
export const MIN_YEAR = 1800;
export const MAX_YEAR = 2299;

/**
 * The value to store for what the picker reports, or undefined to keep the current value. `typed` is the input's text
 * while the person types: only a whole date in the field's format («۱۴۰۵/۰۹/۱۲», «1405/9/12 14:30») that the calendar
 * reads back unchanged is taken — half-typed text and overflowing dates (1405/13/40, «1405/09/101405/09/12» → 2304)
 * never reach the value. Dates picked in the calendar are taken as they are; an empty input clears the value.
 */
export function pickedValue(d: any, withTime: boolean | undefined, typed?: string): string | null | undefined {
  const text = typed === undefined ? undefined : enDigits(typed).trim();
  if (!d) return text ? undefined : null;
  if (!d.isValid) return undefined;
  if (text !== undefined) {
    const m = (withTime ? /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})\s+(\d{1,2}):(\d{2})$/ : /^(\d{4})[/\-.](\d{1,2})[/\-.](\d{1,2})$/).exec(text);
    if (!m) return undefined;
    const [y, mo, day, h, mi] = m.slice(1).map(Number);
    if (d.year !== y || d.month?.number !== mo || d.day !== day) return undefined;
    if (withTime && (d.hour !== h || d.minute !== mi)) return undefined;
  }
  const js: Date = d.toDate();
  if (isNaN(js.getTime()) || js.getFullYear() < MIN_YEAR || js.getFullYear() > MAX_YEAR) return undefined;
  if (withTime) return js.toISOString();
  return `${js.getFullYear()}-${String(js.getMonth() + 1).padStart(2, "0")}-${String(js.getDate()).padStart(2, "0")}`;
}

/**
 * Jalali date (and optional time) input. The value is ISO: "yyyy-mm-dd" for dates, a UTC instant for date-times —
 * the same as the server stores; only the display is Jalali. Focusing an empty input leaves it empty (the picker would
 * otherwise fill in today), typing commits only whole dates, and Escape closes the calendar without closing the
 * drawer or dialog around it.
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
  const toObject = (v: string | Date) => {
    // a Date bound of a date-only input is its day (a minimum of «now» must still allow today)
    const date = typeof v === "string" ? new Date(withTime || v.length > 10 ? v : v + "T00:00:00")
      : withTime ? v : new Date(v.getFullYear(), v.getMonth(), v.getDate());
    return isNaN(date.getTime()) ? null : new DateObject({ date, calendar: persian, locale: persian_fa });
  };
  const current = value ? toObject(value) : null;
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
        calendar={persian}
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
        minDate={minDate ? toObject(minDate) ?? undefined : undefined}
        maxDate={maxDate ? toObject(maxDate) ?? undefined : undefined}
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
