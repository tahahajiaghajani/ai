// Renders a FormSchema (owned by the forms module; process tasks and records use it as is).
// Controlled: `value` is the record data object, `onChange` gets the whole new object (calculated fields included).
import { useEffect, useMemo } from "react";
import { Button, Card, Checkbox, Col, Divider, Form, Input, InputNumber, Radio, Rate, Row, Select, Slider, Space, Switch, Table, Tabs, Typography, Upload } from "antd";
import { DeleteOutlined, PlusOutlined, UploadOutlined } from "@ant-design/icons";
import { api } from "@/app/api";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { PrincipalPicker } from "@/components/PrincipalPicker";
import { tryEval } from "@/lib/expr";
import { faNum, numberToWords, enDigits } from "@/lib/persian";
import { cardBank, validCard, validLegalId, validMobile, validNationalCode, validPostalCode, validSheba } from "@/lib/validators";
import { flattenFields, isContainer, type Component, type FieldComponent, type FieldStates, type FormSchema } from "./schema";

export type FormErrors = Record<string, string>;

interface Props {
  schema: FormSchema;
  value: Record<string, any>;
  onChange?: (v: Record<string, any>) => void;
  fieldStates?: FieldStates;
  readOnly?: boolean;
  errors?: FormErrors;
}

const vars = (data: Record<string, any>, extra?: Record<string, any>) => ({ ...data, ...extra });

/** Applies `calc` expressions until values settle (calc fields may depend on each other). */
export function applyCalcs(schema: FormSchema, data: Record<string, any>): Record<string, any> {
  const calcs = flattenFields(schema.components).filter((f) => f.calc);
  if (calcs.length === 0) return data;
  let next = { ...data };
  for (let pass = 0; pass < 3; pass++) {
    let changed = false;
    for (const f of calcs) {
      const v = tryEval(f.calc, vars(next), null);
      if (JSON.stringify(v) !== JSON.stringify(next[f.key])) {
        next = { ...next, [f.key]: v };
        changed = true;
      }
    }
    if (!changed) break;
  }
  return next;
}

export function fieldMode(f: FieldComponent, data: Record<string, any>, states?: FieldStates, readOnly?: boolean): { visible: boolean; required: boolean; readOnly: boolean } {
  const s = states?.[f.key];
  const visible = s === "hidden" ? false : f.type === "hidden" ? false : f.visibleIf ? !!tryEval(f.visibleIf, vars(data), true) : true;
  const forcedEditable = s === "editable" || s === "required";
  const computed = f.type === "calc" || f.type === "autonumber";
  const ro = !!readOnly || computed || s === "readonly" || (!forcedEditable && (f.readOnlyIf ? !!tryEval(f.readOnlyIf, vars(data), false) : false));
  const required = !ro && visible && (s === "required" || !!f.required || (f.requiredIf ? !!tryEval(f.requiredIf, vars(data), false) : false));
  return { visible, required, readOnly: ro };
}

const empty = (v: unknown) => v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0);

/** Client-side validation (the server validates again with the same rules). */
export function validateForm(schema: FormSchema, data: Record<string, any>, states?: FieldStates): FormErrors {
  const errors: FormErrors = {};
  for (const f of flattenFields(schema.components)) {
    const m = fieldMode(f, data, states);
    if (!m.visible || m.readOnly) continue;
    const v = data[f.key];
    if (m.required && empty(v)) { errors[f.key] = `«${f.label}» لازم است.`; continue; }
    if (empty(v)) continue;
    const err = checkValue(f, v, data);
    if (err) errors[f.key] = err;
  }
  return errors;
}

