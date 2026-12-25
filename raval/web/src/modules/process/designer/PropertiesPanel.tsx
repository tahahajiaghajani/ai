// The designer's own RTL properties panel (AntD): one section per kind of BPMN element, all settings written to
// standard BPMN where it exists (names, conditions, timers, multi-instance, scripts, called process) and to
// <raval:config> for the rest (forms, field states, assignment, due, reminders, escalation, connectors …).
import { useEffect, useMemo, useReducer, useState } from "react";
import { AutoComplete, Button, Checkbox, Col, Collapse, Divider, Form, InputNumber, Radio, Row, Select, Switch, Tag, Typography } from "antd";
import { TableOutlined } from "@ant-design/icons";
import { useQueries, useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { ConditionBuilder, type FieldDef } from "@/components/ConditionBuilder";
import { faNum } from "@/lib/persian";
import { elementType, formalExpression, readConfig, writeConfig, type BpmnElement } from "../bpmn/bpmn";
import { processApi, useReference } from "../api";
import { AssignmentEditor, ConnectorEditor, DurationInput, Field, LazyInput, ListEditor, personVariablesOf, type PersonVariable } from "./editors";
import { FIELD_STATE_COLORS, fieldStateLabel } from "./fieldStates";
import { DueEditor, EscalationsEditor } from "./sla";
import { CommitteeEditor } from "./committee";

const ACTIONS = [
  { value: "forward", label: "ارجاع" },
  { value: "cc", label: "رونوشت" },
  { value: "return", label: "برگشت" },
  { value: "requestInfo", label: "درخواست اطلاعات" },
  { value: "delegate", label: "تفویض" },
];

const TYPE_LABEL: Record<string, string> = {
  process: "فرایند", startEvent: "رویداد شروع", endEvent: "رویداد پایان", userTask: "کار کاربر", manualTask: "کار دستی", serviceTask: "کار سرویس",
  scriptTask: "اسکریپت", businessRuleTask: "قاعدهٔ کسب‌وکار", sendTask: "ارسال پیام", receiveTask: "دریافت پیام", callActivity: "فراخوانی فرایند",
  subProcess: "زیرفرایند", exclusiveGateway: "دروازهٔ انحصاری", parallelGateway: "دروازهٔ موازی", inclusiveGateway: "دروازهٔ فراگیر",
  eventBasedGateway: "دروازهٔ رویدادمحور", intermediateCatchEvent: "رویداد انتظار", intermediateThrowEvent: "رویداد ارسالی", boundaryEvent: "رویداد مرزی",
  sequenceFlow: "جریان", task: "کار", lane: "خط (lane)", participant: "استخر (pool)", collaboration: "همکاری",
};

/** The forms module's list (optional; the panel works with typed keys when it is not installed). */
function useFormKeys() {
  return useQuery({
    queryKey: ["forms-for-process"],
    queryFn: async (): Promise<{ key: string; title: string }[]> => {
      try {
        const r = await api.get<any>("/forms");
        const list = Array.isArray(r) ? r : r?.items ?? [];
        return list.filter((f: any) => f?.key).map((f: any) => ({ key: f.key as string, title: (f.title ?? f.name ?? f.key) as string }));
      } catch {
        return [];
      }
    },
    staleTime: 60_000,
  });
}

export function useFormFields(key?: string | null) {
  return useQuery({ queryKey: ["form-fields", key], queryFn: () => processApi.formFields(key!), enabled: !!key, retry: false });
}

/** The case's person variables: the person fields of the forms the model's start events and tasks show. */
export function usePersonVariables(modeler: any): PersonVariable[] {
  const keys: string[] = [];
  for (const e of modeler?.get("elementRegistry").filter((x: any) => /^bpmn:(StartEvent|UserTask|ManualTask)$/.test(x.type)) ?? []) {
    const k = readConfig(e.businessObject).form?.key;
    if (typeof k === "string" && k && !keys.includes(k)) keys.push(k);
  }
  const forms = useQueries({ queries: keys.map((key) => ({ queryKey: ["form-fields", key], queryFn: () => processApi.formFields(key), retry: false })) });
  return personVariablesOf(forms.map((f) => f.data));
}

/** The model's decision tables are those of its process's workspace (workspaceId). */
export function PropertiesPanel({ modeler, element, onOpenMatrix, workspaceId }: {
  modeler: any; element: BpmnElement | null; onOpenMatrix: (formKey?: string) => void; workspaceId?: string;
}) {
  const [, force] = useReducer((x: number) => x + 1, 0);
  // an external label (of an event, a gateway or a flow) stands for the element it labels
  const target = (element?.type === "label" ? element.labelTarget : element) ?? modeler?.get("canvas").getRootElement();
  useEffect(() => {
    if (!modeler) return;
    const h = (e: any) => { if (!target || e.element?.id === target.id) force(); };
    modeler.on("element.changed", h);
    return () => modeler.off("element.changed", h);
  }, [modeler, target]);
  const ref = useReference(workspaceId);
  const forms = useFormKeys();
  const personVariables = usePersonVariables(modeler);
  if (!modeler || !target) return null;
  const type = elementType(target);
  const bo = target.businessObject;
  const cfg = readConfig(bo);
  const modeling = modeler.get("modeling");
  const setCfg = (patch: Record<string, any>) => writeConfig(modeler, target, { ...cfg, ...patch });
  const update = (props: Record<string, any>) => modeling.updateProperties(target, props);
  const registry = modeler.get("elementRegistry");
  const userTasks = registry.filter((e: any) => e.type === "bpmn:UserTask" || e.type === "bpmn:ManualTask").map((e: any) => ({ id: e.id, name: e.businessObject.name || e.id }));
  const roles = ref.data?.roles ?? [];
  const unitKinds = (ref.data?.unitKinds ?? []).map((u: any) => u.kind);
  const skills = ref.data?.skills ?? [];
  const decisions = ref.data?.decisions ?? [];
  const isActivity = /Task$|^subProcess$|^callActivity$|^task$/.test(type);
  const eventDef = bo.eventDefinitions?.[0];
  const eventKind = eventDef ? eventDef.$type.replace("bpmn:", "").replace("EventDefinition", "").toLowerCase() : undefined;
  const formOptions = (forms.data ?? []).map((f) => ({ value: f.key, label: `${f.title} (${f.key})` }));

  return (
    <Form layout="vertical" size="small" key={target.id}>
      <Typography.Title level={5} style={{ marginTop: 0 }}>
        {TYPE_LABEL[type] ?? type} {bo.name && <span className="muted">— {bo.name}</span>}
      </Typography.Title>
      <div className="muted ltr" style={{ fontSize: 11, marginBottom: 8 }}>{target.id}</div>

      {type !== "process" && type !== "collaboration" && (
        <Field label="نام">
          <LazyInput value={bo.name} onCommit={(name) => update({ name: name || undefined })} />
        </Field>
      )}

      {type === "process" && <ProcessSection cfg={cfg} setCfg={setCfg} bo={bo} update={update} onOpenMatrix={onOpenMatrix} decisions={decisions} />}

      {type === "startEvent" && !eventDef && (
        <FormSection cfg={cfg} setCfg={setCfg} formOptions={formOptions} onOpenMatrix={onOpenMatrix} start />
      )}

      {(type === "userTask" || type === "manualTask") && (
        <TaskSection cfg={cfg} setCfg={setCfg} type={type} roles={roles} unitKinds={unitKinds} skills={skills} userTasks={userTasks.filter((t: any) => t.id !== target.id)}
          formOptions={formOptions} onOpenMatrix={onOpenMatrix} decisions={decisions} personVariables={personVariables} />
      )}

      {(type === "serviceTask" || type === "sendTask") && (
        <>
          {type === "sendTask" && !cfg.connector && (
            <Field label="نام پیام" help="بدون اتصال، کار ارسال این پیام را برای فرایند دیگر می‌فرستد">
              <LazyInput value={cfg.message} onCommit={(message) => setCfg({ message })} />
            </Field>
          )}
          <ConnectorEditor value={cfg.connector} onChange={(connector) => setCfg({ connector })} decisions={decisions} connections={ref.data?.connections ?? []} />
        </>
      )}

      {type === "scriptTask" && (
        <Field label="اسکریپت JavaScript" help="vars متغیرهای فرایند است؛ vars.x = … یا return { x: … } متغیر می‌سازد. دسترسی به شبکه و فایل ندارد.">
          <LazyInput textarea rows={8} ltr value={bo.script} onCommit={(script) => update({ scriptFormat: "javascript", script })} />
        </Field>
      )}

      {type === "businessRuleTask" && (
        <>
          <Field label="جدول تصمیم">
            <Select showSearch optionFilterProp="label" value={cfg.decisionKey} onChange={(decisionKey) => setCfg({ decisionKey })}
              options={decisions.map((d: any) => ({ value: d.key, label: d.name }))} />
          </Field>
          <Field label="متغیر نتیجه"><LazyInput ltr value={cfg.resultVariable} placeholder="decision" onCommit={(resultVariable) => setCfg({ resultVariable })} /></Field>
          <Checkbox checked={!!cfg.spreadOutputs} onChange={(e) => setCfg({ spreadOutputs: e.target.checked })}>هر خروجی در متغیر هم‌نام</Checkbox>
        </>
      )}

      {type === "receiveTask" && (
        <>
          <Field label="نام پیام"><LazyInput value={cfg.message ?? bo.messageRef?.name} onCommit={(message) => setCfg({ message })} /></Field>
          <Field label="کلید همبستگی" help="عبارت؛ پیش‌فرض: کلید کسب‌وکار پرونده"><LazyInput ltr value={cfg.correlationKey} onCommit={(correlationKey) => setCfg({ correlationKey })} /></Field>
        </>
      )}

      {type === "callActivity" && <CallSection cfg={cfg} setCfg={setCfg} bo={bo} update={update} processes={ref.data?.processes ?? []} />}

      {(type === "exclusiveGateway" || type === "inclusiveGateway") && (
        <Field label="مسیر پیش‌فرض" help="وقتی هیچ شرطی برقرار نیست">
          <Select allowClear value={bo.default?.id} onChange={(id) => update({ default: id ? registry.get(id)?.businessObject : undefined })}
            options={(bo.outgoing ?? []).map((f: any) => ({ value: f.id, label: f.name || `به «${f.targetRef?.name || f.targetRef?.id}»` }))} />
        </Field>
      )}

      {type === "sequenceFlow" && <FlowSection modeler={modeler} target={target} cfg={cfg} setCfg={setCfg} />}

      {eventDef && (
        <EventSection modeler={modeler} target={target} type={type} kind={eventKind!} def={eventDef} cfg={cfg} setCfg={setCfg} />
      )}

      {type === "boundaryEvent" && (
        <Field label="قطع‌کننده" help="خاموش: کار ادامه می‌یابد و مسیر رویداد هم اجرا می‌شود (یادآوری، تشدید)">
          <Switch checked={bo.cancelActivity !== false} onChange={(cancelActivity) => update({ cancelActivity })} />
        </Field>
      )}

      {type === "lane" && (
        <Field label="قاعدهٔ تخصیص پیش‌فرض این خط">
          <AssignmentEditor value={cfg.assignment} onChange={(assignment) => setCfg({ assignment })} roles={roles} unitKinds={unitKinds} skills={skills} userTasks={userTasks} allowNone
            personVariables={personVariables} />
        </Field>
      )}

      {isActivity && type !== "subProcess" && <MultiInstanceSection modeler={modeler} target={target} bo={bo} cfg={cfg} setCfg={setCfg} userTask={type === "userTask"} />}
      {isActivity && (
        <Field label="اجرای ناهمگام پیش از شروع" help="پاسخ کاربر منتظر این مرحله نمی‌ماند">
          <Switch checked={!!cfg.asyncBefore} onChange={(asyncBefore) => setCfg({ asyncBefore })} />
        </Field>
      )}
    </Form>
  );
}

// ------------------------------------------------------------------------------------------ sections
function ProcessSection({ cfg, setCfg, onOpenMatrix, decisions }: {
  cfg: any; setCfg: (p: any) => void; bo: any; update: (p: any) => void; onOpenMatrix: (k?: string) => void; decisions: { key: string; name: string }[];
}) {
  return (
    <>
      <Divider plain>شماره و عنوان پرونده</Divider>
      <Row gutter={8}>
        <Col span={14}><Field label="پیشوند شماره" help="شماره: پیشوند-سال شمسی-ردیف، مثل LN-1405-00042"><LazyInput ltr value={cfg.numbering?.prefix} onCommit={(prefix) => setCfg({ numbering: { ...cfg.numbering, prefix } })} /></Field></Col>
        <Col span={10}><Field label="تعداد رقم"><InputNumber min={1} max={12} value={cfg.numbering?.digits ?? 5} onChange={(digits) => setCfg({ numbering: { ...cfg.numbering, digits } })} style={{ width: "100%" }} /></Field></Col>
      </Row>
      <Field label="قالب عنوان" help="مثل: وام {{fullName}} — {{amount}}"><LazyInput value={cfg.titleTemplate} onCommit={(titleTemplate) => setCfg({ titleTemplate })} /></Field>
      <Divider plain>مهلت پرونده (SLA)</Divider>
      <DueEditor value={cfg.due} onChange={(due) => setCfg({ due })} decisions={decisions} />
      <Field label="متغیرهای حساس" help="هرگز به هوش مصنوعی فرستاده نمی‌شوند (فیلدهای حساس فرم‌ها خودکار حساب می‌شوند)">
        <Select mode="tags" value={cfg.sensitiveVariables ?? []} onChange={(sensitiveVariables) => setCfg({ sensitiveVariables })} tokenSeparators={[",", "،"]} />
      </Field>
      <Button icon={<TableOutlined />} block onClick={() => onOpenMatrix()}>ماتریس وضعیت فیلدها در مراحل</Button>
    </>
  );
}

function FormSection({ cfg, setCfg, formOptions, onOpenMatrix, start }: { cfg: any; setCfg: (p: any) => void; formOptions: { value: string; label: string }[]; onOpenMatrix: (k?: string) => void; start?: boolean }) {
  const form = cfg.form ?? {};
  const setForm = (patch: any) => setCfg({ form: { ...form, ...patch } });
  const fields = useFormFields(form.key);
  const fieldLabel = (key: string) => fields.data?.fields.find((f) => f.key === key)?.label ?? key;
  return (
    <>
      <Divider plain>{start ? "فرم شروع" : "فرم"}</Divider>
      <Field label="فرم">
        <AutoComplete value={form.key} options={formOptions} onChange={(key) => setForm({ key })} placeholder="کلید فرم" filterOption={(i, o) => (o?.label ?? "").includes(i) || (o?.value ?? "").includes(i)} />
      </Field>
      {form.key && (
        <>
          <Row gutter={8}>
            <Col span={12}>
              <Field label="نسخهٔ فرم">
                <Select value={form.version ?? "latest"} onChange={(version) => setForm({ version: version === "latest" ? undefined : version })}
                  options={[{ value: "latest", label: "آخرین نسخهٔ منتشرشده" }, ...[1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map((n) => ({ value: n, label: `نسخهٔ ${faNum(n)}` }))]} />
              </Field>
            </Col>
            {!start && (
              <Col span={12}>
                <Field label="رکورد" help="پرونده: همان رکورد اصلی پرونده ویرایش می‌شود؛ کار: هر کار رکورد خودش را دارد">
                  <Select value={form.mode ?? "auto"} onChange={(mode) => setForm({ mode: mode === "auto" ? undefined : mode })}
                    options={[{ value: "auto", label: "خودکار" }, { value: "case", label: "رکورد پرونده" }, { value: "task", label: "رکورد جدا" }]} />
                </Field>
              </Col>
            )}
          </Row>
          <Field label="وضعیت پیش‌فرض فیلدها">
            <Select value={cfg.defaultFieldState ?? "schema"} onChange={(s) => setCfg({ defaultFieldState: s === "schema" ? undefined : s })}
              options={[{ value: "schema", label: "مطابق طراحی فرم" }, { value: "readonly", label: "فقط خواندنی" }, { value: "hidden", label: "پنهان" }, { value: "editable", label: "قابل ویرایش" }]} />
          </Field>
          <div style={{ marginBottom: 8 }}>
            {Object.entries(cfg.fieldStates ?? {}).map(([k, s]) => (
              <Tag key={k} color={FIELD_STATE_COLORS[String(s)]}>{fieldLabel(k)}: {fieldStateLabel(String(s))}</Tag>
            ))}
          </div>
          <Button icon={<TableOutlined />} block onClick={() => onOpenMatrix(form.key)}>وضعیت فیلدها در این مرحله و مراحل دیگر</Button>
        </>
      )}
    </>
  );
}

function TaskSection({ cfg, setCfg, type, roles, unitKinds, skills, userTasks, formOptions, onOpenMatrix, decisions, personVariables }: {
  cfg: any; setCfg: (p: any) => void; type: string; roles: any[]; unitKinds: string[]; skills: any[]; userTasks: { id: string; name: string }[];
  formOptions: { value: string; label: string }[]; onOpenMatrix: (k?: string) => void; decisions: { key: string; name: string }[];
  personVariables: PersonVariable[];
}) {
  const outcomes = cfg.outcomes as any[] | undefined;
  return (
    <>
      <Divider plain>انجام‌دهنده</Divider>
      <AssignmentEditor value={cfg.assignment} onChange={(assignment) => setCfg({ assignment })} roles={roles} unitKinds={unitKinds} skills={skills} userTasks={userTasks}
        allowNone={type === "manualTask"} personVariables={personVariables} />
      <Row gutter={8} style={{ marginTop: 8 }}>
        <Col span={12}><Field label="مرحلهٔ تأیید" help="اصل چهار چشم: آغازگر و انجام‌دهندهٔ مراحل انحصاری نمی‌توانند تأیید کنند"><Switch checked={!!cfg.approval} onChange={(approval) => setCfg({ approval })} /></Field></Col>
        <Col span={12}><Field label="مرحلهٔ انحصاری" help="انجام‌دهندهٔ این مرحله نمی‌تواند مراحل تأیید بعدی را انجام دهد"><Switch checked={!!cfg.exclusive} onChange={(exclusive) => setCfg({ exclusive })} /></Field></Col>
      </Row>
      <FormSection cfg={cfg} setCfg={setCfg} formOptions={formOptions} onOpenMatrix={onOpenMatrix} />
      <Divider plain>نتیجه‌ها</Divider>
      <ListEditor
        value={outcomes ?? (cfg.approval ? [{ key: "approve", label: "تأیید", type: "positive" }, { key: "reject", label: "رد", type: "negative", requireComment: true }] : [])}
        empty={{ key: "", label: "", type: "positive" }}
        onChange={(o) => setCfg({ outcomes: o })}
        addLabel="نتیجهٔ تازه"
        columns={[
          { key: "key", placeholder: "کلید", ltr: true, width: 80 },
          { key: "label", placeholder: "برچسب" },
          { key: "type", placeholder: "نوع", width: 80, render: (v, set) => <Select size="small" value={v ?? "positive"} onChange={set} options={[{ value: "positive", label: "مثبت" }, { value: "negative", label: "منفی" }, { value: "neutral", label: "خنثی" }]} /> },
          { key: "requireComment", placeholder: "", width: 40, render: (v, set) => <Checkbox checked={!!v} onChange={(e) => set(e.target.checked)} title="توضیح الزامی" /> },
        ]}
      />
      <div className="muted" style={{ fontSize: 12 }}>نتیجه در متغیر outcome و tasks.&lt;شناسه&gt;.outcome ثبت می‌شود.</div>
      <Collapse
        size="small"
        style={{ marginTop: 10 }}
        items={[
          {
            key: "sla", label: "مهلت، یادآوری و تشدید", children: (
              <>
                <DueEditor value={cfg.due} onChange={(due) => setCfg({ due })} decisions={decisions} />
                <Field label="یادآوری‌ها">
                  <ListEditor value={cfg.reminders} empty={{ after: "PT4H", repeat: "", times: 1 }} onChange={(reminders) => setCfg({ reminders })}
                    columns={[
                      { key: "after", placeholder: "پس از", ltr: true },
                      { key: "repeat", placeholder: "تکرار هر", ltr: true },
                      { key: "times", placeholder: "بار", width: 60, render: (v, set) => <InputNumber size="small" min={1} value={v} onChange={set} style={{ width: "100%" }} /> },
                    ]} />
                </Field>
                <Field label="سطح‌های تشدید" help="در زمان هدف، در مهلت یا پس از آن: اعلان یا سپردن کار به یک شخص، سمت، رئیس واحد یا صف">
                  <EscalationsEditor
                    value={[...(cfg.escalation ? [cfg.escalation] : []), ...(cfg.escalations ?? [])]}
                    onChange={(rows) => setCfg({ escalations: rows.length ? rows : undefined, escalation: undefined })}
                    roles={roles} unitKinds={unitKinds} userTasks={userTasks} skills={skills} hasDue={!!cfg.due} personVariables={personVariables} />
                </Field>
              </>
            ),
          },
          {
            key: "actions", label: "کنش‌های مجاز کارتابل", children: (
              <Checkbox.Group value={cfg.actions ?? ACTIONS.map((a) => a.value)} options={ACTIONS} onChange={(a) => setCfg({ actions: a.length === ACTIONS.length ? undefined : a })} />
            ),
          },
          {
            key: "more", label: "بیشتر", children: (
              <>
                <Field label="عنوان کار" help="قالب، مثل: بررسی وام {{fullName}}"><LazyInput value={cfg.title} onCommit={(title) => setCfg({ title })} /></Field>
                <Field label="شرح"><LazyInput textarea value={cfg.description} onCommit={(description) => setCfg({ description })} /></Field>
                <Row gutter={8}>
                  <Col span={12}><Field label="اولویت"><InputNumber value={cfg.priority} onChange={(priority) => setCfg({ priority })} style={{ width: "100%" }} /></Field></Col>
                  <Col span={12}><Field label="متغیر نتیجه"><LazyInput ltr value={cfg.outcomeVariable} onCommit={(outcomeVariable) => setCfg({ outcomeVariable })} /></Field></Col>
                </Row>
              </>
            ),
          },
        ]}
      />
    </>
  );
}

function CallSection({ cfg, setCfg, bo, update, processes }: { cfg: any; setCfg: (p: any) => void; bo: any; update: (p: any) => void; processes: any[] }) {
  return (
    <>
      <Field label="فرایند فراخوانی‌شده">
        <Select showSearch optionFilterProp="label" value={bo.calledElement} onChange={(calledElement) => update({ calledElement })}
          options={processes.map((p: any) => ({ value: p.key, label: p.name }))} />
      </Field>
      <Row gutter={8}>
        <Col span={14}>
          <Field label="نسخه">
            <Radio.Group value={cfg.binding ?? "latest"} onChange={(e) => setCfg({ binding: e.target.value })}>
              <Radio value="latest">آخرین</Radio>
              <Radio value="fixed">ثابت</Radio>
            </Radio.Group>
          </Field>
        </Col>
        {cfg.binding === "fixed" && <Col span={10}><Field label="شمارهٔ نسخه"><InputNumber min={1} value={cfg.version} onChange={(version) => setCfg({ version })} style={{ width: "100%" }} /></Field></Col>}
      </Row>
      <MappingEditor label="ورودی‌ها" value={cfg.inputs} onChange={(inputs) => setCfg({ inputs })} />
      <MappingEditor label="خروجی‌ها" value={cfg.outputs} onChange={(outputs) => setCfg({ outputs })} />
    </>
  );
}

function MappingEditor({ label, value, onChange }: { label: string; value: any; onChange: (v: any) => void }) {
  const mode = Array.isArray(value) ? "list" : value === "none" ? "none" : "all";
  return (
    <Field label={label}>
      <Radio.Group value={mode} onChange={(e) => onChange(e.target.value === "list" ? [] : e.target.value === "none" ? "none" : undefined)} style={{ marginBottom: 6 }}>
        <Radio value="all">همهٔ متغیرها</Radio>
        <Radio value="list">نگاشت</Radio>
        <Radio value="none">هیچ</Radio>
      </Radio.Group>
      {mode === "list" && (
        <ListEditor value={value} empty={{ source: "", target: "" }} onChange={onChange}
          columns={[{ key: "source", placeholder: "از (متغیر یا عبارت)", ltr: true }, { key: "target", placeholder: "به", ltr: true }]} />
      )}
    </Field>
  );
}

function FlowSection({ modeler, target, cfg, setCfg }: { modeler: any; target: any; cfg: any; setCfg: (p: any) => void }) {
  const bo = target.businessObject;
  const source = bo.sourceRef;
  const isDefault = source?.default?.id === bo.id;
  const expr: string = bo.conditionExpression?.body ?? "";
  const [mode, setMode] = useState<"expression" | "builder">(cfg.condition ? "builder" : "expression");
  const startForm = useMemo(() => {
    const starts = modeler.get("elementRegistry").filter((e: any) => e.type === "bpmn:StartEvent");
    for (const s of starts) {
      const k = readConfig(s.businessObject).form?.key;
      if (k) return k as string;
    }
    return undefined;
  }, [modeler]);
  const fields = useFormFields(startForm);
  const tasks = modeler.get("elementRegistry").filter((e: any) => e.type === "bpmn:UserTask");
  const fieldDefs: FieldDef[] = [
    ...(fields.data?.fields ?? []).map((f) => ({ key: f.key, label: f.label, type: f.type === "number" || f.type === "currency" ? "number" : "text", options: f.options.length ? f.options : undefined })),
    { key: "outcome", label: "نتیجهٔ آخرین مرحله", options: [{ value: "approve", label: "تأیید" }, { value: "reject", label: "رد" }] },
    ...tasks.map((t: any) => ({ key: `tasks.${t.id}.outcome`, label: `نتیجهٔ «${t.businessObject.name || t.id}»`, options: [{ value: "approve", label: "تأیید" }, { value: "reject", label: "رد" }] })),
  ];
  const sourceType = source ? elementType({ type: source.$type }) : "";
  if (isDefault) return <Tag color="blue">مسیر پیش‌فرض (بدون شرط)</Tag>;
  if (sourceType === "parallelGateway" || sourceType === "eventBasedGateway") return <span className="muted">این جریان شرط ندارد.</span>;
  return (
    <>
      <Field label="شرط">
        <Radio.Group value={mode} onChange={(e) => setMode(e.target.value)} style={{ marginBottom: 8 }}>
          <Radio value="expression">عبارت</Radio>
          <Radio value="builder">سازندهٔ شرط</Radio>
        </Radio.Group>
        {mode === "expression" ? (
          <LazyInput textarea rows={3} ltr value={expr} placeholder='amount > 500000000 && tasks.review.outcome == "approve"'
            onCommit={(x) => {
              modeler.get("modeling").updateProperties(target, { conditionExpression: formalExpression(modeler, x) });
              if (cfg.condition) setCfg({ condition: undefined });
            }} />
        ) : (
          <ConditionBuilder value={cfg.condition ?? null} fields={fieldDefs}
            onChange={(condition) => {
              setCfg({ condition: condition ?? undefined });
              if (bo.conditionExpression) modeler.get("modeling").updateProperties(target, { conditionExpression: undefined });
            }} />
        )}
      </Field>
    </>
  );
}

function EventSection({ modeler, target, type, kind, def, cfg, setCfg }: { modeler: any; target: any; type: string; kind: string; def: any; cfg: any; setCfg: (p: any) => void }) {
  const modeling = modeler.get("modeling");
  if (kind === "timer") {
    const current = def.timeDuration ? "duration" : def.timeDate ? "date" : def.timeCycle ? (String(def.timeCycle.body ?? "").startsWith("cron:") ? "cron" : "cycle") : "duration";
    const raw = (def.timeDuration ?? def.timeDate ?? def.timeCycle)?.body ?? "";
    const value = current === "cron" ? raw.replace(/^cron:/, "") : raw;
    const write = (t: string, v: string) => {
      const prop = t === "duration" ? "timeDuration" : t === "date" ? "timeDate" : "timeCycle";
      modeling.updateModdleProperties(target, def, {
        timeDuration: undefined, timeDate: undefined, timeCycle: undefined,
        [prop]: formalExpression(modeler, t === "cron" && v ? `cron:${v}` : v),
      });
    };
    return (
      <>
        <Divider plain>زمان‌سنج</Divider>
        <Field label="نوع">
          <Select value={current} onChange={(t) => write(t, "")} options={[
            { value: "duration", label: "مدت (P3D، PT4H)" }, { value: "date", label: "تاریخ (1405/01/01 08:00 یا ISO)" },
            { value: "cycle", label: "تکرار (R3/PT1H)" }, { value: "cron", label: "زمان‌بندی شمسی (دقیقه ساعت روز ماه روزِهفته)" },
          ]} />
        </Field>
        <Field label="مقدار" help="عبارت هم مجاز است: ${followUpDate}">
          {current === "duration" ? <DurationInput value={value} onChange={(v) => write("duration", v ?? "")} /> : <LazyInput ltr value={value} onCommit={(v) => write(current, v)} />}
        </Field>
        {(current === "duration" || current === "cycle") && (
          <Field label="زمان کاری"><Switch checked={!!cfg.businessTime} onChange={(businessTime) => setCfg({ businessTime })} /></Field>
        )}
      </>
    );
  }
  if (kind === "message") {
    return (
      <>
        <Field label="نام پیام"><LazyInput value={cfg.message ?? def.messageRef?.name} onCommit={(message) => setCfg({ message })} /></Field>
        <Field label="کلید همبستگی" help="عبارت؛ پیش‌فرض: کلید کسب‌وکار پرونده"><LazyInput ltr value={cfg.correlationKey} onCommit={(correlationKey) => setCfg({ correlationKey })} /></Field>
        {(type === "intermediateThrowEvent" || type === "endEvent") && (
          <Field label="متغیرهای ارسالی" help="all = همه">
            <Select mode="tags" value={cfg.variables === "all" ? ["all"] : cfg.variables ?? []} onChange={(v: string[]) => setCfg({ variables: v.includes("all") ? "all" : v })} />
          </Field>
        )}
      </>
    );
  }
  if (kind === "signal") return <Field label="نام سیگنال"><LazyInput value={cfg.signal ?? def.signalRef?.name} onCommit={(signal) => setCfg({ signal })} /></Field>;
  if (kind === "error")
    return (
      <Field label="کد خطا" help={type === "boundaryEvent" ? "خالی = همهٔ خطاها (و خطای فنی پس از تلاش‌ها)" : "خطای پرتاب‌شده"}>
        <LazyInput ltr value={cfg.errorCode ?? def.errorRef?.errorCode} onCommit={(errorCode) => setCfg({ errorCode })} />
      </Field>
    );
  if (kind === "link") return <Field label="نام پیوند"><LazyInput value={def.name} onCommit={(name) => modeling.updateModdleProperties(target, def, { name })} /></Field>;
  if (kind === "terminate") return <Tag>پایان قطعی: همهٔ مسیرهای باز این محدوده بسته می‌شوند</Tag>;
  return null;
}

const APPROVAL_OUTCOMES = [{ key: "approve", label: "تأیید" }, { key: "reject", label: "رد" }];

function MultiInstanceSection({ modeler, target, bo, cfg, setCfg, userTask }: { modeler: any; target: any; bo: any; cfg: any; setCfg: (p: any) => void; userTask: boolean }) {
  const lc = bo.loopCharacteristics;
  const mode = !lc || lc.$type !== "bpmn:MultiInstanceLoopCharacteristics" ? "none" : lc.isSequential ? "sequential" : "parallel";
  const mi = cfg.multiInstance ?? {};
  const committee = userTask && !!cfg.committee;
  const write = (m: string, cardinality?: string, completion?: string) => {
    const modeling = modeler.get("modeling");
    if (m === "none") {
      modeling.updateProperties(target, { loopCharacteristics: undefined });
      setCfg({ multiInstance: undefined, committee: undefined });
      return;
    }
    const moddle = modeler.get("moddle");
    modeling.updateProperties(target, {
      loopCharacteristics: moddle.create("bpmn:MultiInstanceLoopCharacteristics", {
        isSequential: m === "sequential",
        loopCardinality: formalExpression(modeler, cardinality ?? lc?.loopCardinality?.body),
        completionCondition: formalExpression(modeler, completion ?? lc?.completionCondition?.body),
      }),
    });
  };
  return (
    <>
      <Divider plain>چندنمونه‌ای</Divider>
      <Radio.Group value={mode} onChange={(e) => write(e.target.value)} style={{ marginBottom: 8 }}>
        <Radio value="none">ندارد</Radio>
        <Radio value="parallel">موازی</Radio>
        <Radio value="sequential">ترتیبی</Radio>
      </Radio.Group>
      {userTask && (
        <CommitteeEditor cfg={cfg} outcomes={cfg.outcomes ?? APPROVAL_OUTCOMES}
          onChange={(patch) => {
            // a committee votes in parallel: turning it on makes the step multi-instance first
            if (patch.committee && mode === "none") write("parallel");
            setCfg(patch);
          }} />
      )}
      {mode !== "none" && (
        <>
          {!committee && (
            <>
              <Row gutter={8}>
                <Col span={12}><Field label="مجموعه" help="عبارتی که آرایه برمی‌گرداند، مثل committee"><LazyInput ltr value={mi.collection} onCommit={(collection) => setCfg({ multiInstance: { ...mi, collection } })} /></Field></Col>
                <Col span={12}><Field label="متغیر عضو"><LazyInput ltr value={mi.elementVariable} onCommit={(elementVariable) => setCfg({ multiInstance: { ...mi, elementVariable } })} /></Field></Col>
              </Row>
              <Field label="یا تعداد"><LazyInput ltr value={lc?.loopCardinality?.body} onCommit={(c) => write(mode, c)} /></Field>
            </>
          )}
          <Field label="شرط پایان" help="مثل outcomes.approve >= 2؛ results (هر رأی با by، item و outcome) و result (همین رأی) هم هست">
            <LazyInput ltr value={lc?.completionCondition?.body} onCommit={(c) => write(mode, undefined, c)} />
          </Field>
          <Field label="متغیر نتیجه‌ها"><LazyInput ltr value={mi.outputCollection} onCommit={(outputCollection) => setCfg({ multiInstance: { ...mi, outputCollection } })} /></Field>
        </>
      )}
    </>
  );
}
