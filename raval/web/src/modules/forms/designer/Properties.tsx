import { useEffect, useRef, useState } from "react";
import { Alert, Button, Checkbox, Divider, Drawer, Empty, Input, InputNumber, Radio, Select, Space, Table, Tabs, Typography, type InputRef } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EditOutlined, PlusOutlined } from "@ant-design/icons";
import { SETTLE_EVENT } from "@/app/shortcuts";
import { FieldInput } from "@/components/forms/FormRenderer";
import {
  CHOICE_TYPES, COMPUTED_TYPES, CONTAINER_LABELS, FIELD_TYPE_LABELS, FILE_TYPES, filledBy, flattenFields, isContainer, isListField, KEY_PATTERN,
  NUMERIC_TYPES, RESERVED_KEYS, SCALAR_TYPES, takesDefaultExpr,
  type Component, type FieldComponent, type FieldType, type FormSchema, type Validation,
} from "@/components/forms/schema";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { AccessEditor, ExpressionInput, FillEditor, OptionsEditor, SourceEditor } from "./editors";
import { conditionFieldsOf } from "./RulesEditors";

const Label = ({ children }: { children: React.ReactNode }) => <div className="muted" style={{ fontSize: 12, marginTop: 8 }}>{children}</div>;

/** Drops undefined/empty values so the JSON stays small. */
function tidy<T extends object>(o: T): T {
  const out: any = {};
  for (const [k, v] of Object.entries(o)) {
    if (v === undefined || v === null || v === "") continue;
    if (typeof v === "object" && !Array.isArray(v) && Object.keys(v).length === 0) continue;
    out[k] = v;
  }
  return out;
}

/** Ready default expressions of a field type: the person, their unit, today (the server evaluates them for whoever creates
 *  the record). */
function defaultPicks(type: FieldType): { label: string; expr: string }[] {
  const text = ["text", "textarea", "hidden"].includes(type);
  return [
    ...(type === "user" ? [{ label: "من", expr: "currentUser()" }] : type === "users" ? [{ label: "من", expr: "[currentUser()]" }] : text ? [{ label: "نام من", expr: "currentUser().name" }] : []),
    ...(type === "orgUnit" ? [{ label: "واحد من", expr: "currentUnit()" }] : text ? [{ label: "نام واحد من", expr: "currentUnit().name" }] : []),
    ...(type === "date" ? [{ label: "امروز", expr: "today()" }] : type === "datetime" ? [{ label: "اکنون", expr: "now()" }] : []),
  ];
}

const DEFAULT_TYPES: FieldType[] = ["text", "textarea", "number", "currency", "percent", "email", "mobile", "phone", "date", "datetime", "time", "select", "radio", "multiselect", "checkboxes", "checkbox", "switch", "rating", "slider", "hidden"];

export function Properties({ schema, comp, onChange, onRename, onRemove, keys }: {
  schema: FormSchema;
  comp?: Component;
  onChange: (c: Component) => void;
  onRename: (oldKey: string, c: Component) => void;
  onRemove: () => void;
  keys: Set<string>;
}) {
  if (!comp) return <Empty description="جزئی از بوم را انتخاب کنید" style={{ marginTop: 48 }} />;
  return (
    <div>
      <Space style={{ width: "100%", justifyContent: "space-between", marginBottom: 8 }}>
        <Typography.Text strong>{isContainer(comp) ? CONTAINER_LABELS[comp.type] : FIELD_TYPE_LABELS[(comp as FieldComponent).type]}</Typography.Text>
        <Button size="small" danger icon={<DeleteOutlined />} onClick={onRemove}>حذف</Button>
      </Space>
      <KeyInput value={comp.key} keys={keys} onCommit={(key) => onRename(comp.key, { ...comp, key } as Component)} />
      {isContainer(comp)
        ? <ContainerProps schema={schema} comp={comp} onChange={onChange} />
        : <FieldProps schema={schema} f={comp as FieldComponent} onChange={(f) => onChange(f)} />}
    </div>
  );
}