function checkValue(f: FieldComponent, v: any, data: Record<string, any>): string | null {
  const s = typeof v === "string" ? v : "";
  switch (f.type) {
    case "nationalCode": if (!validNationalCode(v)) return "کد ملی درست نیست."; break;
    case "legalId": if (!validLegalId(v)) return "شناسهٔ ملی درست نیست."; break;
    case "sheba": if (!validSheba(v)) return "شمارهٔ شبا درست نیست."; break;
    case "card": if (!validCard(v)) return "شمارهٔ کارت درست نیست."; break;
    case "mobile": if (!validMobile(v)) return "شمارهٔ همراه درست نیست."; break;
    case "postalCode": if (!validPostalCode(v)) return "کد پستی درست نیست."; break;
    case "email": if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(s)) return "ایمیل درست نیست."; break;
  }
  const val = f.validation;
  if (!val) return null;
  const n = Number(enDigits(String(v)).replace(/[,٬]/g, ""));
  if (val.min !== undefined && isFinite(n) && n < val.min) return `حداقل ${faNum(val.min)} است.`;
  if (val.max !== undefined && isFinite(n) && n > val.max) return `حداکثر ${faNum(val.max)} است.`;
  if (val.minLength !== undefined && s.length < val.minLength) return `دست‌کم ${faNum(val.minLength)} نویسه لازم است.`;
  if (val.maxLength !== undefined && s.length > val.maxLength) return `حداکثر ${faNum(val.maxLength)} نویسه مجاز است.`;
  if (val.pattern && s && !new RegExp(val.pattern).test(enDigits(s))) return val.patternMessage ?? "قالب مقدار درست نیست.";
  if (val.expr && !tryEval(val.expr, vars(data, { value: v }), true)) return val.exprMessage ?? "مقدار پذیرفته نیست.";
  return null;
}

