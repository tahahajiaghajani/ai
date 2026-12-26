import { Alert, Button, Checkbox, Form, Input, Select, Space, Switch, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { useAuth } from "@/app/auth";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { automationApi, type FieldInfo, type FormBrief, type Mapping, type PrincipalValue, type ProcessBrief, type RuleAction, type TriggerType } from "./api";
import { OWNER_SOURCES, RECORD_STATUSES, SPECIAL_RECIPIENTS, principalFields, settableFields } from "./model";
import { FixedValueInput, TemplateHelp, ValueSourceInput } from "./parts";

export interface ActionContext {
  fields: FieldInfo[];
  trigger: TriggerType;
  forms: FormBrief[];
  processes: ProcessBrief[];
  allowedHosts: string[];
  /** the actions are kept where no secret may be (a form workflow's transitions): no secret header */
  noSecrets?: boolean;
}

const toPrincipals = (list: PrincipalValue[] | undefined, type: Principal["type"]): Principal[] =>
  (list ?? []).map((p) => ({ type, id: p.id, name: p.name ?? "" }));

const fromPrincipals = (list: Principal[], type: string): PrincipalValue[] => list.filter((p) => p.id).map((p) => ({ type, id: p.id!, name: p.name }));

/** The editor of one action (its type decides the inputs). */
export function ActionEditor({ action, onChange, ctx }: { action: RuleAction; onChange: (a: RuleAction) => void; ctx: ActionContext }) {
  const set = (patch: Partial<RuleAction>) => onChange({ ...action, ...patch });
  switch (action.type) {
    case "setField": return <SetFieldEditor action={action} set={set} onChange={onChange} ctx={ctx} />;
    case "notify": return <NotifyEditor action={action} set={set} ctx={ctx} />;
    case "comment":
      return (
        <Form.Item label="متن نظر" style={{ marginBottom: 0 }} extra={<TemplateHelp fields={ctx.fields} trigger={ctx.trigger} />}>
          <Input.TextArea autoSize={{ minRows: 2, maxRows: 6 }} value={action.body ?? ""} onChange={(e) => set({ body: e.target.value })}
            placeholder="مثلاً: مبلغ از {{previous.amount}} به {{amount}} رسید." />
        </Form.Item>
      );
    case "startProcess": return <StartProcessEditor action={action} set={set} ctx={ctx} />;
    case "createRecord": return <CreateRecordEditor action={action} set={set} ctx={ctx} />;
    case "webhook": return <WebhookEditor action={action} set={set} ctx={ctx} />;
    case "setOwner": return <SetOwnerEditor action={action} set={set} ctx={ctx} />;
  }
}

function SetFieldEditor({ action, set, onChange, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; onChange: (a: RuleAction) => void; ctx: ActionContext }) {
  const settable = settableFields(ctx.fields);
  const target = settable.find((f) => f.key === action.field);
  const options = [{ value: "$status", label: "وضعیت رکورد" }, ...settable.map((f) => ({ value: f.key, label: f.label }))];
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      <Form.Item label="فیلد" style={{ marginBottom: 0 }}>
        <Select style={{ minWidth: 240 }} showSearch optionFilterProp="label" value={action.field || undefined} options={options} placeholder="کدام فیلد؟"
          onChange={(field) => onChange({ id: action.id, type: "setField", field, mode: "value", value: null })} />
      </Form.Item>
      {action.field === "$status" ? (
        <Form.Item label="وضعیت تازه" style={{ marginBottom: 0 }}>
          <Select style={{ minWidth: 200 }} value={action.value as string} options={RECORD_STATUSES} onChange={(value) => set({ mode: "value", value })} />
        </Form.Item>
      ) : action.field ? (
        <Form.Item label="مقدار تازه" style={{ marginBottom: 0 }}>
          <ValueSourceInput value={action} onChange={(v) => onChange({ ...action, ...v })} target={target} fields={ctx.fields} trigger={ctx.trigger} />
        </Form.Item>
      ) : null}
    </Space>
  );
}

