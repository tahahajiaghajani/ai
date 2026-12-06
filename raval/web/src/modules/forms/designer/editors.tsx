import { useMemo, useState } from "react";
import { Button, Dropdown, Input, Modal, Select, Space, Table, Typography } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { flattenFields, SYSTEM_FIELDS, type FieldComponent, type FormSchema, type Option, type OptionsSource } from "@/components/forms/schema";
import { ALIASES, CONTEXT_VARS, HELPER_NAMES } from "@/lib/expr";
import type { FormSummary } from "../api";
import { checkExpression, knownName, unknownName } from "./lint";

const HELPER_DOCS: Record<string, string> = {
  sum: "جمع: sum(a, b) یا sum(list)", avg: "میانگین", min: "کمینه", max: "بیشینه", count: "تعداد مقدارهای پر",
  sumOf: "جمع یک ستون جدول: sumOf(items, 'amount')", avgOf: "میانگین یک ستون جدول", minOf: "کمینهٔ یک ستون جدول", maxOf: "بیشینهٔ یک ستون جدول",
  round: "گرد کردن: round(x, 2)",
  abs: "قدر مطلق", toNumber: "به عدد", toText: "به متن", len: "طول متن یا فهرست", upper: "حروف بزرگ", lower: "حروف کوچک", trim: "حذف فاصلهٔ دو سر",
  contains: "شامل بودن", startsWith: "شروع شدن با", isEmpty: "خالی بودن", coalesce: "نخستین مقدار پر", iif: "اگر: iif(شرط، الف، ب)",
  today: "امروز (yyyy-mm-dd)", now: "اکنون", addDays: "افزودن روز: addDays(date, 3)", diffDays: "فاصلهٔ روزها: diffDays(a, b)", jalali: "تاریخ شمسی",
  faDigits: "رقم فارسی", enDigits: "رقم لاتین", validNationalCode: "کد ملی معتبر", validLegalId: "شناسهٔ ملی معتبر", validSheba: "شبای معتبر",
  validCard: "کارت معتبر", validMobile: "همراه معتبر", validPostalCode: "کد پستی معتبر",
  currentUser: "من: شخصی که فرم را پر می‌کند", currentUnit: "واحد سازمانی من", hasRole: "سمت دارم: hasRole('code')",
  age: "سن به سال شمسی: age(birthDate)",
};

/** The variables of the context (lib/expr ExprContext): the person, their unit and roles, the day. */
const CONTEXT_DOCS: Record<string, string> = {
  $me: "من ($me.name، $me.title)", $myUnit: "واحد من ($myUnit.name، $myUnit.code)", $myRoles: "کد سمت‌های من", $today: "امروز",
};

/** Persian names of each helper («امروز» for today). */
const PERSIAN_NAMES: Record<string, string[]> = {};
for (const [alias, helper] of Object.entries(ALIASES)) (PERSIAN_NAMES[helper] ??= []).push(alias);

/** A JavaScript expression of the form language with syntax/subset check and helpers to insert fields and functions. */
export function ExpressionInput({ value, onChange, fields, extra, placeholder }: {
  value?: string; onChange: (v: string | undefined) => void; fields: { key: string; label: string }[]; extra?: string[]; placeholder?: string;
}) {
  const check = useMemo(() => (value && value.trim() ? checkExpression(value) : null), [value]);
  const known = new Set([...fields.map((f) => f.key), ...(extra ?? [])]);
  const unknown = check && !check.error ? check.identifiers.filter((i) => !known.has(i) && !knownName(i)) : [];
  const insert = (text: string) => onChange(((value ?? "") + (value && !value.endsWith(" ") ? " " : "") + text).trimStart());
  return (
    <Space orientation="vertical" style={{ width: "100%" }} size={4}>
      <Input.TextArea className="ltr" autoSize={{ minRows: 1, maxRows: 5 }} value={value ?? ""} placeholder={placeholder}
        style={{ fontFamily: "Consolas, monospace", fontSize: 13 }} onChange={(e) => onChange(e.target.value.trim() ? e.target.value : undefined)} />
      <Space size={4} wrap>
        <Dropdown menu={{ items: [...(extra ?? []).map((k) => ({ key: k, label: <span className="ltr">{k}</span> })), ...fields.map((f) => ({ key: f.key, label: <span>{f.label} <span className="muted ltr">{f.key}</span></span> })),
          { type: "divider" as const }, ...CONTEXT_VARS.map((k) => ({ key: k, label: <span>{CONTEXT_DOCS[k]} <span className="muted ltr">{k}</span></span> }))], onClick: (e) => insert(e.key) }}>
          <Button size="small">درج فیلد</Button>
        </Dropdown>
        <Dropdown menu={{ items: HELPER_NAMES.map((h) => ({ key: h, label: <span><span className="ltr">{h}()</span> {PERSIAN_NAMES[h] ? <span>{PERSIAN_NAMES[h].map((a) => `${a}()`).join("، ")} </span> : null}<span className="muted">{HELPER_DOCS[h]}</span></span> })), onClick: (e) => insert(e.key + "()") }}>
          <Button size="small">تابع‌ها</Button>
        </Dropdown>
        {check?.error ? <Typography.Text type="danger" style={{ fontSize: 12 }}>{check.error}</Typography.Text>
          : unknown.length > 0 ? <Typography.Text type="warning" style={{ fontSize: 12 }}>نام ناشناخته: <span className="ltr">{unknown.join(", ")}</span> — {unknownName(unknown[0])}</Typography.Text>
          : check ? <Typography.Text type="success" style={{ fontSize: 12 }}>درست است</Typography.Text> : null}
      </Space>
    </Space>
  );
}