/** A unique field's combination with other fields, the records it is unique among and its message (server: RecordStore.CheckUnique). */
function UniqueExtras({ schema, f, set }: { schema: FormSchema; f: FieldComponent; set: (patch: Partial<FieldComponent>) => void }) {
  const partners = flattenFields(schema.components).filter((x) => x.key !== f.key && SCALAR_TYPES.includes(x.type) && !isListField(x));
  return (
    <div style={{ width: "100%" }}>
      <Label>یکتا همراه با (ترکیب فیلدها)</Label>
      <Select mode="multiple" size="small" style={{ width: "100%" }} value={f.uniqueWith ?? []} placeholder="فقط همین فیلد" optionFilterProp="label"
        options={partners.map((x) => ({ value: x.key, label: x.label || x.key }))} onChange={(v: string[]) => set({ uniqueWith: v.length ? v : undefined })} />
      <Label>فقط میان رکوردهایی که…</Label>
      <ConditionBuilder fields={conditionFieldsOf(schema)} value={f.uniqueWhere ?? null} onChange={(c) => set({ uniqueWhere: c ?? undefined })} />
      <Label>پیام تکرار</Label>
      <Input size="small" value={f.uniqueMessage ?? ""} placeholder="این مقدار پیش‌تر ثبت شده است." onChange={(e) => set({ uniqueMessage: e.target.value || undefined })} />
    </div>
  );
}

/**
 * A key, renamed once the person leaves the field (or presses Enter): a key it refuses (not a key's form, reserved, taken)
 * gives back the key it had. Ctrl+S (app/shortcuts) leaves the field to save what it holds — but a key it refuses would
 * be thrown away unseen, so the field stays as it is: the text, its error and the focus kept, the save without it.
 */
function KeyInput({ value, keys, onCommit, label = "کلید (لاتین)" }: { value: string; keys: Set<string>; onCommit: (k: string) => void; label?: string }) {
  const [draft, setDraft] = useState(value);
  useEffect(() => setDraft(value), [value]);
  const error = draft === value ? null
    : !KEY_PATTERN.test(draft) ? "با حرف کوچک لاتین شروع شود؛ فقط حرف و عدد لاتین"
    : RESERVED_KEYS.has(draft) ? "این نام رزرو شده است"
    : keys.has(draft) ? "این کلید تکراری است" : null;
  const input = useRef<InputRef>(null);
  const refused = useRef(false);
  refused.current = !!error;
  useEffect(() => {
    const keep = (e: Event) => { if (refused.current && e.target === input.current?.input) e.preventDefault(); };
    document.addEventListener(SETTLE_EVENT, keep);
    return () => document.removeEventListener(SETTLE_EVENT, keep);
  }, []);
  return (
    <>
      <Label>{label}</Label>
      <Input ref={input} className="ltr" size="small" value={draft} status={error ? "error" : undefined} onChange={(e) => setDraft(e.target.value.trim())}
        onBlur={() => { if (!error && draft !== value) onCommit(draft); else setDraft(value); }} onPressEnter={(e) => (e.target as HTMLInputElement).blur()} />
      {error && <Typography.Text type="danger" style={{ fontSize: 12 }}>{error}</Typography.Text>}
    </>
  );
}