function NotifyEditor({ action, set, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; ctx: ActionContext }) {
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      <Form.Item label="کاربران" style={{ marginBottom: 0 }}>
        <PrincipalPicker types={["user"]} multiple value={toPrincipals(action.users, "user")} onChange={(ps: Principal[]) => set({ users: fromPrincipals(ps, "user") })} />
      </Form.Item>
      <Form.Item label="گروه‌ها" style={{ marginBottom: 0 }}>
        <PrincipalPicker types={["group"]} multiple value={toPrincipals(action.groups, "group")} onChange={(ps: Principal[]) => set({ groups: fromPrincipals(ps, "group") })} />
      </Form.Item>
      <Form.Item label="افراد فیلدهای رکورد" style={{ marginBottom: 0 }} extra="کاربر، گروه (اعضا) یا واحد (مدیر واحد) که در رکورد آمده است">
        <Select mode="multiple" style={{ minWidth: 260 }} value={action.fields ?? []} onChange={(fields) => set({ fields })}
          options={principalFields(ctx.fields).map((f) => ({ value: f.key, label: f.label }))} />
      </Form.Item>
      <Form.Item label="دیگران" style={{ marginBottom: 0 }}>
        <Checkbox.Group value={action.special ?? []} onChange={(v) => set({ special: v as string[] })}
          options={SPECIAL_RECIPIENTS.filter((s) => s.value !== "actor" || ctx.trigger !== "schedule")} />
      </Form.Item>
      <Form.Item label="عنوان" style={{ marginBottom: 0 }}>
        <Input value={action.title ?? ""} onChange={(e) => set({ title: e.target.value })} placeholder="وام {{$number}} نیاز به تأیید دارد" />
      </Form.Item>
      <Form.Item label="متن" style={{ marginBottom: 0 }} extra={<TemplateHelp fields={ctx.fields} trigger={ctx.trigger} />}>
        <Input.TextArea autoSize={{ minRows: 2, maxRows: 6 }} value={action.body ?? ""} onChange={(e) => set({ body: e.target.value })} />
      </Form.Item>
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
        اعلان فقط به کسانی می‌رسد که اجازهٔ دیدن رکورد را دارند؛ پیوند رکورد همراه اعلان است.
      </Typography.Text>
    </Space>
  );
}

/** Target ← value pairs of startProcess (variables) and createRecord (fields of the other form). */
function MappingEditor({ mapping, onChange, ctx, targets }: {
  mapping: Mapping[];
  onChange: (m: Mapping[]) => void;
  ctx: ActionContext;
  /** fields of the target form; without them targets are variable names */
  targets?: FieldInfo[];
}) {
  const update = (i: number, m: Mapping) => onChange(mapping.map((x, j) => (j === i ? m : x)));
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      {mapping.map((m, i) => {
        const targetField = targets?.find((f) => f.key === m.target);
        return (
          <Space key={i} wrap align="start" style={{ paddingBottom: 6, borderBottom: "1px dashed var(--ant-color-split, rgba(5,5,5,0.06))" }}>
            {targets ? (
              <Select style={{ width: 180 }} showSearch optionFilterProp="label" value={m.target || undefined} placeholder="فیلد مقصد"
                options={settableFields(targets).map((f) => ({ value: f.key, label: f.label }))} onChange={(target) => update(i, { target, mode: "value", value: null })} />
            ) : (
              <Input className="ltr" style={{ width: 180 }} value={m.target} placeholder="نام متغیر" onChange={(e) => update(i, { ...m, target: e.target.value })} />
            )}
            <span className="muted">←</span>
            <ValueSourceInput value={m} onChange={(v) => update(i, { ...m, ...v })} target={targetField} fields={ctx.fields} trigger={ctx.trigger} />
            <Button type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(mapping.filter((_, j) => j !== i))} />
          </Space>
        );
      })}
      <Button size="small" icon={<PlusOutlined />} onClick={() => onChange([...mapping, { target: "", mode: "field" }])}>نگاشت</Button>
    </Space>
  );
}