const optionValue = (label: string, i: number, taken: Set<string>) => {
  let v = label.trim().toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
  if (!v) v = `o${i + 1}`;
  let out = v;
  for (let n = 2; taken.has(out); n++) out = `${v}${n}`;
  taken.add(out);
  return out;
};

/** Static options: value/label rows, reorder, bulk paste («مقدار|عنوان» or just the title per line). */
export function OptionsEditor({ value, onChange }: { value: Option[]; onChange: (v: Option[]) => void }) {
  const [bulk, setBulk] = useState<string | null>(null);
  const setRow = (i: number, patch: Partial<Option>) => onChange(value.map((o, j) => (j === i ? { ...o, ...patch } : o)));
  const moveRow = (i: number, d: number) => {
    const next = [...value];
    const [x] = next.splice(i, 1);
    next.splice(i + d, 0, x);
    onChange(next);
  };
  return (
    <>
      <Table size="small" pagination={false} rowKey="__row" dataSource={value.map((o, i) => ({ ...o, __row: i }))}
        columns={[
          { title: "عنوان", render: (_, o, i) => <Input size="small" value={o.label} onChange={(e) => setRow(i, { label: e.target.value })} /> },
          { title: "مقدار", width: 120, render: (_, o, i) => <Input size="small" className="ltr" value={o.value} onChange={(e) => setRow(i, { value: e.target.value })} /> },
          {
            title: "", width: 96,
            render: (_, __, i) => (
              <Space size={0}>
                <Button size="small" type="text" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => moveRow(i, -1)} />
                <Button size="small" type="text" icon={<ArrowDownOutlined />} disabled={i === value.length - 1} onClick={() => moveRow(i, 1)} />
                <Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(value.filter((_, j) => j !== i))} />
              </Space>
            ),
          },
        ]} />
      <Space style={{ marginTop: 6 }}>
        <Button size="small" icon={<PlusOutlined />} onClick={() => onChange([...value, { value: `o${value.length + 1}`, label: `گزینهٔ ${value.length + 1}` }])}>گزینه</Button>
        <Button size="small" onClick={() => setBulk(value.map((o) => `${o.value}|${o.label}`).join("\n"))}>ویرایش گروهی</Button>
      </Space>
      <Modal title="ویرایش گروهی گزینه‌ها" open={bulk !== null} onCancel={() => setBulk(null)} destroyOnHidden
        onOk={() => {
          const taken = new Set<string>();
          const lines = (bulk ?? "").split("\n").map((l) => l.trim()).filter(Boolean);
          onChange(lines.map((l, i) => {
            const [a, b] = l.includes("|") ? l.split("|", 2) : [null, l];
            const label = (b ?? "").trim();
            const v = a?.trim() ? a.trim() : optionValue(label, i, taken);
            taken.add(v);
            return { value: v, label };
          }));
          setBulk(null);
        }}>
        <Typography.Paragraph type="secondary">هر خط یک گزینه: «مقدار|عنوان» یا فقط عنوان.</Typography.Paragraph>
        <Input.TextArea rows={10} value={bulk ?? ""} onChange={(e) => setBulk(e.target.value)} />
      </Modal>
    </>
  );
}