function ContainerProps({ schema, comp, onChange }: { schema: FormSchema; comp: Component; onChange: (c: Component) => void }) {
  const fields = flattenFields(schema.components).map((f) => ({ key: f.key, label: f.label }));
  const c = comp as any;
  return (
    <>
      {comp.type === "section" && (
        <>
          <Label>عنوان بخش</Label>
          <Input size="small" value={c.label ?? ""} onChange={(e) => onChange({ ...c, label: e.target.value })} />
          <Checkbox style={{ marginTop: 8 }} checked={!!c.collapsible} onChange={(e) => onChange(tidy({ ...c, collapsible: e.target.checked || undefined }))}>جمع‌شدنی</Checkbox>
        </>
      )}
      {comp.type === "columns" && (
        <>
          <Label>ستون‌ها (پهنا از ۲۴)</Label>
          {c.columns.map((col: any, i: number) => (
            <Space key={i} style={{ marginBottom: 4 }}>
              <span>ستون {i + 1}</span>
              <InputNumber size="small" min={1} max={24} value={col.width} onChange={(w) => onChange({ ...c, columns: c.columns.map((x: any, j: number) => (j === i ? { ...x, width: w ?? 12 } : x)) })} />
              <Button size="small" type="text" danger icon={<DeleteOutlined />} disabled={c.columns.length <= 1 || col.components?.length > 0}
                onClick={() => onChange({ ...c, columns: c.columns.filter((_: any, j: number) => j !== i) })} />
            </Space>
          ))}
          <Button size="small" icon={<PlusOutlined />} onClick={() => onChange({ ...c, columns: [...c.columns, { width: 8, components: [] }] })}>ستون</Button>
        </>
      )}
      {comp.type === "tabs" && (
        <>
          <Label>زبانه‌ها</Label>
          {c.tabs.map((t: any, i: number) => (
            <Space key={t.key} style={{ marginBottom: 4 }}>
              <Input size="small" value={t.label} style={{ width: 150 }} onChange={(e) => onChange({ ...c, tabs: c.tabs.map((x: any, j: number) => (j === i ? { ...x, label: e.target.value } : x)) })} />
              <span className="ltr muted" style={{ fontSize: 11 }}>{t.key}</span>
              <Button size="small" type="text" danger icon={<DeleteOutlined />} disabled={c.tabs.length <= 1 || t.components?.length > 0}
                onClick={() => onChange({ ...c, tabs: c.tabs.filter((_: any, j: number) => j !== i) })} />
            </Space>
          ))}
          <Button size="small" icon={<PlusOutlined />} onClick={() => {
            let n = c.tabs.length + 1;
            while (c.tabs.some((t: any) => t.key === `tab${n}`)) n++;
            onChange({ ...c, tabs: [...c.tabs, { key: `tab${n}`, label: `زبانهٔ ${n}`, components: [] }] });
          }}>زبانه</Button>
        </>
      )}
      <Label>شرط نمایش (اختیاری)</Label>
      <ExpressionInput value={c.visibleIf} fields={fields} placeholder="amount > 1000000" onChange={(visibleIf) => onChange(tidy({ ...c, visibleIf }))} />
    </>
  );
}