function StartProcessEditor({ action, set, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; ctx: ActionContext }) {
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      <Form.Item label="فرایند" style={{ marginBottom: 0 }}>
        <Select style={{ minWidth: 260 }} showSearch optionFilterProp="label" value={action.processKey || undefined} placeholder="فرایندی که شروع می‌شود"
          options={ctx.processes.map((p) => ({ value: p.key, label: p.name }))}
          onChange={(processKey) => set({ processKey, processName: ctx.processes.find((p) => p.key === processKey)?.name })} />
      </Form.Item>
      <Form.Item label="کلید کسب‌وکار" style={{ marginBottom: 0 }}>
        <Input value={action.businessKey ?? ""} onChange={(e) => set({ businessKey: e.target.value })} placeholder="{{$number}}" />
      </Form.Item>
      <Form.Item label="متغیرها" style={{ marginBottom: 0 }} extra="نام متغیر برابر کلید فیلد فرم شروع فرایند، اگر فرم شروع دارد">
        <MappingEditor mapping={action.mapping ?? []} onChange={(mapping) => set({ mapping })} ctx={ctx} />
      </Form.Item>
    </Space>
  );
}

function CreateRecordEditor({ action, set, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; ctx: ActionContext }) {
  const targetFields = useQuery({ queryKey: ["form-fields", action.formId], queryFn: () => automationApi.fields(action.formId!), enabled: !!action.formId });
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      <Form.Item label="فرم مقصد" style={{ marginBottom: 0 }}>
        <Select style={{ minWidth: 260 }} showSearch optionFilterProp="label" value={action.formId || undefined} placeholder="رکورد در کدام فرم ساخته شود؟"
          options={ctx.forms.filter((f) => f.currentVersion && f.permissions.includes("add")).map((f) => ({ value: f.id, label: f.title }))}
          onChange={(formId) => set({ formId, formTitle: ctx.forms.find((f) => f.id === formId)?.title, mapping: [] })} />
      </Form.Item>
      {action.formId && (
        <Form.Item label="مقدارها" style={{ marginBottom: 0 }}>
          <MappingEditor mapping={action.mapping ?? []} onChange={(mapping) => set({ mapping })} ctx={ctx} targets={targetFields.data ?? []} />
        </Form.Item>
      )}
    </Space>
  );
}

