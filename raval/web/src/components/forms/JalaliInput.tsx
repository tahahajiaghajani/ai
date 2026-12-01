// Jalali date (and date-time) input of form fields. Same value format as components/JalaliDateInput
// ("yyyy-mm-dd" for dates, a UTC instant for date-times; only the display is Jalali), but it unwraps the CommonJS
// default exports of react-multi-date-picker: with the current bundler `import X from` that package yields the
// exports object instead of the component, which makes React throw "element type is invalid".
import * as DatePickerModule from "react-multi-date-picker";
import * as TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import persian from "react-date-object/calendars/persian";
import persian_fa from "react-date-object/locales/persian_fa";

/** The component behind any number of `default` wrappers (ESM namespace → CJS exports → component). */
function unwrap<T>(m: unknown): T {
  let x: any = m;
  for (let i = 0; i < 3 && x && typeof x === "object" && "default" in x; i++) x = x.default;
  return x as T;
}

/*
 * Compatibility shim — wanted core change: components/JalaliDateInput.tsx should unwrap its default import the way
 * this file does. With the current bundler that core component receives react-multi-date-picker's CommonJS exports
 * object instead of the DatePicker, so every core screen with a date input (PermissionsPanel → «افزودن دسترسی» …)
 * throws "element type is invalid". The real export is a forwardRef object; giving the exports object the same
 * forwardRef identity makes it render as the DatePicker. Idempotent, and inert once the core import is fixed.
 */
const cjsExports: any = (DatePickerModule as any).default;
const realPicker: any = cjsExports?.default;
if (cjsExports && typeof cjsExports === "object" && realPicker && typeof realPicker === "object" && realPicker.$$typeof && !cjsExports.$$typeof) {
  try {
    cjsExports.$$typeof = realPicker.$$typeof;
    cjsExports.render = realPicker.render;
  } catch {
    /* a frozen module object: nothing to patch */
  }
}

const DatePicker = unwrap<React.ComponentType<any>>(DatePickerModule);
const TimePicker = unwrap<React.ComponentType<any>>(TimePickerModule);
// the date class is a named export of the same package (on the namespace or on its CommonJS exports object)
const DateObject: any = (DatePickerModule as any).DateObject ?? (DatePickerModule as any).default?.DateObject;
const calendar = unwrap<any>(persian);
const locale = unwrap<any>(persian_fa);

export function JalaliInput({ value, onChange, withTime, disabled, placeholder }: {
  value?: string | null;
  onChange?: (v: string | null) => void;
  withTime?: boolean;
  disabled?: boolean;
  placeholder?: string;
}) {
  const date = value ? new Date(withTime ? value : value + "T00:00:00") : null;
  const current = date && !isNaN(date.getTime()) && DateObject ? new DateObject({ date, calendar, locale }) : null;
  return (
    <DatePicker
      calendar={calendar}
      locale={locale}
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
