// A time of day as forms and document columns keep it ("HH:mm"), in 24 hours whatever the browser's language: an
// <input type="time"> follows the browser («04:00 PM» in an English one). AntD's TimePicker, left to right, typed into a
// mask (digits fill the hour, then the minute; the arrows step them) or picked from its two columns. Digits typed on a
// Persian keyboard count as their Latin ones. The value stays the text it was: validateForm and the server check it as
// before, and a stored "HH:mm:ss" shows its hour and minute and is kept until the person picks another time.
import { useMemo, type KeyboardEvent } from "react";
import { ConfigProvider, TimePicker } from "antd";
import dayjs, { type Dayjs } from "dayjs";
import { enDigits } from "@/lib/persian";

const TIME = /^([01]\d|2[0-3]):([0-5]\d)(?::([0-5]\d))?$/;

/** A stored time as the picker's value (on a day no clock changes on); null for anything else. */
export function timeValue(v: unknown): Dayjs | null {
  const m = typeof v === "string" ? TIME.exec(enDigits(v).trim()) : null;
  return m ? dayjs(new Date(2000, 0, 1, +m[1], +m[2], m[3] ? +m[3] : 0)) : null;
}

/** The mask takes Latin digits only: a Persian or Arabic-Indic one is typed again as its Latin digit. */
function latinDigits(e: KeyboardEvent<HTMLElement>) {
  const latin = enDigits(e.key);
  if (latin === e.key || !/^\d$/.test(latin)) return;
  e.preventDefault();
  e.stopPropagation();
  e.target.dispatchEvent(new window.KeyboardEvent("keydown", { key: latin, bubbles: true, cancelable: true }));
}

export function TimeInput({ value, onChange, disabled, placeholder, id }: {
  value: unknown;
  onChange: (v: string | null) => void;
  disabled?: boolean;
  placeholder?: string;
  id?: string;
}) {
  const picked = useMemo(() => timeValue(value), [value]);
  return (
    <div className="raval-time-input" style={{ display: "contents" }} onKeyDownCapture={latinDigits}>
      <ConfigProvider direction="ltr">
        <TimePicker
          id={id}
          format={{ format: "HH:mm", type: "mask" }}
          value={picked}
          onChange={(t) => onChange(t ? t.format("HH:mm") : null)}
          disabled={disabled}
          placeholder={placeholder}
          needConfirm={false}
          showNow={false}
          // the page's right-to-left direction is inherited (AntD's left-to-right look only drops its -rtl classes)
          style={{ width: "100%", direction: "ltr" }}
          styles={{ popup: { root: { direction: "ltr" } } }}
        />
      </ConfigProvider>
    </div>
  );
}
