import DatePicker, { DateObject } from "react-multi-date-picker";
import TimePicker from "react-multi-date-picker/plugins/time_picker";
import persian from "react-date-object/calendars/persian";
import persian_fa from "react-date-object/locales/persian_fa";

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
  const current = value ? new DateObject({ date: new Date(withTime ? value : value + "T00:00:00"), calendar: persian, locale: persian_fa }) : null;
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
