import { useQuery } from "@tanstack/react-query";
import { Button, Card, Input, InputNumber, Radio, Select, Space, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { api } from "@/app/api";
import type { FieldDef } from "@/components/ConditionBuilder";
import { RqlInput } from "@/components/RqlInput";
import {
  flattenFields, STATUS_LABELS, SYSTEM_FIELDS, type FormSchema, type Inquiry, type RecordCheck,
} from "@/components/forms/schema";
import type { RqlField } from "@/lib/rql";
import type { FormSummary } from "../api";
import { ExpressionInput } from "./editors";

const Label = ({ children }: { children: React.ReactNode }) => <div className="muted" style={{ fontSize: 12, marginTop: 8 }}>{children}</div>;

/** Types a check or an inquiry does not compare or send (server: FormLinter.LintChecks / LintInquiries). */
export const NOT_COMPARED = ["grid", "file", "files", "image", "signature", "html", "divider"];

function tidy<T extends object>(o: T): T {
  const out: any = {};
  for (const [k, v] of Object.entries(o)) if (v !== undefined && v !== null && v !== "") out[k] = v;
  return out;
}

const nextKey = (prefix: string, taken: { key: string }[]) => {
  let n = taken.length + 1;
  while (taken.some((x) => x.key === `${prefix}${n}`)) n++;
  return `${prefix}${n}`;
};

/**
 * The fields of a form as a check reads them (server: FormLinter.LintChecks, RecordQuery.RqlFields): a field sensitive or
 * hidden from anyone is not filterable — the answer of a check would tell whoever saves what they may not read.
 */
export function checkFields(schema: FormSchema | null | undefined): RqlField[] {
  const own = schema ? flattenFields(schema.components).filter((f) => !["html", "divider"].includes(f.type)) : [];
  return [
    ...own.map((f) => ({
      key: f.key,
      label: f.label || f.key,
      type: f.type === "lookup" && f.multiple ? "multiselect" : f.type,
      options: f.options && !f.optionsSource ? f.options.map((o) => ({ value: o.value, label: o.label })) : null,
      filterable: !f.sensitive && !f.access?.hiddenFor?.length && !NOT_COMPARED.includes(f.type),
    })),
    ...SYSTEM_FIELDS.map((s) => ({
      key: s.key,
      label: s.label,
      type: s.type,
      options: s.key === "$status" ? Object.entries(STATUS_LABELS).map(([value, label]) => ({ value, label })) : null,
      filterable: true,
    })),
  ];
}

/** The fields of the form being designed (and its system fields) for a condition over its records (uniqueWhere). */
export function conditionFieldsOf(schema: FormSchema): FieldDef[] {
  const kind = (type: string) =>
    ["number", "currency", "percent", "rating", "slider"].includes(type) ? "number"
      : ["date", "datetime"].includes(type) ? "date"
      : ["checkbox", "switch"].includes(type) ? "bool"
      : type === "user" ? "user"
      : type === "orgUnit" ? "unit"
      : undefined;
  return [
    ...flattenFields(schema.components).filter((f) => !NOT_COMPARED.includes(f.type)).map((f) => ({
      key: f.key,
      label: f.label || f.key,
      type: f.options && !f.optionsSource ? "select" : kind(f.type),
      options: f.options && !f.optionsSource ? f.options.map((o) => ({ value: o.value, label: o.label })) : undefined,
    })),
    ...SYSTEM_FIELDS.map((s) => ({
      key: s.key,
      label: `${s.label} (سامانه)`,
      type: s.key === "$status" ? "select" : kind(s.type),
      options: s.key === "$status" ? Object.entries(STATUS_LABELS).map(([value, label]) => ({ value, label })) : undefined,
    })),
  ];
}

/** Named checks over other records (settings.checks; server: RecordStore.RunChecks). */
export function ChecksEditor({ schema, formKey, value, onChange }: {
  schema: FormSchema; formKey?: string; value: RecordCheck[]; onChange: (v: RecordCheck[] | undefined) => void;
}) {
  const forms = useQuery({ queryKey: ["forms-published"], queryFn: () => api.get<FormSummary[]>("/forms", { published: true }) });
  const put = (i: number, next: RecordCheck) => onChange(value.map((c, j) => (j === i ? tidy(next) : c)));
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      {value.map((c, i) => (
        <CheckCard key={i} schema={schema} formKey={formKey} check={c} forms={forms.data ?? []}
          onChange={(next) => put(i, next)} onRemove={() => { const rest = value.filter((_, j) => j !== i); onChange(rest.length ? rest : undefined); }} />
      ))}
      <Button size="small" icon={<PlusOutlined />}
        onClick={() => onChange([...value, { key: nextKey("check", value), label: "", message: "", match: [] }])}>بررسی</Button>
    </Space>
  );
}