export function FormRenderer({ schema, value, onChange, fieldStates, readOnly, errors }: Props) {
  const data = value ?? {};
  const set = (key: string, v: unknown) => onChange?.(applyCalcs(schema, { ...data, [key]: v }));
  useEffect(() => {
    // defaults and calculations on first render
    const withDefaults = { ...data };
    let changed = false;
    for (const f of flattenFields(schema.components)) {
      if (withDefaults[f.key] === undefined && f.default !== undefined) { withDefaults[f.key] = f.default; changed = true; }
    }
    const calc = applyCalcs(schema, withDefaults);
    if (changed || JSON.stringify(calc) !== JSON.stringify(data)) onChange?.(calc);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [schema]);
  return (
    <Form layout="vertical" component="div">
      <Nodes list={schema.components} data={data} set={set} states={fieldStates} readOnly={readOnly} errors={errors} />
    </Form>
  );
}

function Nodes({ list, ...p }: { list: Component[]; data: Record<string, any>; set: (k: string, v: unknown) => void; states?: FieldStates; readOnly?: boolean; errors?: FormErrors }) {
  return (
    <>
      {list.map((c) => {
        if (isContainer(c)) {
          if (c.visibleIf && !tryEval(c.visibleIf, p.data, true)) return null;
          if (c.type === "section")
            return (
              <Card key={c.key} size="small" title={c.label} style={{ marginBottom: 12 }}>
                <Nodes list={c.components} {...p} />
              </Card>
            );
          if (c.type === "columns")
            return (
              <Row key={c.key} gutter={12}>
                {c.columns.map((col, i) => (
                  <Col key={i} xs={24} md={col.width || Math.floor(24 / c.columns.length)}>
                    <Nodes list={col.components} {...p} />
                  </Col>
                ))}
              </Row>
            );
          return <Tabs key={c.key} items={c.tabs.map((t) => ({ key: t.key, label: t.label, children: <Nodes list={t.components} {...p} /> }))} />;
        }
        return <Field key={c.key} f={c as FieldComponent} {...p} />;
      })}
    </>
  );
}

function Field({ f, data, set, states, readOnly, errors }: { f: FieldComponent; data: Record<string, any>; set: (k: string, v: unknown) => void; states?: FieldStates; readOnly?: boolean; errors?: FormErrors }) {
  const mode = fieldMode(f, data, states, readOnly);
  if (f.type === "divider") return <Divider>{f.label}</Divider>;
  if (f.type === "html") return <Typography.Paragraph>{f.content ?? f.label}</Typography.Paragraph>;
  if (!mode.visible) return null;
  const v = data[f.key];
  return (
    <Form.Item label={f.label} required={mode.required} help={errors?.[f.key] ?? f.help} validateStatus={errors?.[f.key] ? "error" : undefined}>
      <Input_ f={f} v={v} data={data} onChange={(x) => set(f.key, x)} disabled={mode.readOnly} />
    </Form.Item>
  );
}

const ltr = { direction: "ltr" as const, textAlign: "left" as const };

function Input_({ f, v, data, onChange, disabled }: { f: FieldComponent; v: any; data: Record<string, any>; onChange: (v: unknown) => void; disabled: boolean }) {
  const options = useMemo(() => f.options ?? [], [f.options]);
  switch (f.type) {
    case "textarea": return <Input.TextArea rows={4} value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
    case "richtext": return <Input.TextArea rows={6} value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} />;
    case "number": case "percent":
      return <InputNumber style={{ width: "100%" }} value={v} onChange={onChange} disabled={disabled} precision={f.decimals} addonAfter={f.type === "percent" ? "٪" : undefined} />;
    case "currency":
      return (
        <>
          <InputNumber style={{ width: "100%" }} value={v} onChange={onChange} disabled={disabled} addonAfter="ریال"
            formatter={(x) => (x === undefined || x === null || x === "" ? "" : String(x).replace(/\B(?=(\d{3})+(?!\d))/g, ","))}
            parser={(x) => Number(enDigits(x ?? "").replace(/[,٬]/g, "")) as any} />
          {f.showWords !== false && v ? <Typography.Text type="secondary" style={{ fontSize: 12 }}>{numberToWords(v)} ریال</Typography.Text> : null}
        </>
      );
    case "email": case "mobile": case "phone": case "nationalCode": case "legalId": case "postalCode":
      return <Input style={ltr} value={v ?? ""} onChange={(e) => onChange(enDigits(e.target.value))} disabled={disabled} placeholder={f.placeholder} />;
    case "sheba":
      return <Input style={ltr} addonBefore="IR" value={(v ?? "").replace(/^IR/i, "")} onChange={(e) => onChange("IR" + enDigits(e.target.value).replace(/\D/g, ""))} disabled={disabled} maxLength={24} />;
    case "card":
      return (
        <>
          <Input style={ltr} value={v ?? ""} onChange={(e) => onChange(enDigits(e.target.value).replace(/\D/g, ""))} disabled={disabled} maxLength={16} />
          {validCard(v) && cardBank(v) && <Typography.Text type="secondary" style={{ fontSize: 12 }}>بانک {cardBank(v)}</Typography.Text>}
        </>
      );
    case "date": return <JalaliDateInput value={v} onChange={onChange} disabled={disabled} />;
    case "datetime": return <JalaliDateInput value={v} onChange={onChange} disabled={disabled} withTime />;
    case "time": return <Input style={ltr} type="time" value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} />;
    case "select": return <Select value={v} onChange={onChange} disabled={disabled} options={options} allowClear showSearch optionFilterProp="label" placeholder={f.placeholder} />;
    case "multiselect": return <Select mode="multiple" value={v ?? []} onChange={onChange} disabled={disabled} options={options} optionFilterProp="label" />;
    case "radio": return <Radio.Group value={v} onChange={(e) => onChange(e.target.value)} disabled={disabled} options={options} />;
    case "checkboxes": return <Checkbox.Group value={v ?? []} onChange={onChange} disabled={disabled} options={options} />;
    case "checkbox": return <Checkbox checked={!!v} onChange={(e) => onChange(e.target.checked)} disabled={disabled} />;
    case "switch": return <Switch checked={!!v} onChange={onChange} disabled={disabled} />;
    case "rating": return <Rate value={v ?? 0} onChange={onChange} disabled={disabled} />;
    case "slider": return <Slider value={v ?? 0} onChange={onChange} disabled={disabled} min={f.validation?.min ?? 0} max={f.validation?.max ?? 100} />;
    case "user": return <PrincipalPicker types={["user"]} value={v} onChange={onChange} />;
    case "users": return <PrincipalPicker types={["user"]} multiple value={v ?? []} onChange={onChange} />;
    case "group": return <PrincipalPicker types={["group"]} value={v} onChange={onChange} />;
    case "orgUnit": return <PrincipalPicker types={["org_unit"]} value={v} onChange={onChange} />;
    case "file": case "files": case "image": case "signature":
      return <FilesInput multiple={f.type === "files"} value={v} onChange={onChange} disabled={disabled} accept={f.accept ?? (f.type === "image" || f.type === "signature" ? "image/*" : undefined)} />;
    case "grid": return <Grid f={f} v={v ?? []} onChange={onChange} disabled={disabled} data={data} />;
    case "calc": case "autonumber":
      return <Input value={typeof v === "number" ? faNum(v) : v ?? ""} disabled />;
    case "lookup": return <Input value={typeof v === "object" ? v?.label ?? "" : v ?? ""} disabled={disabled} onChange={(e) => onChange(e.target.value)} />;
    default: return <Input value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
  }
}

