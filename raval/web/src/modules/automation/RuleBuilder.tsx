import { useEffect, useMemo, useState } from "react";
import { Alert, Button, Card, Checkbox, Col, Dropdown, Empty, Form, Input, InputNumber, Radio, Row, Segmented, Select, Space, Spin, Switch, Tag, Typography, message } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, CheckCircleOutlined, DeleteOutlined, PlusOutlined, SaveOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { ApiError, errorMessage } from "@/app/api";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { PageHeader } from "@/components/PageHeader";
import { RqlInput } from "@/components/RqlInput";
import { faNum } from "@/lib/persian";
import { automationApi, type FieldInfo, type Rule, type RuleAction, type Trigger, type TriggerType } from "./api";
import { ActionEditor, type ActionContext } from "./ActionEditor";
import { DryRunPanel } from "./DryRunPanel";
import {
  ACTIONS, RECORD_STATUSES, SYSTEM_RQL_FIELDS, TRIGGERS, WEEKDAYS, actionLabel, conditionFields, defaultTrigger, describeAction, describeTrigger, emptyRule,
  errorsFor, move, newAction, otherErrors, quickCheck,
} from "./model";

/** «قاعدهٔ اتوماسیون»: trigger → condition → ordered actions, a live check against the server and a dry run. */
export function RuleBuilderPage() {
  const { id } = useParams();
  const [params] = useSearchParams();
  const rule = useQuery({ queryKey: ["automation-rule", id], queryFn: () => automationApi.rule(id!), enabled: !!id });
  if (id && rule.isLoading) return <div className="page"><Spin /></div>;
  if (id && !rule.data) return <div className="page"><Alert type="error" message={errorMessage(rule.error)} /></div>;
  const workspaceId = rule.data?.workspaceId ?? params.get("workspaceId");
  if (!workspaceId) return <div className="page"><Alert type="warning" message="فضای کاری قاعده مشخص نیست." /></div>;
  return <Builder key={id ?? "new"} initial={rule.data ?? emptyRule(workspaceId, params.get("formId"))} />;
}

