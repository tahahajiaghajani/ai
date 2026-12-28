import { Button, Input, InputNumber, List, Popover, Select, Space, Switch, Tag, Typography } from "antd";
import { QuestionCircleOutlined } from "@ant-design/icons";
import { Link } from "react-router";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { faNum } from "@/lib/persian";
import type { ActionLog, FieldInfo, PrincipalValue, RunStatus, SourceMode, TriggerType, ValueSource } from "./api";
import { ACTION_STATUS, RUN_STATUS, SKIP_LABELS, actionLabel, isTextLike, placeholders, sources } from "./model";

export function RunStatusTag({ status, skipCode }: { status: RunStatus; skipCode?: string | null }) {
  const s = RUN_STATUS[status] ?? { label: status, color: "default" };
  return (
    <Space size={4}>
      <Tag color={s.color} style={{ marginInlineEnd: 0 }}>{s.label}</Tag>
      {status === "skipped" && skipCode && <span className="muted" style={{ fontSize: 12 }}>{SKIP_LABELS[skipCode] ?? skipCode}</span>}
    </Space>
  );
}

/** The {{…}} placeholders a template may use, copyable. */
export function TemplateHelp({ fields, trigger }: { fields: FieldInfo[]; trigger: TriggerType }) {
  const items = placeholders(fields, trigger);
  return (
    <Popover
      trigger="click"
      title="جای‌نگهدارهای قالب"
      content={
        <div style={{ maxHeight: 320, overflow: "auto", maxWidth: 360 }}>
          <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>
            مقدار فیلدها به‌صورت خوانا (برچسب گزینه، نام کاربر، تاریخ شمسی) جای‌گذاری می‌شود؛ فیلدهای حساس همیشه ماسک می‌شوند.
          </Typography.Paragraph>
          {items.map((p) => (
            <div key={p.token} style={{ display: "flex", justifyContent: "space-between", gap: 12 }}>
              <span>{p.label}</span>
              <Typography.Text code copyable className="ltr">{p.token}</Typography.Text>
            </div>
          ))}
        </div>
      }
    >
      <Button size="small" type="link" icon={<QuestionCircleOutlined />}>جای‌نگهدارها</Button>
    </Popover>
  );
}

const toPrincipal = (v: unknown, type: Principal["type"]): Principal | null => {
  const o = v as PrincipalValue | null | undefined;
  return o?.id ? { type, id: o.id, name: o.name ?? "" } : null;
};

const fromPrincipal = (p: Principal | null, type: string): PrincipalValue | null => (p?.id ? { type, id: p.id, name: p.name } : null);

/** A fixed value typed for the target field: options, numbers, yes/no, Jalali dates, people. */
export function FixedValueInput({ field, value, onChange }: { field?: FieldInfo; value: unknown; onChange: (v: unknown) => void }) {
  const type = field?.type;
  if (field?.options?.length)
    return (
      <Select style={{ minWidth: 200 }} allowClear value={value as any} mode={type === "multiselect" || type === "checkboxes" ? "multiple" : undefined}
        options={field.options} onChange={(v) => onChange(v ?? null)} placeholder="مقدار" />
    );
  if (type && ["number", "currency", "percent", "rating", "slider"].includes(type))
    return <InputNumber style={{ minWidth: 200 }} value={value as number | null} onChange={(v) => onChange(v)} />;
  if (type === "checkbox" || type === "switch") return <Switch checked={value === true} onChange={(v) => onChange(v)} />;
  if (type === "date" || type === "datetime")
    return <div style={{ minWidth: 200 }}><JalaliDateInput value={(value as string) ?? null} withTime={type === "datetime"} onChange={(v) => onChange(v)} /></div>;
  if (type === "user" || type === "group" || type === "orgUnit") {
    const ptype = type === "user" ? "user" : type === "group" ? "group" : "org_unit";
    return <PrincipalPicker types={[ptype]} value={toPrincipal(value, ptype)} onChange={(p) => onChange(fromPrincipal(p, ptype))} />;
  }
  if (type === "users") {
    const list = Array.isArray(value) ? value.map((v) => toPrincipal(v, "user")).filter(Boolean) as Principal[] : [];
    return <PrincipalPicker types={["user"]} multiple value={list} onChange={(ps: Principal[]) => onChange(ps.map((p) => fromPrincipal(p, "user")))} />;
  }
  return <Input style={{ minWidth: 220 }} value={(value as string) ?? ""} onChange={(e) => onChange(e.target.value)} placeholder="مقدار" />;
}

const MODES: { value: SourceMode; label: string }[] = [
  { value: "value", label: "مقدار ثابت" },
  { value: "field", label: "از فیلد" },
  { value: "template", label: "قالب متنی" },
  { value: "expression", label: "عبارت" },
];

