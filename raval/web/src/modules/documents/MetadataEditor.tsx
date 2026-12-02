// Typed editor of a library's metadata columns (the form schema's field types). Values keep FormRenderer's shapes
// (dates "yyyy-mm-dd", date-times a UTC instant, people as {type, id, name}). Dates use the shared JalaliDateInput: it
// unwraps react-multi-date-picker whatever the bundler's interop, leaves an empty date empty on focus, commits only
// whole typed dates and keeps Escape to its calendar (this editor's own copy of the picker did none of that).
import { Form, Input, InputNumber, Radio, Rate, Select, Switch } from "antd";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { PrincipalPicker } from "@/components/PrincipalPicker";
import { enDigits } from "@/lib/persian";
import { metaText } from "./bits";
import type { ColumnDef } from "./types";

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
    case "date": return <JalaliDateInput value={value} onChange={onChange} />;
    case "datetime": return <JalaliDateInput value={value} onChange={onChange} withTime />;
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