function CheckCard({ schema, formKey, check: c, forms, onChange, onRemove }: {
  schema: FormSchema; formKey?: string; check: RecordCheck; forms: FormSummary[]; onChange: (c: RecordCheck) => void; onRemove: () => void;
}) {
  const other = !!c.form && c.form !== formKey;
  const target = useQuery({
    queryKey: ["form-by-key", c.form],
    queryFn: () => api.get<{ schema: FormSchema }>(`/forms/by-key/${c.form}`),
    enabled: other,
  });
  const targetFields = checkFields(other ? target.data?.schema : schema);
  const own = flattenFields(schema.components).filter((f) => !NOT_COMPARED.includes(f.type));
  const match = c.match ?? [];
  const setMatch = (next: { field: string; value: string }[]) => onChange({ ...c, match: next.length ? next : undefined });
  return (
    <Card size="small" title={c.label || c.key} extra={<Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="حذف بررسی" onClick={onRemove} />}>
      <Space wrap>
        <div><Label>عنوان</Label><Input size="small" style={{ width: 220 }} value={c.label ?? ""} placeholder="درخواست باز مشتری" onChange={(e) => onChange({ ...c, label: e.target.value })} /></div>
        <div><Label>کلید</Label><Input size="small" className="ltr" style={{ width: 140 }} value={c.key ?? ""} onChange={(e) => onChange({ ...c, key: e.target.value.trim() })} /></div>
      </Space>
      <Label>رکوردهای کدام فرم شمرده شوند</Label>
      <Select size="small" style={{ width: "100%" }} showSearch optionFilterProp="label" value={c.form ?? ""}
        options={[{ value: "", label: "همین فرم" }, ...forms.filter((f) => f.key !== formKey).map((f) => ({ value: f.key, label: `${f.title} (${f.key})` }))]}
        onChange={(form) => onChange({ ...c, form: form || undefined, where: undefined, match: undefined })} />
      <Label>فقط رکوردهایی که… (RQL، اختیاری)</Label>
      <RqlInput value={c.where ?? ""} fields={targetFields} placeholder='$status = "submitted"' onChange={(where) => onChange({ ...c, where: where.trim() ? where : undefined })} />
      <Label>هم‌خوان با این رکورد</Label>
      <Space orientation="vertical" style={{ width: "100%" }} size={4}>
        {match.map((m, i) => (
          <Space key={i} wrap>
            <Select size="small" style={{ width: 200 }} placeholder="فیلد رکوردهای شمرده‌شده" value={m.field || undefined} showSearch optionFilterProp="label"
              options={targetFields.filter((f) => f.filterable !== false).map((f) => ({ value: f.key, label: `${f.label} (${f.key})` }))}
              onChange={(field) => setMatch(match.map((x, j) => (j === i ? { ...x, field } : x)))} />
            <span>=</span>
            <Select size="small" style={{ width: 200 }} placeholder="فیلد این فرم" value={m.value || undefined} showSearch optionFilterProp="label"
              options={own.map((f) => ({ value: f.key, label: `${f.label} (${f.key})` }))}
              onChange={(v) => setMatch(match.map((x, j) => (j === i ? { ...x, value: v } : x)))} />
            <Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="حذف جفت" onClick={() => setMatch(match.filter((_, j) => j !== i))} />
          </Space>
        ))}
        <Button size="small" icon={<PlusOutlined />} onClick={() => setMatch([...match, { field: "", value: "" }])}>جفت</Button>
      </Space>
      <Space wrap>
        <div><Label>حداقل تعداد</Label><InputNumber size="small" min={0} precision={0} value={c.min} onChange={(min) => onChange({ ...c, min: min ?? undefined })} /></div>
        <div><Label>حداکثر تعداد</Label><InputNumber size="small" min={0} precision={0} value={c.max} placeholder={c.min == null ? "۰" : undefined} onChange={(max) => onChange({ ...c, max: max ?? undefined })} /></div>
      </Space>
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>بدون حداقل و حداکثر: هیچ رکوردی نباید پیدا شود. پیش‌نویس‌ها شمرده نمی‌شوند.</Typography.Text>
      <Label>پیام به ثبت‌کننده</Label>
      <Input size="small" value={c.message ?? ""} placeholder="برای این مشتری درخواست بازی ثبت شده است." onChange={(e) => onChange({ ...c, message: e.target.value })} />
      <Label>کنار فیلد</Label>
      <Select size="small" allowClear style={{ width: 240 }} placeholder="بالای فرم" value={c.field}
        options={flattenFields(schema.components).map((f) => ({ value: f.key, label: f.label || f.key }))} onChange={(field) => onChange({ ...c, field })} />
    </Card>
  );
}

interface UsableConnection { name: string; title: string; baseUrl?: string }

/** External inquiries (settings.inquiries; server: RecordStore.ApplyInquiries, through a process connection). */
export function InquiriesEditor({ schema, value, onChange }: { schema: FormSchema; value: Inquiry[]; onChange: (v: Inquiry[] | undefined) => void }) {
  const connections = useQuery({ queryKey: ["process-connections", "usable"], queryFn: () => api.get<UsableConnection[]>("/process-connections", { usable: true }) });
  const put = (i: number, next: Inquiry) => onChange(value.map((q, j) => (j === i ? tidy(next) : q)));
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      {value.map((q, i) => (
        <InquiryCard key={i} schema={schema} inquiry={q} connections={connections.data ?? []}
          onChange={(next) => put(i, next)} onRemove={() => { const rest = value.filter((_, j) => j !== i); onChange(rest.length ? rest : undefined); }} />
      ))}
      <Button size="small" icon={<PlusOutlined />}
        onClick={() => onChange([...value, { key: nextKey("inquiry", value), label: "", connection: "", method: "GET", path: "", okIf: "", message: "" }])}>استعلام</Button>
    </Space>
  );
}

