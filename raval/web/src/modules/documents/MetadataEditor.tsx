// Typed editor of a library's metadata columns (the form schema's field types). It does not use FormRenderer for
// now: the shared JalaliDateInput breaks in production builds (the CommonJS default export of
// react-multi-date-picker arrives as a module object under the bundler's Node-mode interop), so dates use the
// interop-safe picker below. Values keep FormRenderer's shapes (dates "yyyy-mm-dd", people as {type, id, name}).
import { Form, Input, InputNumber, Radio, Rate, Select, Switch } from "antd";
import DatePickerModule, { DateObject } from "react-multi-date-picker";
import TimePickerModule from "react-multi-date-picker/plugins/time_picker";
import persian from "react-date-object/calendars/persian";
import persian_fa from "react-date-object/locales/persian_fa";
import { PrincipalPicker } from "@/components/PrincipalPicker";
import { enDigits } from "@/lib/persian";
import { metaText } from "./bits";
import type { ColumnDef } from "./types";

/** CommonJS modules with exports.default reach us either as the export or as the module object. */
function unwrap<T>(m: T): T {
  const x = m as any;
  return x && typeof x === "object" && "default" in x ? x.default : m;
}
const DatePicker = unwrap(DatePickerModule);
const TimePicker = unwrap(TimePickerModule);

export function JalaliPicker({ value, onChange, withTime, disabled }: { value?: string | null; onChange?: (v: string | null) => void; withTime?: boolean; disabled?: boolean }) {
  const current = value ? new DateObject({ date: new Date(withTime ? value : value + "T00:00:00"), calendar: persian, locale: persian_fa }) : null;
  return (
    <DatePicker
      calendar={persian}
      locale={persian_fa}
      calendarPosition="bottom-right"
      value={current}
      disabled={disabled}
      format={withTime ? "YYYY/MM/DD HH:mm" : "YYYY/MM/DD"}
      plugins={withTime ? [<TimePicker key="t" position="bottom" hideSeconds />] : []}
      inputClass="ant-input"
      style={{ width: "100%", height: 32 }}
      containerStyle={{ width: "100%" }}
      onChange={(d: any) => {
        if (!d) return onChange?.(null);
        const js: Date = d.toDate();
        if (withTime) onChange?.(js.toISOString());
        else onChange?.(`${js.getFullYear()}-${String(js.getMonth() + 1).padStart(2, "0")}-${String(js.getDate()).padStart(2, "0")}`);
      }}
    />
  );
}

const LTR = ["email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode"];

function Field({ col, value, onChange }: { col: ColumnDef; value: any; onChange: (v: any) => void }) {
  const options = (col.options ?? []).map((o) => ({ value: o.value, label: o.label }));
  switch (col.type) {
    case "textarea": return <Input.TextArea rows={3} value={value ?? ""} onChange={(e) => onChange(e.target.value)} />;
    case "number":
    case "currency":
    case "percent":
      return <InputNumber style={{ width: "100%" }} value={value ?? null} onChange={(v) => onChange(v)} addonAfter={col.type === "currency" ? "ریال" : col.type === "percent" ? "٪" : undefined} />;
    case "rating": return <Rate value={value ?? 0} onChange={onChange} />;
    case "date": return <JalaliPicker value={value} onChange={onChange} />;
    case "datetime": return <JalaliPicker value={value} onChange={onChange} withTime />;
    case "time": return <Input className="ltr" type="time" value={value ?? ""} onChange={(e) => onChange(e.target.value)} />;
    case "select": return <Select allowClear showSearch optionFilterProp="label" value={value ?? undefined} onChange={onChange} options={options} />;
    case "radio": return <Radio.Group value={value} onChange={(e) => onChange(e.target.value)} options={options} />;
    case "multiselect":
    case "checkboxes":
      return <Select mode="multiple" allowClear optionFilterProp="label" value={value ?? []} onChange={onChange} options={options} />;
    case "checkbox":
    case "switch":
      return <Switch checked={!!value} onChange={onChange} />;
    case "user": return <PrincipalPicker types={["user"]} value={value} onChange={onChange} />;
    case "users": return <PrincipalPicker types={["user"]} multiple value={value ?? []} onChange={onChange} />;
    case "group": return <PrincipalPicker types={["group"]} value={value} onChange={onChange} />;
    case "orgUnit": return <PrincipalPicker types={["org_unit"]} value={value} onChange={onChange} />;
    default:
      return LTR.includes(col.type)
        ? <Input className="ltr" value={value ?? ""} onChange={(e) => onChange(enDigits(e.target.value))} />
        : <Input value={value ?? ""} onChange={(e) => onChange(e.target.value)} />;
  }
}

/** Metadata of a document: read-only values, or editors per column type. */
export function MetadataEditor({ columns, value, onChange, readOnly }: {
  columns: ColumnDef[];
  value: Record<string, any>;
  onChange: (v: Record<string, any>) => void;
  readOnly?: boolean;
}) {
  return (
    <Form layout="vertical" component="div">
      {columns.map((c) => (
        <Form.Item key={c.key} label={c.label} required={c.required} help={c.help ?? undefined}>
          {readOnly ? <div style={{ minHeight: 22 }}>{metaText(c, value[c.key]) || <span className="muted">—</span>}</div>
            : <Field col={c} value={value[c.key]} onChange={(v) => onChange({ ...value, [c.key]: v })} />}
        </Form.Item>
      ))}
    </Form>
  );
}
