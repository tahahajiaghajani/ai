import * as PickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import * as DateObjectModule from "react-date-object";
import * as PersianModule from "react-date-object/calendars/persian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";

// These packages are CommonJS. Depending on the bundler's interop (Vite dev vs. the production build) the default
// import is the component or the whole module.exports object ({ default: … }); unwrap until the real export is
// reached — a plain default import crashes the production build with React error #130.
const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DatePicker = unwrap(PickerModule) as typeof PickerModule.default;
const TimePicker = unwrap(TimePickerModule) as typeof TimePickerModule.default;
const DateObject = unwrap(DateObjectModule) as typeof DateObjectModule.default;
const persian = unwrap(PersianModule);
const persian_fa = unwrap(PersianFaModule);

/**
 * Jalali date (and optional time) input. The value is ISO: "yyyy-mm-dd" for dates, a UTC instant for date-times —
 * the same as the server stores; only the display is Jalali.
 */
export function JalaliDateInput({ value, onChange, withTime, disabled, placeholder }: {
  value?: string | null;
  onChange?: (v: string | null) => void;
  withTime?: boolean;
  disabled?: boolean;
  placeholder?: string;
}) {
  const current = value
    ? new DateObject({ date: new Date(withTime || value.length > 10 ? value : value + "T00:00:00"), calendar: persian, locale: persian_fa })
    : null;
  return (
    <DatePicker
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
      onChange={(d: any) => {
        if (!d) return onChange?.(null);
        const js: Date = d.toDate();
        if (withTime) onChange?.(js.toISOString());
        else {
          const y = js.getFullYear(), m = String(js.getMonth() + 1).padStart(2, "0"), dd = String(js.getDate()).padStart(2, "0");
          onChange?.(`${y}-${m}-${dd}`);
        }
      }}
    />
  );
}