function InquiryCard({ schema, inquiry: q, connections, onChange, onRemove }: {
  schema: FormSchema; inquiry: Inquiry; connections: UsableConnection[]; onChange: (q: Inquiry) => void; onRemove: () => void;
}) {
  const fields = flattenFields(schema.components).filter((f) => !NOT_COMPARED.includes(f.type));
  const known = connections.some((c) => c.name === q.connection);
  const post = q.method === "POST";
  return (
    <Card size="small" title={q.label || q.key} extra={<Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="حذف استعلام" onClick={onRemove} />}>
      <Space wrap>
        <div><Label>عنوان</Label><Input size="small" style={{ width: 220 }} value={q.label ?? ""} placeholder="استعلام شاهکار" onChange={(e) => onChange({ ...q, label: e.target.value })} /></div>
        <div><Label>کلید</Label><Input size="small" className="ltr" style={{ width: 140 }} value={q.key ?? ""} onChange={(e) => onChange({ ...q, key: e.target.value.trim() })} /></div>
      </Space>
      <Label>اتصال (از اتصال‌های فرایندها)</Label>
      <Select size="small" style={{ width: "100%" }} showSearch optionFilterProp="label" value={q.connection || undefined} placeholder="انتخاب اتصال"
        options={[
          ...connections.map((c) => ({ value: c.name, label: `${c.title} (${c.name})` })),
          ...(q.connection && !known ? [{ value: q.connection, label: q.connection }] : []),
        ]}
        onChange={(connection) => onChange({ ...q, connection })} />
      <Space wrap>
        <div>
          <Label>روش</Label>
          <Radio.Group size="small" optionType="button" value={q.method ?? "GET"} options={[{ value: "GET", label: "GET" }, { value: "POST", label: "POST" }]}
            onChange={(e) => onChange({ ...q, method: e.target.value, body: e.target.value === "POST" ? q.body : undefined })} />
        </div>
        <div><Label>مهلت پاسخ (ثانیه)</Label><InputNumber size="small" min={1} max={30} precision={0} value={q.timeoutSeconds} placeholder="۱۰" onChange={(t) => onChange({ ...q, timeoutSeconds: t ?? undefined })} /></div>
      </Space>
      <Label>مسیر زیر نشانی پایهٔ اتصال</Label>
      <Input size="small" className="ltr" value={q.path ?? ""} placeholder="shahkar/match?nationalCode={{nationalCode}}&mobile={{mobile}}"
        onChange={(e) => onChange({ ...q, path: e.target.value })} />
      {post && (
        <>
          <Label>بدنه (JSON؛ {"{{field}}"} مقدار فیلد را می‌گذارد)</Label>
          <Input.TextArea className="ltr" autoSize={{ minRows: 2, maxRows: 6 }} value={q.body ?? ""} placeholder='{"nationalCode": {{nationalCode}}}'
            onChange={(e) => onChange({ ...q, body: e.target.value })} />
        </>
      )}
      <Space size={4} wrap style={{ marginTop: 4 }}>
        {fields.slice(0, 16).map((f) => (
          <Button key={f.key} size="small" type="dashed" onClick={() => onChange(post ? { ...q, body: `${q.body ?? ""}{{${f.key}}}` } : { ...q, path: `${q.path ?? ""}{{${f.key}}}` })}>{f.label || f.key}</Button>
        ))}
      </Space>
      <Label>پاسخ پذیرفته است وقتی…</Label>
      <ExpressionInput value={q.okIf} fields={fields.map((f) => ({ key: f.key, label: f.label }))} extra={["response"]} placeholder="response.body.matched == true"
        onChange={(okIf) => onChange({ ...q, okIf: okIf ?? "" })} />
      <Label>پیام پاسخ ناپذیرفته</Label>
      <Input size="small" value={q.message ?? ""} placeholder="کد ملی با شمارهٔ همراه هم‌خوان نیست." onChange={(e) => onChange({ ...q, message: e.target.value })} />
      <Label>کنار فیلد</Label>
      <Select size="small" allowClear style={{ width: 240 }} placeholder="بالای فرم" value={q.field}
        options={flattenFields(schema.components).map((f) => ({ value: f.key, label: f.label || f.key }))} onChange={(field) => onChange({ ...q, field })} />
      <Label>اگر سرویس پاسخ نداد یا خطا داد</Label>
      <Radio.Group size="small" value={q.onError ?? "block"} onChange={(e) => onChange({ ...q, onError: e.target.value === "block" ? undefined : e.target.value })}
        options={[{ value: "block", label: "ثبت نشود" }, { value: "allow", label: "ثبت شود" }]} />
    </Card>
  );
}