function FilesInput({ value, onChange, multiple, disabled, accept }: { value: any; onChange: (v: unknown) => void; multiple: boolean; disabled: boolean; accept?: string }) {
  const list: any[] = Array.isArray(value) ? value : value ? [value] : [];
  return (
    <Upload
      accept={accept}
      multiple={multiple}
      disabled={disabled}
      fileList={list.map((x) => ({ uid: x.id, name: x.name, status: "done" as const, url: api.fileUrl(x.id) }))}
      customRequest={async ({ file, onSuccess, onError }) => {
        try {
          const [up] = await api.upload([file as File]);
          const item = { id: up.id, name: up.name, size: up.size, contentType: up.contentType };
          onChange(multiple ? [...list, item] : item);
          onSuccess?.(up);
        } catch (e: any) {
          onError?.(e);
        }
      }}
      onRemove={(file) => { const rest = list.filter((x) => x.id !== file.uid); onChange(multiple ? rest : null); }}
    >
      {!disabled && (multiple || list.length === 0) && <Button icon={<UploadOutlined />}>انتخاب فایل</Button>}
    </Upload>
  );
}

function Grid({ f, v, onChange, disabled, data }: { f: FieldComponent; v: any[]; onChange: (v: unknown) => void; disabled: boolean; data: Record<string, any> }) {
  const cols = f.components ?? [];
  const setRow = (i: number, key: string, x: unknown) => {
    const rows = v.map((r, j) => (j === i ? { ...r, [key]: x } : r));
    // per-row calculations see the row's own values
    onChange(rows.map((r) => {
      let row = { ...r };
      for (const c of cols) if (c.calc) row = { ...row, [c.key]: tryEval(c.calc, { ...data, ...row, row }, null) };
      return row;
    }));
  };
  const totals = f.totals ?? [];
  return (
    <>
      <Table
        size="small"
        pagination={false}
        rowKey={(_, i) => String(i)}
        dataSource={v}
        scroll={{ x: true }}
        columns={[
          ...cols.map((c) => ({
            title: c.label,
            key: c.key,
            render: (_: any, row: any, i: number) => <Input_ f={c} v={row?.[c.key]} data={{ ...data, ...row }} onChange={(x) => setRow(i, c.key, x)} disabled={disabled || c.type === "calc"} />,
          })),
          ...(disabled ? [] : [{ title: "", key: "_x", width: 40, render: (_: any, __: any, i: number) => <Button type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(v.filter((_, j) => j !== i))} /> }]),
        ]}
        summary={() => totals.length > 0 ? (
          <Table.Summary.Row>
            {cols.map((c, i) => (
              <Table.Summary.Cell key={c.key} index={i}>
                {totals.includes(c.key) ? <b>{faNum(v.reduce((s, r) => s + (Number(r?.[c.key]) || 0), 0))}</b> : i === 0 ? "جمع" : null}
              </Table.Summary.Cell>
            ))}
          </Table.Summary.Row>
        ) : null}
      />
      {!disabled && (!f.maxRows || v.length < f.maxRows) && (
        <Space style={{ marginTop: 8 }}>
          <Button size="small" icon={<PlusOutlined />} onClick={() => onChange([...v, {}])}>ردیف</Button>
        </Space>
      )}
    </>
  );
}
