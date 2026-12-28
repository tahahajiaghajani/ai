// Jalali date (and date-time) input of form fields: the shared components/JalaliDateInput (value "yyyy-mm-dd" for
// dates, a UTC instant for date-times; only the display is Jalali). It no longer keeps its own copy of the picker:
// focusing must not fill in today and typing must commit only whole dates, in form fields as everywhere else.
import type { ComponentProps } from "react";
import * as DatePickerModule from "react-multi-date-picker";
import { JalaliDateInput } from "@/components/JalaliDateInput";

/*
 * Compatibility shim: with some bundler interops `import X from "react-multi-date-picker"` yields the CommonJS exports
 * object instead of the DatePicker, which makes React throw "element type is invalid" wherever a module renders that
 * import directly. The real export is a forwardRef object; giving the exports object the same forwardRef identity makes
 * it render as the DatePicker. Idempotent, and inert when every importer unwraps the module (as JalaliDateInput does).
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

/** The shared input with all it takes (inside a Form.Item also the item's id, ref and status). */
export function JalaliInput(props: ComponentProps<typeof JalaliDateInput>) {
  return <JalaliDateInput {...props} />;
}