function Builder({ initial }: { initial: Rule }) {
  const nav = useNavigate();
  const qc = useQueryClient();
  const [rule, setRule] = useState<Rule>(initial);
  const [errors, setErrors] = useState<Record<string, string[]>>();
  const [saving, setSaving] = useState(false);
  const isNew = !initial.id;
  // the actions after a transition of a form's workflow change in the form designer, not here
  const fromWorkflow = !!initial.workflowTransition;
  const canManage = !fromWorkflow && (isNew || initial.permissions?.manage !== false);

  // the allowed webhook hosts are shown to people who manage rules of the workspace or of the rule's form
  const meta = useQuery({ queryKey: ["automation-meta", rule.workspaceId, rule.formId ?? ""], queryFn: () => automationApi.meta(rule.workspaceId, rule.formId) });
  const forms = useQuery({ queryKey: ["automation-forms", rule.workspaceId], queryFn: () => automationApi.forms(rule.workspaceId) });
  const allForms = useQuery({ queryKey: ["automation-forms", "all"], queryFn: () => automationApi.forms("") });
  const processes = useQuery({ queryKey: ["automation-processes"], queryFn: automationApi.processes });
  const fieldsQ = useQuery({ queryKey: ["form-fields", rule.formId], queryFn: () => automationApi.fields(rule.formId!), enabled: !!rule.formId });
  const fields: FieldInfo[] = useMemo(
    () => (rule.formId ? fieldsQ.data ?? [] : (fieldsQ.data ?? []).filter((f) => f.system)),
    [rule.formId, fieldsQ.data],
  );
  const systemOnly: FieldInfo[] = useMemo(() => [
    { key: "$number", label: "شماره", type: "text", sensitive: false, system: true, filterable: true },
    { key: "$title", label: "عنوان", type: "text", sensitive: false, system: true, filterable: true },
    { key: "$status", label: "وضعیت", type: "select", sensitive: false, system: true, filterable: true, options: RECORD_STATUSES },
    { key: "$createdAt", label: "تاریخ ثبت", type: "datetime", sensitive: false, system: true, filterable: true },
    { key: "$createdBy", label: "ثبت‌کننده", type: "user", sensitive: false, system: true, filterable: true },
    { key: "$owner", label: "مالک", type: "user", sensitive: false, system: true, filterable: true },
  ], []);
  const usable = rule.formId ? fields : systemOnly;

  const set = (patch: Partial<Rule>) => setRule((r) => ({ ...r, ...patch }));
  const setAction = (i: number, a: RuleAction) => setRule((r) => ({ ...r, actions: r.actions.map((x, j) => (j === i ? a : x)) }));
  const ctx: ActionContext = {
    fields: usable,
    trigger: rule.trigger.type,
    forms: allForms.data ?? [],
    processes: processes.data ?? [],
    allowedHosts: meta.data?.allowedHosts ?? [],
  };
  const quick = quickCheck(rule);

  // a stale server check is confusing: clear it when the rule changes
  useEffect(() => setErrors(undefined), [rule]);

  const check = async () => {
    try {
      const r = await automationApi.validate(rule, initial.id);
      setErrors(r.valid ? {} : r.errors);
      if (r.valid) message.success("قاعده درست است.");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const save = async () => {
    setSaving(true);
    try {
      if (isNew) {
        const r = await automationApi.create(rule);
        message.success("قاعده ساخته شد.");
        await qc.invalidateQueries({ queryKey: ["automation-rules"] });
        nav(`/automation/rules/${r.id}`, { replace: true });
      } else {
        const r = await automationApi.update(initial.id!, rule);
        setRule((x) => ({ ...x, version: r.version }));
        message.success("قاعده ذخیره شد.");
        await qc.invalidateQueries({ queryKey: ["automation-rules"] });
        await qc.invalidateQueries({ queryKey: ["automation-rule", initial.id] });
      }
    } catch (e) {
      if (e instanceof ApiError && e.errors) setErrors(e.errors);
      message.error(errorMessage(e instanceof ApiError && e.errors ? new ApiError(e.status, e.code, e.message) : e));
    } finally {
      setSaving(false);
    }
  };

  const shownKeys = ["trigger", "condition", "conditionText", "actions"];
  const general = otherErrors(errors, shownKeys);

  return (
    <div className="page">
      <PageHeader
        title={isNew ? "قاعدهٔ اتوماسیون تازه" : rule.name || "قاعدهٔ اتوماسیون"}
        subtitle={describeTrigger(rule.trigger, usable)}
        actions={canManage && (
          <>
            <Button icon={<CheckCircleOutlined />} onClick={check}>بررسی</Button>
            <Button type="primary" icon={<SaveOutlined />} loading={saving} disabled={quick.length > 0} onClick={save}>ذخیره</Button>
          </>
        )}
      />
      {fromWorkflow ? (
        <Alert style={{ marginBottom: 12 }} type="info" showIcon
          message="این قاعده اقدام‌های پس از گذاری از گردش کار فرم است؛ آن را در طراح فرم («گردش کار») تغییر دهید و فرم را منتشر کنید."
          action={initial.formId && initial.permissions?.manage !== false ? <Button size="small" onClick={() => nav(`/forms/${initial.formId}/design`)}>طراح فرم</Button> : undefined} />
      ) : !canManage && <Alert style={{ marginBottom: 12 }} type="info" showIcon message="شما فقط می‌توانید این قاعده را ببینید." />}
      {meta.data && !meta.data.enabled && <Alert style={{ marginBottom: 12 }} type="warning" showIcon message="اتوماسیون در تنظیمات سامانه خاموش است؛ قاعده‌ها اجرا نمی‌شوند." />}
      {quick.length > 0 && <Alert style={{ marginBottom: 12 }} type="info" showIcon message="برای ذخیره:" description={<ul style={{ margin: 0 }}>{quick.map((q) => <li key={q}>{q}</li>)}</ul>} />}
      {general.length > 0 && <Alert style={{ marginBottom: 12 }} type="error" showIcon message={<ul style={{ margin: 0 }}>{general.map((g) => <li key={g}>{g}</li>)}</ul>} />}
      <Row gutter={[16, 16]}>
        <Col xs={24} xl={15}>
          <Space direction="vertical" style={{ width: "100%" }} size={16}>
            <Card size="small" title="۱. مشخصات">
              <Form layout="vertical">
                <Row gutter={12}>
                  <Col xs={24} md={12}>
                    <Form.Item label="نام قاعده" required>
                      <Input value={rule.name} onChange={(e) => set({ name: e.target.value })} placeholder="مثلاً: وام‌های بزرگ نیاز به تأیید دارند" />
                    </Form.Item>
                  </Col>
                  <Col xs={24} md={12}>
                    <Form.Item label="فرم" extra={isNew ? "قاعدهٔ «همهٔ فرم‌ها» فقط فیلدهای سیستمی را می‌شناسد." : "فرم قاعده پس از ساخت تغییر نمی‌کند."}>
                      <Select disabled={!isNew} value={rule.formId ?? ""} onChange={(v) => set({ formId: v || null, trigger: defaultTrigger(rule.trigger.type), condition: null, conditionText: null, actions: [] })}
                        options={[{ value: "", label: "همهٔ فرم‌های این فضای کاری" },
                          ...(forms.data ?? []).filter((f) => f.currentVersion).map((f) => ({ value: f.id, label: f.title }))]} />
                    </Form.Item>
                  </Col>
                </Row>
                <Form.Item label="توضیح">
                  <Input.TextArea autoSize={{ minRows: 1, maxRows: 3 }} value={rule.description ?? ""} onChange={(e) => set({ description: e.target.value })} />
                </Form.Item>
                <Space wrap size={24}>
                  <Form.Item label="فعال" style={{ marginBottom: 0 }}>
                    <Switch checked={rule.enabled} onChange={(enabled) => set({ enabled })} />
                  </Form.Item>
                  <Form.Item label="اجرا با هویت" style={{ marginBottom: 0 }} extra="قاعده با دسترسی‌های آخرین کسی که آن را ذخیره کرده اجرا می‌شود.">
                    <Radio.Group value={rule.runAs} onChange={(e) => set({ runAs: e.target.value })}>
                      <Radio value="owner">نویسندهٔ قاعده</Radio>
                      <Radio value="system" disabled={!meta.data?.canRunAsSystem}>سامانه (مدیر سامانه)</Radio>
                    </Radio.Group>
                  </Form.Item>
                  <Form.Item label="سقف اجرا برای هر رکورد در ساعت" style={{ marginBottom: 0 }}>
                    <InputNumber min={1} max={1000} value={rule.rateLimit} onChange={(v) => set({ rateLimit: v ?? 10 })} />
                  </Form.Item>
                </Space>
              </Form>
            </Card>

            <Card size="small" title="۲. محرک: چه وقت؟">
              <TriggerEditor trigger={rule.trigger} fields={usable} workspaceWide={!rule.formId}
                onChange={(trigger) => set({ trigger, condition: rule.trigger.type === trigger.type ? rule.condition : null })} />
              <Errors list={errorsFor(errors, "trigger")} />
            </Card>

            <Card size="small" title="۳. شرط: روی کدام رکوردها؟">
              <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>
                شرط روی رکورد کنونی و با دسترسی نویسندهٔ قاعده سنجیده می‌شود؛ بدون شرط، قاعده برای همهٔ رکوردها اجرا می‌شود.
                «کاربر» در شرط یعنی هویتی که قاعده با آن اجرا می‌شود.
              </Typography.Paragraph>
              <ConditionBuilder value={rule.condition} onChange={(condition) => set({ condition })} fields={conditionFields(usable, rule.trigger.type)} allowUserRefs />
              <Form.Item label="شرط به زبان پرس‌وجو (RQL، اختیاری)" style={{ marginTop: 12, marginBottom: 0 }}
                extra="با شرط بالا با هم سنجیده می‌شود؛ تاریخ‌های نسبی مثل today() در هر اجرا دوباره حساب می‌شوند.">
                <RqlInput value={rule.conditionText ?? ""} onChange={(text) => set({ conditionText: text.trim() ? text : null })}
                  source={rule.formId ? { formId: rule.formId } : undefined} fields={rule.formId ? undefined : SYSTEM_RQL_FIELDS}
                  placeholder="مثلاً: مبلغ > 5,000,000,000 و سررسید < today()" style={{ width: "100%" }} />
              </Form.Item>
              <Errors list={[...errorsFor(errors, "condition"), ...errorsFor(errors, "conditionText")]} />
            </Card>

            <Card size="small" title="۴. اقدام‌ها: چه کاری؟ (به ترتیب)"
              extra={
                <Dropdown menu={{ items: ACTIONS.map((a) => ({ key: a.value, label: <span>{a.label} <span className="muted" style={{ fontSize: 12 }}>— {a.help}</span></span> })),
                  onClick: ({ key }) => set({ actions: [...rule.actions, newAction(key as RuleAction["type"])] }) }}>
                  <Button size="small" type="primary" icon={<PlusOutlined />}>اقدام</Button>
                </Dropdown>
              }>
              {rule.actions.length === 0 ? <Empty description="هنوز اقدامی نیست" /> : (
                <Space direction="vertical" style={{ width: "100%" }} size={12}>
                  {rule.actions.map((a, i) => (
                    <Card key={a.id ?? i} size="small" type="inner"
                      title={<Space><Tag>{faNum(i + 1)}</Tag>{actionLabel(a.type)}<span className="muted" style={{ fontSize: 12 }}>{describeAction(a, usable)}</span></Space>}
                      extra={
                        <Space size={0}>
                          <Button type="text" size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => set({ actions: move(rule.actions, i, i - 1) })} />
                          <Button type="text" size="small" icon={<ArrowDownOutlined />} disabled={i === rule.actions.length - 1} onClick={() => set({ actions: move(rule.actions, i, i + 1) })} />
                          <Button type="text" size="small" danger icon={<DeleteOutlined />} onClick={() => set({ actions: rule.actions.filter((_, j) => j !== i) })} />
                        </Space>
                      }>
                      <Form layout="vertical">
                        <ActionEditor action={a} onChange={(x) => setAction(i, x)} ctx={ctx} />
                      </Form>
                      <Errors list={errorsFor(errors, `actions.${i}`)} />
                    </Card>
                  ))}
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    تغییر فیلد، نظر، ساخت رکورد، تغییر مالک و اعلان با هم در یک تراکنش انجام می‌شوند (اگر یکی خطا دهد هیچ‌کدام ذخیره نمی‌شود)؛
                    شروع فرایند پس از آن و وب‌هوک در پایان.
                  </Typography.Text>
                </Space>
              )}
              <Errors list={(errors?.["actions"] ?? [])} />
            </Card>
          </Space>
        </Col>
        <Col xs={24} xl={9}>
          <DryRunPanel rule={rule} ruleId={initial.id} />
        </Col>
      </Row>
    </div>
  );
}

function Errors({ list }: { list: string[] }) {
  if (!list.length) return null;
  return <Alert style={{ marginTop: 8 }} type="error" showIcon message={<ul style={{ margin: 0 }}>{list.map((e) => <li key={e}>{e}</li>)}</ul>} />;
}

/** «چه وقت؟»: the trigger and its options. */
export function TriggerEditor({ trigger, onChange, fields, workspaceWide }: {
  trigger: Trigger;
  onChange: (t: Trigger) => void;
  fields: FieldInfo[];
  workspaceWide: boolean;
}) {
  const types = TRIGGERS.filter((t) => !workspaceWide || t.value !== "schedule");
  const statusFields = [
    { value: "$status", label: "وضعیت رکورد" },
    ...(workspaceWide ? [] : fields.filter((f) => !f.system && (f.type === "select" || f.type === "radio")).map((f) => ({ value: f.key, label: f.label }))),
  ];
  const statusField = trigger.field ?? "$status";
  const statusOptions = statusField === "$status" ? RECORD_STATUSES : fields.find((f) => f.key === statusField)?.options ?? [];
  const help = TRIGGERS.find((t) => t.value === trigger.type)?.help;
  return (
    <Form layout="vertical">
      <Form.Item label="محرک" extra={help}>
        <Select style={{ minWidth: 240 }} value={trigger.type} options={types.map((t) => ({ value: t.value, label: t.label }))}
          onChange={(type: TriggerType) => onChange(defaultTrigger(type))} />
      </Form.Item>
      {trigger.type === "record.updated" && !workspaceWide && (
        <Form.Item label="فقط وقتی این فیلدها تغییر کنند (خالی = هر فیلد)">
          <Select mode="multiple" style={{ minWidth: 300 }} value={trigger.fields ?? []} onChange={(v) => onChange({ ...trigger, fields: v })}
            options={fields.filter((f) => !f.system).map((f) => ({ value: f.key, label: f.label }))} />
        </Form.Item>
      )}
      {trigger.type === "record.status" && (
        <Space wrap>
          <Form.Item label="فیلد وضعیت">
            <Select style={{ minWidth: 200 }} value={statusField} options={statusFields} onChange={(field) => onChange({ ...trigger, field, from: [], to: [] })} />
          </Form.Item>
          <Form.Item label="از (خالی = هر مقدار)">
            <Select mode="multiple" style={{ minWidth: 200 }} value={trigger.from ?? []} options={statusOptions} onChange={(from) => onChange({ ...trigger, from })} />
          </Form.Item>
          <Form.Item label="به (خالی = هر مقدار)">
            <Select mode="multiple" style={{ minWidth: 200 }} value={trigger.to ?? []} options={statusOptions} onChange={(to) => onChange({ ...trigger, to })} />
          </Form.Item>
        </Space>
      )}
      {trigger.type === "schedule" && trigger.schedule && (
        <Space wrap align="start">
          <Form.Item label="تکرار">
            <Segmented value={trigger.schedule.frequency} options={[{ value: "daily", label: "هر روز" }, { value: "weekly", label: "روزهای هفته" }]}
              onChange={(frequency) => onChange({ ...trigger, schedule: { ...trigger.schedule!, frequency: frequency as "daily" | "weekly" } })} />
          </Form.Item>
          <Form.Item label="ساعت (وقت تهران)">
            <Input className="ltr" style={{ width: 100 }} value={trigger.schedule.time} placeholder="08:30"
              onChange={(e) => onChange({ ...trigger, schedule: { ...trigger.schedule!, time: e.target.value } })} />
          </Form.Item>
          {trigger.schedule.frequency === "weekly" && (
            <Form.Item label="روزها">
              <Checkbox.Group value={trigger.schedule.weekdays} options={WEEKDAYS.map((d, i) => ({ value: i, label: d }))}
                onChange={(weekdays) => onChange({ ...trigger, schedule: { ...trigger.schedule!, weekdays: weekdays as number[] } })} />
            </Form.Item>
          )}
        </Space>
      )}
      {trigger.type === "manual" && (
        <Form.Item label="عنوان دکمه در صفحهٔ رکورد">
          <Input style={{ maxWidth: 300 }} value={trigger.label ?? ""} onChange={(e) => onChange({ ...trigger, label: e.target.value || null })} placeholder="ارجاع به کارشناس" />
        </Form.Item>
      )}
      <Typography.Text type="secondary">{describeTrigger(trigger, fields)}</Typography.Text>
    </Form>
  );
}