function FieldProps({ schema, f, onChange, inGrid }: { schema: FormSchema; f: FieldComponent; onChange: (f: FieldComponent) => void; inGrid?: boolean }) {
  const set = (patch: Partial<FieldComponent>) => onChange(tidy({ ...f, ...patch }));
  const setVal = (patch: Partial<Validation>) => {
    const v = tidy({ ...(f.validation ?? {}), ...patch });
    set({ validation: Object.keys(v).length ? v : undefined });
  };
  const fields = flattenFields(schema.components).filter((x) => x.key !== f.key).map((x) => ({ key: x.key, label: x.label }));
  const choice = CHOICE_TYPES.includes(f.type);
  const numeric = NUMERIC_TYPES.includes(f.type);
  const textual = ["text", "textarea", "richtext", "email", "phone"].includes(f.type);
  const isList = isListField(f);
  const extraVars = inGrid ? ["row"] : [];
  const filler = inGrid ? undefined : filledBy(schema).get(f.key);
  const items = [
    {
      key: "general",
      label: "عمومی",
      children: (
        <>
          <Label>عنوان</Label>
          <Input size="small" value={f.label} onChange={(e) => onChange({ ...f, label: e.target.value })} />
          {f.type === "html" ? (
            <>
              <Label>متن (HTML ساده: b، i، p، ul، li، a)</Label>
              <Input.TextArea rows={6} value={f.content ?? ""} onChange={(e) => set({ content: e.target.value })} />
            </>
          ) : f.type === "divider" ? null : (
            <>
              <Label>نوع</Label>
              <Select size="small" style={{ width: "100%" }} value={f.type} showSearch optionFilterProp="label"
                options={(Object.keys(FIELD_TYPE_LABELS) as FieldType[]).filter((t) => !inGrid || !["grid", "html", "divider", "autonumber", "lookup"].includes(t)).map((t) => ({ value: t, label: FIELD_TYPE_LABELS[t] }))}
                onChange={(type: FieldType) => set({
                  type, options: CHOICE_TYPES.includes(type) ? f.options ?? [{ value: "o1", label: "گزینهٔ ۱" }] : undefined, default: undefined,
                  multiple: type === "lookup" ? f.multiple : undefined, fill: type === "lookup" ? f.fill : undefined,
                })} />
              {filler && (
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  از رکوردی که «{flattenFields(schema.components).find((x) => x.key === filler)?.label ?? filler}» انتخاب می‌کند پر می‌شود (فقط‌خواندنی).
                </Typography.Text>
              )}
              <Label>راهنما (زیر فیلد)</Label>
              <Input size="small" value={f.help ?? ""} onChange={(e) => set({ help: e.target.value })} />
              {!COMPUTED_TYPES.includes(f.type) && f.type !== "hidden" && (
                <>
                  <Label>متن جانشین</Label>
                  <Input size="small" value={f.placeholder ?? ""} onChange={(e) => set({ placeholder: e.target.value })} />
                  <Checkbox style={{ marginTop: 8 }} checked={!!f.required} onChange={(e) => set({ required: e.target.checked || undefined })}>
                    {f.type === "checkbox" ? "باید تیک بخورد (الزامی)" : "الزامی"}
                  </Checkbox>
                </>
              )}
              {DEFAULT_TYPES.includes(f.type) && (
                <>
                  <Label>مقدار پیش‌فرض</Label>
                  <FieldInput f={{ ...f, required: false, optionsSource: undefined }} v={f.default} disabled={false} path={f.key}
                    onChange={(v) => set({ default: v === "" || v === null || (Array.isArray(v) && v.length === 0) ? undefined : v })} />
                </>
              )}
              {!inGrid && takesDefaultExpr(f.type) && (
                <>
                  <Label>پیش‌فرض با عبارت (برای ثبت‌کننده، هنگام ثبت)</Label>
                  {defaultPicks(f.type).length > 0 && (
                    <Space size={4} wrap style={{ marginBottom: 4 }}>
                      {defaultPicks(f.type).map((q) => (
                        <Button key={q.expr} size="small" type={f.defaultExpr === q.expr ? "primary" : "default"} onClick={() => set({ defaultExpr: q.expr })}>{q.label}</Button>
                      ))}
                    </Space>
                  )}
                  <ExpressionInput value={f.defaultExpr} fields={fields} placeholder="currentUser()" onChange={(defaultExpr) => set({ defaultExpr })} />
                </>
              )}
              {!inGrid && (
                <>
                  <Label>پهنا (از ۲۴؛ کنار هم‌چیدن فیلدها)</Label>
                  <InputNumber size="small" min={1} max={24} value={f.width} placeholder="24" onChange={(w) => set({ width: w ?? undefined })} />
                </>
              )}
              {!inGrid && (f.type === "user" || f.type === "users") && (
                <Checkbox style={{ marginTop: 8 }} checked={!!f.responsible} onChange={(e) => set({ responsible: e.target.checked || undefined })}>
                  مسئول (افراد این فیلد رکورد را دنبال می‌کنند و از تغییرها و نظرها اعلان می‌گیرند)
                </Checkbox>
              )}
              {(f.type === "number" || f.type === "percent") && (
                <><Label>تعداد اعشار</Label><InputNumber size="small" min={0} max={10} value={f.decimals} onChange={(d) => set({ decimals: d ?? undefined })} /></>
              )}
              {f.type === "currency" && (
                <Checkbox style={{ marginTop: 8 }} checked={f.showWords !== false} onChange={(e) => set({ showWords: e.target.checked ? undefined : false })}>نمایش مبلغ به حروف</Checkbox>
              )}
              {FILE_TYPES.includes(f.type) && (
                <>
                  <Label>نوع‌های مجاز (مثل ‎.pdf,.jpg یا image/*)</Label>
                  <Input size="small" className="ltr" value={f.accept ?? ""} onChange={(e) => set({ accept: e.target.value })} />
                  <Label>حداکثر حجم (مگابایت)</Label>
                  <InputNumber size="small" min={0.1} value={f.maxSizeMb} onChange={(m) => set({ maxSizeMb: m ?? undefined })} />
                </>
              )}
            </>
          )}
        </>
      ),
    },
    ...(choice ? [{
      key: "options",
      label: "گزینه‌ها",
      children: (
        <>
          <Radio.Group size="small" value={f.optionsSource ? "source" : "static"} style={{ marginBottom: 8 }}
            onChange={(e) => set(e.target.value === "source" ? { optionsSource: { type: "form", formKey: "", valueField: "", labelField: "" }, options: undefined } : { optionsSource: undefined, options: [{ value: "o1", label: "گزینهٔ ۱" }] })}
            options={[{ value: "static", label: "فهرست ثابت" }, { value: "source", label: "از فرم دیگر" }]} optionType="button" />
          {f.optionsSource
            ? <SourceEditor value={f.optionsSource} schema={schema} selfKey={f.key} onChange={(optionsSource) => set({ optionsSource })} />
            : <OptionsEditor value={f.options ?? []} onChange={(options) => set({ options })} />}
        </>
      ),
    }] : []),
    ...(f.type === "lookup" ? [{
      key: "source",
      label: "منبع",
      children: (
        <>
          <SourceEditor value={f.optionsSource ?? { type: "form", formKey: "", valueField: "", labelField: "" }} schema={schema} selfKey={f.key} onChange={(optionsSource) => set({ optionsSource })} />
          <Checkbox style={{ marginTop: 12 }} checked={!!f.multiple}
            onChange={(e) => set(e.target.checked
              ? { multiple: true, fill: undefined, unique: undefined, uniqueWith: undefined, uniqueWhere: undefined, uniqueMessage: undefined, indexed: undefined }
              : { multiple: undefined })}>
            چند رکوردی
          </Checkbox>
          {!f.multiple && (
            <>
              <Label>فیلدهایی که رکورد انتخاب‌شده پر می‌کند</Label>
              <FillEditor lookup={f} schema={schema} value={f.fill} onChange={(fill) => set({ fill })} />
            </>
          )}
        </>
      ),
    }] : []),
    ...(f.type === "grid" ? [{ key: "columns", label: "ستون‌ها", children: <GridColumns schema={schema} f={f} onChange={onChange} /> }] : []),
    ...(!["html", "divider", "hidden", "autonumber"].includes(f.type) ? [{
      key: "rules",
      label: "قواعد",
      children: (
        <>
          {(numeric || isList) && (
            <Space wrap>
              <div><Label>{isList ? "کمترین تعداد" : "حداقل"}</Label><InputNumber size="small" value={f.validation?.min} onChange={(min) => setVal({ min: min ?? undefined })} /></div>
              <div><Label>{isList ? "بیشترین تعداد" : "حداکثر"}</Label><InputNumber size="small" value={f.validation?.max} onChange={(max) => setVal({ max: max ?? undefined })} /></div>
            </Space>
          )}
          {textual && (
            <>
              <Space wrap>
                <div><Label>کمترین طول</Label><InputNumber size="small" min={0} value={f.validation?.minLength} onChange={(minLength) => setVal({ minLength: minLength ?? undefined })} /></div>
                <div><Label>بیشترین طول</Label><InputNumber size="small" min={0} value={f.validation?.maxLength} onChange={(maxLength) => setVal({ maxLength: maxLength ?? undefined })} /></div>
              </Space>
              <Label>الگو (عبارت منظم)</Label>
              <Input size="small" className="ltr" value={f.validation?.pattern ?? ""} placeholder="^[A-Z]{2}\d{6}$" onChange={(e) => setVal({ pattern: e.target.value })} />
              <Label>پیام خطای الگو</Label>
              <Input size="small" value={f.validation?.patternMessage ?? ""} onChange={(e) => setVal({ patternMessage: e.target.value })} />
            </>
          )}
          <Label>قاعدهٔ دلخواه (value مقدار همین فیلد است)</Label>
          <ExpressionInput value={f.validation?.expr} fields={fields} extra={["value", ...extraVars]} placeholder="value <= amount * 0.7" onChange={(expr) => setVal({ expr })} />
          <Label>پیام خطای قاعده</Label>
          <Input size="small" value={f.validation?.exprMessage ?? ""} onChange={(e) => setVal({ exprMessage: e.target.value })} />
          {!inGrid && SCALAR_TYPES.includes(f.type) && !isList && (
            <Space orientation="vertical" style={{ marginTop: 12 }}>
              <Checkbox checked={!!f.unique}
                onChange={(e) => set(e.target.checked ? { unique: true } : { unique: undefined, uniqueWith: undefined, uniqueWhere: undefined, uniqueMessage: undefined })}>
                یکتا (مقدار تکراری پذیرفته نشود)
              </Checkbox>
              {f.unique && <UniqueExtras schema={schema} f={f} set={set} />}
              <Checkbox checked={!!f.indexed} onChange={(e) => set({ indexed: e.target.checked || undefined })}>نمایه برای جستجو و گزارش سریع</Checkbox>
            </Space>
          )}
        </>
      ),
    }] : []),
    ...(!["html", "divider"].includes(f.type) ? [{
      key: "logic",
      label: "شرط‌ها",
      children: (
        <>
          {f.type !== "hidden" && (
            <>
              <Label>نمایش وقتی…</Label>
              <ExpressionInput value={f.visibleIf} fields={fields} extra={extraVars} placeholder="married == true" onChange={(visibleIf) => set({ visibleIf })} />
              <Label>الزامی وقتی…</Label>
              <ExpressionInput value={f.requiredIf} fields={fields} extra={extraVars} placeholder="amount > 500000000" onChange={(requiredIf) => set({ requiredIf })} />
              <Label>فقط‌خواندنی وقتی…</Label>
              <ExpressionInput value={f.readOnlyIf} fields={fields} extra={extraVars} placeholder="status == 'approved'" onChange={(readOnlyIf) => set({ readOnlyIf })} />
            </>
          )}
          {(f.type === "calc" || f.type === "hidden" || numeric || textual) && (
            <>
              <Label>{f.type === "calc" ? "فرمول" : "مقدار محاسبه‌شده (فرمول)"}</Label>
              <ExpressionInput value={f.calc} fields={fields} extra={extraVars} placeholder="round(amount * rate / 100)" onChange={(calc) => set({ calc })} />
            </>
          )}
          <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8 }}>
            عبارت‌ها جاوااسکریپت ساده‌اند (‎== != && || ?: + - * /) با تابع‌های فهرست «تابع‌ها»؛ سرور هم همین قواعد را دوباره بررسی می‌کند.
          </Typography.Paragraph>
        </>
      ),
    }] : []),
    ...(!inGrid && !["html", "divider"].includes(f.type) ? [{
      key: "security",
      label: "امنیت",
      children: (
        <>
          <Checkbox checked={!!f.sensitive} onChange={(e) => set({ sensitive: e.target.checked || undefined, mask: e.target.checked ? f.mask ?? "last4" : undefined })}>
            حساس (ماسک برای افراد بدون مجوز «دیدن داده‌های حساس»؛ هرگز برای هوش مصنوعی فرستاده نمی‌شود)
          </Checkbox>
          {f.sensitive && (
            <Radio.Group style={{ marginTop: 8 }} value={f.mask ?? "last4"} onChange={(e) => set({ mask: e.target.value })}
              options={[{ value: "last4", label: "نمایش چهار رقم آخر" }, { value: "all", label: "ماسک کامل" }]} />
          )}
          <Divider style={{ margin: "12px 0" }} />
          <AccessEditor value={f.access} onChange={(access) => set({ access })} />
        </>
      ),
    }] : []),
  ];
  return <Tabs size="small" tabBarGutter={14} items={items} />;
}

const GRID_COLUMN_TYPES: FieldType[] = ["text", "textarea", "number", "currency", "percent", "date", "time", "select", "multiselect", "checkbox", "nationalCode", "mobile", "email", "user", "file", "calc"];

function GridColumns({ schema, f, onChange }: { schema: FormSchema; f: FieldComponent; onChange: (f: FieldComponent) => void }) {
  const cols = f.components ?? [];
  const [editing, setEditing] = useState<number | null>(null);
  const setCols = (next: FieldComponent[]) => onChange(tidy({ ...f, components: next, totals: (f.totals ?? []).filter((t) => next.some((c) => c.key === t)) }));
  const keys = new Set(cols.map((c) => c.key));
  const move = (i: number, d: number) => {
    const next = [...cols];
    const [x] = next.splice(i, 1);
    next.splice(i + d, 0, x);
    setCols(next);
  };
  const numericCols = cols.filter((c) => NUMERIC_TYPES.includes(c.type) || c.type === "calc");
  return (
    <>
      <Table size="small" pagination={false} rowKey="key" dataSource={cols}
        columns={[
          { title: "ستون", render: (_, c) => <span>{c.label} <span className="muted ltr" style={{ fontSize: 11 }}>{c.key}</span></span> },
          { title: "نوع", width: 100, render: (_, c) => FIELD_TYPE_LABELS[c.type] },
          {
            title: "", width: 120,
            render: (_, __, i) => (
              <Space size={0}>
                <Button size="small" type="text" icon={<EditOutlined />} onClick={() => setEditing(i)} />
                <Button size="small" type="text" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => move(i, -1)} />
                <Button size="small" type="text" icon={<ArrowDownOutlined />} disabled={i === cols.length - 1} onClick={() => move(i, 1)} />
                <Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={() => setCols(cols.filter((_, j) => j !== i))} />
              </Space>
            ),
          },
        ]} />
      <Select size="small" placeholder="افزودن ستون…" style={{ width: "100%", marginTop: 6 }} value={null as any}
        options={GRID_COLUMN_TYPES.map((t) => ({ value: t, label: FIELD_TYPE_LABELS[t] }))}
        onChange={(type: FieldType) => {
          let key = type === "calc" ? "total" : type;
          for (let n = 2; keys.has(key); n++) key = `${type}${n}`;
          setCols([...cols, tidy({ type, key, label: FIELD_TYPE_LABELS[type], options: CHOICE_TYPES.includes(type) ? [{ value: "o1", label: "گزینهٔ ۱" }] : undefined, calc: type === "calc" ? "" : undefined }) as FieldComponent]);
        }} />
      <Space wrap style={{ marginTop: 8 }}>
        <div><Label>کمترین ردیف</Label><InputNumber size="small" min={0} value={f.minRows} onChange={(minRows) => onChange(tidy({ ...f, minRows: minRows ?? undefined }))} /></div>
        <div><Label>بیشترین ردیف</Label><InputNumber size="small" min={1} value={f.maxRows} onChange={(maxRows) => onChange(tidy({ ...f, maxRows: maxRows ?? undefined }))} /></div>
      </Space>
      {numericCols.length > 0 && (
        <>
          <Label>جمع ستون‌ها در ردیف پایانی</Label>
          <Select size="small" mode="multiple" style={{ width: "100%" }} value={f.totals ?? []} options={numericCols.map((c) => ({ value: c.key, label: c.label }))}
            onChange={(totals) => onChange(tidy({ ...f, totals: totals.length ? totals : undefined }))} />
        </>
      )}
      <Alert type="info" showIcon style={{ marginTop: 8 }} title="فرمول ستون‌ها مقدار ستون‌های همان ردیف را با نامشان می‌خوانند (مثل qty * price)." />
      <Drawer title="ستون جدول" open={editing !== null} onClose={() => setEditing(null)} size="default" destroyOnHidden>
        {editing !== null && cols[editing] && (
          <>
            <KeyInput value={cols[editing].key} keys={new Set([...keys].filter((k) => k !== cols[editing].key))}
              onCommit={(key) => setCols(cols.map((c, j) => (j === editing ? { ...c, key } : c)))} label="کلید ستون" />
            <FieldProps schema={{ components: [...schema.components, ...cols.filter((_, j) => j !== editing)] }} f={cols[editing]} inGrid
              onChange={(c) => setCols(cols.map((x, j) => (j === editing ? c : x)))} />
          </>
        )}
      </Drawer>
    </>
  );
}