/** Where a value comes from: fixed (typed by the target), another field / system value, a {{template}} or an expression. */
export function ValueSourceInput({ value, onChange, target, fields, trigger }: {
  value: ValueSource;
  onChange: (v: ValueSource) => void;
  target?: FieldInfo;
  fields: FieldInfo[];
  trigger: TriggerType;
}) {
  const mode = value.mode ?? "value";
  const modes = MODES.filter((m) => m.value !== "template" || !target || isTextLike(target.type));
  const set = (patch: Partial<ValueSource>) => onChange({ ...value, ...patch });
  return (
    <Space wrap align="start">
      <Select style={{ width: 130 }} value={mode} options={modes}
        onChange={(m) => onChange({ ...value, mode: m, value: m === "value" ? null : undefined, template: m === "template" ? "" : undefined, expression: m === "expression" ? "" : undefined, source: undefined })} />
      {mode === "value" && <FixedValueInput field={target} value={value.value} onChange={(v) => set({ value: v })} />}
      {mode === "field" && (
        <Select style={{ minWidth: 220 }} showSearch optionFilterProp="label" value={value.source} placeholder="فیلد مبدأ"
          options={sources(fields, trigger)} onChange={(source) => set({ source })} />
      )}
      {mode === "template" && (
        <Space direction="vertical" size={0}>
          <Input.TextArea style={{ minWidth: 320 }} autoSize={{ minRows: 1, maxRows: 4 }} value={value.template ?? ""} onChange={(e) => set({ template: e.target.value })}
            placeholder="مثلاً: وام {{customer}} — {{$number}}" />
          <TemplateHelp fields={fields} trigger={trigger} />
        </Space>
      )}
      {mode === "expression" && (
        <Input className="ltr" style={{ minWidth: 320 }} value={value.expression ?? ""} onChange={(e) => set({ expression: e.target.value })}
          placeholder="amount * 1.09" />
      )}
    </Space>
  );
}

/** The per-action log of a run (and the previews of a dry run). */
export function ActionLogView({ actions }: { actions: ActionLog[] }) {
  if (!actions.length) return <span className="muted">اقدامی اجرا نشد.</span>;
  return (
    <List
      size="small"
      dataSource={actions}
      renderItem={(a, i) => {
        const s = ACTION_STATUS[a.status] ?? { label: a.status, color: "default" };
        return (
          <List.Item style={{ display: "block" }}>
            <Space wrap>
              <span className="muted">{faNum(i + 1)}.</span>
              <strong>{actionLabel(a.type)}</strong>
              <Tag color={s.color}>{s.label}</Tag>
              {a.message && <span>{a.message}</span>}
              {a.recordId && a.formId && <Link to={`/forms/${a.formId}/records/${a.recordId}`}>{a.recordNumber || a.recordTitle || "رکورد"}</Link>}
            </Space>
            {a.preview && <Preview type={a.type} preview={a.preview} />}
          </List.Item>
        );
      }}
    />
  );
}

function Preview({ type, preview: p }: { type: string; preview: Record<string, any> }) {
  const box = { marginTop: 6, padding: "6px 10px", background: "var(--ant-color-fill-tertiary, rgba(0,0,0,0.04))", borderRadius: 6 } as const;
  switch (type) {
    case "setField":
      return <div style={box}>«{p.label}»: <Typography.Text delete type="secondary">{p.before || "خالی"}</Typography.Text> ← <strong>{p.after || "خالی"}</strong></div>;
    case "notify":
      return (
        <div style={box}>
          <div>گیرندگان: {p.recipients?.length ? p.recipients.join("، ") : "هیچ‌کس"}{p.excluded ? ` (${faNum(p.excluded)} نفر بی‌دسترسی)` : ""}</div>
          <div><strong>{p.title}</strong></div>
          {p.body && <div style={{ whiteSpace: "pre-wrap" }}>{p.body}</div>}
        </div>
      );
    case "comment":
      return <div style={{ ...box, whiteSpace: "pre-wrap" }}>{p.body}</div>;
    case "createRecord":
      return (
        <div style={box}>
          <div>فرم «{p.form}»</div>
          {(p.values ?? []).map((v: any, i: number) => <div key={i}>{v.label}: {v.value}</div>)}
        </div>
      );
    case "startProcess":
      return (
        <div style={box}>
          <div>فرایند «{p.process}»{p.businessKey ? ` — ${p.businessKey}` : ""}</div>
          {(p.variables ?? []).map((v: any, i: number) => <div key={i}><span className="ltr">{v.name}</span>: {v.value}</div>)}
        </div>
      );
    case "webhook":
      return (
        <div style={box}>
          <div className="ltr">POST {p.url}</div>
          <pre className="ltr" style={{ margin: 0, maxHeight: 220, overflow: "auto", fontSize: 12 }}>{p.body}</pre>
        </div>
      );
    case "setOwner":
      return <div style={box}>مالک تازه: {p.owner}</div>;
    default:
      return null;
  }
}