/** Options from another form's records (lookups, cascading selects). */
export function SourceEditor({ value, onChange, schema, selfKey }: { value: OptionsSource; onChange: (v: OptionsSource) => void; schema: FormSchema; selfKey: string }) {
  const forms = useQuery({ queryKey: ["forms-published"], queryFn: () => api.get<FormSummary[]>("/forms", { published: true }) });
  const source = useQuery({
    queryKey: ["form-by-key", value.formKey],
    queryFn: () => api.get<{ schema: FormSchema }>(`/forms/by-key/${value.formKey}`),
    enabled: !!value.formKey,
  });
  const sourceFields = [
    ...SYSTEM_FIELDS.filter((s) => ["$number", "$title"].includes(s.key)),
    { key: "$id", label: "شناسهٔ رکورد", type: "text" },
    ...(source.data ? flattenFields(source.data.schema.components).filter((f) => !f.sensitive && !["grid", "files", "file", "image", "signature"].includes(f.type)) : []),
  ];
  const own = flattenFields(schema.components).filter((f) => f.key !== selfKey && !["grid", "html", "divider"].includes(f.type));
  const fieldOptions = sourceFields.map((f) => ({ value: f.key, label: `${f.label} (${f.key})` }));
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      <div>
        <div className="muted" style={{ fontSize: 12 }}>فرم یا فهرست مرجع</div>
        <Select showSearch optionFilterProp="label" style={{ width: "100%" }} value={value.formKey || undefined} placeholder="انتخاب فرم منتشرشده"
          options={(forms.data ?? []).map((f) => ({ value: f.key, label: `${f.title} (${f.key})` }))}
          onChange={(formKey) => onChange({ type: "form", formKey, valueField: "", labelField: "" })} />
      </div>
      <Space wrap>
        <div>
          <div className="muted" style={{ fontSize: 12 }}>فیلد مقدار</div>
          <Select style={{ width: 200 }} value={value.valueField || undefined} options={fieldOptions} onChange={(valueField) => onChange({ ...value, valueField })} />
        </div>
        <div>
          <div className="muted" style={{ fontSize: 12 }}>فیلد عنوان</div>
          <Select style={{ width: 200 }} value={value.labelField || undefined} options={fieldOptions} onChange={(labelField) => onChange({ ...value, labelField })} />
        </div>
      </Space>
      <div>
        <div className="muted" style={{ fontSize: 12 }}>فقط رکوردهایی که…</div>
        <ConditionBuilder fields={sourceFields.map((f) => ({ key: f.key, label: f.label, type: f.type === "number" ? "number" : undefined }))}
          value={value.filter ?? null} onChange={(filter) => onChange({ ...value, filter: filter ?? undefined })} />
      </div>
      <div>
        <div className="muted" style={{ fontSize: 12 }}>وابسته به (آبشاری)</div>
        <Space wrap>
          <Select allowClear style={{ width: 200 }} placeholder="فیلد این فرم" value={value.dependsOn?.field}
            options={own.map((f) => ({ value: f.key, label: f.label }))}
            onChange={(field) => onChange({ ...value, dependsOn: field ? { field, targetField: value.dependsOn?.targetField ?? "" } : undefined })} />
          <span>=</span>
          <Select allowClear style={{ width: 200 }} placeholder="فیلد فرم مرجع" value={value.dependsOn?.targetField || undefined} disabled={!value.dependsOn?.field}
            options={fieldOptions} onChange={(targetField) => onChange({ ...value, dependsOn: value.dependsOn ? { ...value.dependsOn, targetField: targetField ?? "" } : undefined })} />
        </Space>
      </div>
    </Space>
  );
}

/** Field-level access by principal: hidden for some, read-only for others. */
export function AccessEditor({ value, onChange }: { value?: FieldComponent["access"]; onChange: (v: FieldComponent["access"]) => void }) {
  const set = (k: "hiddenFor" | "readOnlyFor", list: Principal[]) => {
    const next = { ...(value ?? {}), [k]: list.length ? list : undefined };
    onChange(next.hiddenFor || next.readOnlyFor ? next : undefined);
  };
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      <div>
        <div className="muted" style={{ fontSize: 12 }}>پنهان برای</div>
        <PrincipalPicker multiple types={["user", "group", "org_unit", "role", "everyone"]} value={value?.hiddenFor ?? []} onChange={(l) => set("hiddenFor", l)} style={{ width: "100%" }} />
      </div>
      <div>
        <div className="muted" style={{ fontSize: 12 }}>فقط‌خواندنی برای</div>
        <PrincipalPicker multiple types={["user", "group", "org_unit", "role", "everyone"]} value={value?.readOnlyFor ?? []} onChange={(l) => set("readOnlyFor", l)} style={{ width: "100%" }} />
      </div>
    </Space>
  );
}