function WebhookEditor({ action, set, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; ctx: ActionContext }) {
  // the allow-list is edited in «یکپارچه‌سازی» (in a new tab: the rule being written stays as it is)
  const { can } = useAuth();
  const headers = Object.entries(action.headers ?? {});
  const setHeaders = (list: [string, string][]) => set({ headers: Object.fromEntries(list) });
  const allFields = action.fields === null || action.fields === undefined;
  const choosable = ctx.fields.filter((f) => !f.system && !f.sensitive && !["file", "files", "image", "signature", "grid"].includes(f.type));
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      {ctx.allowedHosts.length === 0 ? (
        <Alert type="warning" showIcon message="هیچ میزبانی برای فراخوانی بیرونی مجاز نشده است؛ مدیر یکپارچه‌سازی باید میزبان را در تنظیمات فرایندها بیفزاید."
          action={can("integrations") ? <Link to="/admin/integrations?tab=process" target="_blank">تنظیمات فرایندها</Link> : undefined} />
      ) : (
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
          میزبان‌های مجاز: <span className="ltr">{ctx.allowedHosts.join("، ")}</span>
        </Typography.Text>
      )}
      <Form.Item label="نشانی (POST)" style={{ marginBottom: 0 }}>
        <Input className="ltr" value={action.url ?? ""} onChange={(e) => set({ url: e.target.value })} placeholder="https://esb.bank.local/hooks/loans" />
      </Form.Item>
      <Form.Item label="فیلدهای ارسالی" style={{ marginBottom: 0 }} extra="فیلدهای حساس هرگز فرستاده نمی‌شوند">
        <Space wrap>
          <Switch checked={allFields} onChange={(all) => set({ fields: all ? null : [] })} checkedChildren="همهٔ فیلدهای مجاز" unCheckedChildren="انتخابی" />
          {!allFields && (
            <Select mode="multiple" style={{ minWidth: 260 }} value={action.fields ?? []} onChange={(fields) => set({ fields })}
              options={choosable.map((f) => ({ value: f.key, label: f.label }))} />
          )}
        </Space>
      </Form.Item>
      <Form.Item label="مقدارهای پیشین هم فرستاده شود" style={{ marginBottom: 0 }}>
        <Switch checked={!!action.includePrevious} onChange={(includePrevious) => set({ includePrevious })} />
      </Form.Item>
      <Form.Item label="سرآیندها" style={{ marginBottom: 0 }}>
        <Space direction="vertical">
          {headers.map(([k, v], i) => (
            <Space key={i}>
              <Input className="ltr" style={{ width: 160 }} value={k} placeholder="X-Source"
                onChange={(e) => setHeaders(headers.map((h, j) => (j === i ? [e.target.value, h[1]] : h)) as [string, string][])} />
              <Input className="ltr" style={{ width: 220 }} value={v}
                onChange={(e) => setHeaders(headers.map((h, j) => (j === i ? [h[0], e.target.value] : h)) as [string, string][])} />
              <Button type="text" danger icon={<DeleteOutlined />} onClick={() => setHeaders(headers.filter((_, j) => j !== i))} />
            </Space>
          ))}
          <Button size="small" icon={<PlusOutlined />} onClick={() => setHeaders([...headers, [`X-Header-${headers.length + 1}`, ""]])}>سرآیند</Button>
        </Space>
      </Form.Item>
      {!ctx.noSecrets && (
        <Form.Item label="سرآیند محرمانه" style={{ marginBottom: 0 }} extra="مانند Authorization؛ رمزنگاری‌شده نگه داشته می‌شود و دوباره نمایش داده نمی‌شود">
          <Space>
            <Input className="ltr" style={{ width: 160 }} value={action.secretHeader?.name ?? ""} placeholder="Authorization"
              onChange={(e) => set({ secretHeader: e.target.value ? { name: e.target.value, value: action.secretHeader?.value ?? "" } : null })} />
            <Input.Password className="ltr" style={{ width: 220 }} value={action.secretHeader?.value ?? ""} disabled={!action.secretHeader?.name}
              onChange={(e) => set({ secretHeader: { name: action.secretHeader?.name ?? "", value: e.target.value } })} />
          </Space>
        </Form.Item>
      )}
    </Space>
  );
}

function SetOwnerEditor({ action, set, ctx }: { action: RuleAction; set: (p: Partial<RuleAction>) => void; ctx: ActionContext }) {
  const users = principalFields(ctx.fields).filter((f) => f.type === "user");
  return (
    <Space wrap align="start">
      <Select style={{ width: 200 }} value={action.source ?? "user"} onChange={(source) => set({ source, field: undefined, user: null })}
        options={OWNER_SOURCES.filter((s) => s.value !== "actor" || ctx.trigger !== "schedule")} />
      {action.source === "field" && (
        <Select style={{ minWidth: 220 }} value={action.field} placeholder="فیلد کاربر" onChange={(field) => set({ field })}
          options={users.map((f) => ({ value: f.key, label: f.label }))} />
      )}
      {(action.source ?? "user") === "user" && (
        <FixedValueInput field={{ key: "_owner", label: "مالک", type: "user", sensitive: false, system: false, filterable: true }} value={action.user} onChange={(user) => set({ user: user as PrincipalValue | null })} />
      )}
    </Space>
  );
}
