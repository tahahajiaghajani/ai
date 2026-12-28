// The form designer's «گردش کار» tab (docs/spec/WORK.md §G): the status field, the category and colour of each status, the
// transitions (who, condition, required fields, the actions after them) and the state diagram. Changes go into the draft;
// the server checks them again when the draft is saved and does not publish a workflow with errors.
import { useMemo, useState } from "react";
import { Alert, App, Button, Card, Col, Drawer, Dropdown, Empty, Form, Input, Popconfirm, Row, Select, Space, Table, Tag, Tooltip, Typography } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EditOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { RqlInput } from "@/components/RqlInput";
import { flattenFields, type FormSchema, type WorkflowDef, type WorkflowTransitionDef } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import { ActionEditor, type ActionContext } from "@/modules/automation/ActionEditor";
import { automationApi, type ActionType, type RuleAction } from "@/modules/automation/api";
import { ACTIONS, actionLabel, describeAction, move, newAction } from "@/modules/automation/model";
import type { LintIssue } from "../api";
import { WorkflowDiagram } from "./WorkflowDiagram";
import {
  ANY, CATEGORIES, CATEGORY_LABELS, COLORS, COLOR_HEX, COLOR_LABELS, actionFields, changeField, checkWorkflow, conditionFieldsOf, initialOf,
  newTransition, newWorkflow, requireChoices, rqlFields, screenChoices, sequentialTransitions, setInitial, setStatus, statusFieldChoices, statusesOf,
  whoFieldChoices, type StatusInfo, type WorkflowIssue,
} from "./model";

/** The workflow of the draft, or a way to add one. */
export function WorkflowEditor({ schema, onChange, formId, workspaceId, serverIssues }: {
  schema: FormSchema;
  onChange: (next: FormSchema) => void;
  formId: string;
  workspaceId: string;
  /** the server's lint of the saved draft (the workflow's issues have the key "workflow") */
  serverIssues: LintIssue[];
}) {
  if (!schema.workflow) return <NoWorkflow schema={schema} onChange={onChange} />;
  return <WorkflowPanel schema={schema} wf={schema.workflow} onChange={onChange} formId={formId} workspaceId={workspaceId} serverIssues={serverIssues} />;
}

function NoWorkflow({ schema, onChange }: { schema: FormSchema; onChange: (next: FormSchema) => void }) {
  const choices = statusFieldChoices(schema);
  const [field, setField] = useState<string | undefined>(choices[0]?.key);
  const chosen = choices.some((f) => f.key === field) ? field : choices[0]?.key;
  if (choices.length === 0)
    return <Empty style={{ marginTop: 24 }} description="برای گردش کار، فهرست کشویی یا گزینه‌ای با گزینه‌های ثابت (وضعیت‌ها) به فرم بیفزایید." />;
  return (
    <Empty style={{ marginTop: 24 }} description="این فرم گردش کار ندارد.">
      <Space wrap style={{ justifyContent: "center" }}>
        <span>فیلد وضعیت</span>
        <Select style={{ minWidth: 200 }} value={chosen} onChange={setField} options={choices.map((f) => ({ value: f.key, label: f.label }))} />
        <Button type="primary" icon={<PlusOutlined />} disabled={!chosen} onClick={() => chosen && onChange({ ...schema, workflow: newWorkflow(schema, chosen) })}>
          افزودن گردش کار
        </Button>
      </Space>
    </Empty>
  );
}

interface Editing { index: number | null; draft: WorkflowTransitionDef }

const clone = <T,>(v: T): T => JSON.parse(JSON.stringify(v));

function WorkflowPanel({ schema, wf, onChange, formId, workspaceId, serverIssues }: {
  schema: FormSchema; wf: WorkflowDef; onChange: (next: FormSchema) => void; formId: string; workspaceId: string; serverIssues: LintIssue[];
}) {
  const { modal } = App.useApp();
  const [editing, setEditing] = useState<Editing | null>(null);
  const statuses = useMemo(() => statusesOf(schema, wf), [schema, wf]);
  const initial = initialOf(schema, wf);
  const transitions = wf.transitions ?? [];
  const issues = useMemo<WorkflowIssue[]>(() => {
    const local = checkWorkflow(schema);
    const server = serverIssues
      .filter((i) => i.key === "workflow" && !local.some((l) => l.message === i.message))
      .map((i) => ({ severity: i.severity, message: i.message }));
    return [...local, ...server];
  }, [schema, serverIssues]);
  const setWf = (next: WorkflowDef) => onChange({ ...schema, workflow: next });
  const label = (v: string) => (v === ANY ? "هر وضعیت" : statuses.find((s) => s.value === v)?.label ?? v);
  const color = (v: string) => statuses.find((s) => s.value === v)?.color ?? undefined;
  const field = flattenFields(schema.components).find((f) => f.key === wf.field);
  const fieldChoices = statusFieldChoices(schema);
  const edit = (i: number) => { if (i >= 0 && transitions[i]) setEditing({ index: i, draft: clone(transitions[i]) }); };

  const changeTo = (next: string) => {
    if (next === wf.field) return;
    const apply = () => onChange({ ...schema, workflow: changeField(schema, wf, next) });
    if (transitions.length === 0) return apply();
    modal.confirm({
      title: "فیلد وضعیت عوض شود؟",
      content: "وضعیت‌ها از گزینه‌های فیلد تازه ساخته می‌شوند و گذارهایی که با آن‌ها جور نیستند حذف می‌شوند.",
      okText: "تغییر فیلد", cancelText: "انصراف", onOk: apply,
    });
  };
  const removeWorkflow = () => modal.confirm({
    title: "گردش کار حذف شود؟",
    content: "وضعیت‌ها، گذارها و اقدام‌های پس از آن‌ها از طرح برداشته می‌شوند؛ پس از انتشار، فیلد وضعیت آزادانه تغییر می‌کند.",
    okText: "حذف", okButtonProps: { danger: true }, cancelText: "انصراف",
    onOk: () => onChange({ ...schema, workflow: undefined }),
  });

  const apply = (e: Editing) => {
    const list = [...transitions];
    if (e.index === null) list.push(e.draft);
    else list[e.index] = e.draft;
    setWf({ ...wf, transitions: list });
    setEditing(null);
  };

  return (
    <Space orientation="vertical" style={{ width: "100%" }} size={12}>
      <Space wrap>
        <span>فیلد وضعیت</span>
        <Select style={{ minWidth: 180 }} value={wf.field} onChange={changeTo}
          options={[...fieldChoices.map((f) => ({ value: f.key, label: f.label })), ...(fieldChoices.some((f) => f.key === wf.field) ? [] : [{ value: wf.field, label: field?.label ?? wf.field }])]} />
        <span>وضعیت آغازین</span>
        <Select style={{ minWidth: 160 }} value={initial ?? undefined} onChange={(v) => onChange(setInitial(schema, v))}
          options={statuses.map((s) => ({ value: s.value, label: s.label }))} />
        <Button type="primary" icon={<PlusOutlined />} disabled={statuses.length < 2} onClick={() => setEditing({ index: null, draft: newTransition(wf, statuses) })}>گذار تازه</Button>
        <Button disabled={statuses.length < 2} onClick={() => setWf(sequentialTransitions(wf, statuses))}>گذارهای پیاپی</Button>
        <Button danger icon={<DeleteOutlined />} onClick={removeWorkflow}>حذف گردش کار</Button>
      </Space>
      {issues.length > 0 && (
        <Alert type={issues.some((i) => i.severity === "error") ? "error" : "warning"} showIcon
          title={<ul style={{ margin: 0, paddingInlineStart: 16 }}>{issues.map((i, n) => <li key={n}>{i.message}</li>)}</ul>} />
      )}
      <Card size="small" title="نمودار">
        {statuses.length === 0 ? <Empty description="فیلد وضعیت گزینه‌ای ندارد." /> : (
          <WorkflowDiagram statuses={statuses} workflow={wf} initial={initial} selected={editing?.draft.id}
            onPick={(id) => edit(transitions.findIndex((t) => t.id === id))} />
        )}
      </Card>
      <Row gutter={[12, 12]}>
        <Col xs={24} xl={9}>
          <Card size="small" title="وضعیت‌ها" extra={field && <Typography.Text type="secondary" style={{ fontSize: 12 }}>گزینه‌های «{field.label}»</Typography.Text>}>
            <StatusTable statuses={statuses} initial={initial} onChange={(value, patch) => setWf(setStatus(wf, value, patch))} />
          </Card>
        </Col>
        <Col xs={24} xl={15}>
          <Card size="small" title="گذارها">
            <Table size="small" rowKey={(t) => `${t.id}\u0000${transitions.indexOf(t)}`} pagination={false} dataSource={transitions}
              locale={{ emptyText: <Empty description="هنوز گذاری نیست" /> }}
              columns={[
                {
                  title: "گذار",
                  render: (_, t, i) => (
                    <Space orientation="vertical" size={0}>
                      <a onClick={() => edit(i)}>{t.label || "—"}</a>
                      <span className="ltr muted" style={{ fontSize: 11 }}>{t.id}</span>
                    </Space>
                  ),
                },
                { title: "از", render: (_, t) => <Space size={[4, 4]} wrap>{(t.from ?? []).map((v) => <Tag key={v} color={color(v)}>{label(v)}</Tag>)}</Space> },
                { title: "به", width: 130, render: (_, t) => (t.to ? <Tag color={color(t.to)}>{label(t.to)}</Tag> : <span className="muted">—</span>) },
                { title: "قواعد", render: (_, t) => <Rules t={t} schema={schema} /> },
                {
                  title: "",
                  width: 130,
                  render: (_, t, i) => (
                    <Space size={0}>
                      <Tooltip title="بالاتر"><Button type="text" size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => setWf({ ...wf, transitions: move(transitions, i, i - 1) })} /></Tooltip>
                      <Tooltip title="پایین‌تر"><Button type="text" size="small" icon={<ArrowDownOutlined />} disabled={i === transitions.length - 1} onClick={() => setWf({ ...wf, transitions: move(transitions, i, i + 1) })} /></Tooltip>
                      <Tooltip title="ویرایش"><Button type="text" size="small" icon={<EditOutlined />} onClick={() => edit(i)} /></Tooltip>
                      <Popconfirm title="این گذار حذف شود؟" okText="حذف" cancelText="انصراف" onConfirm={() => setWf({ ...wf, transitions: transitions.filter((_, j) => j !== i) })}>
                        <Button type="text" size="small" danger icon={<DeleteOutlined />} aria-label="حذف" />
                      </Popconfirm>
                    </Space>
                  ),
                },
              ]} />
          </Card>
        </Col>
      </Row>
      {editing && (
        <TransitionDrawer key={editing.index ?? "new"} editing={editing} schema={schema} wf={wf} statuses={statuses} formId={formId} workspaceId={workspaceId}
          onCancel={() => setEditing(null)} onApply={apply} onDraft={(draft) => setEditing({ ...editing, draft })} />
      )}
    </Space>
  );
}

function StatusTable({ statuses, initial, onChange }: {
  statuses: StatusInfo[]; initial: string | null; onChange: (value: string, patch: { category?: StatusInfo["category"]; color?: string }) => void;
}) {
  return (
    <Table size="small" rowKey="value" pagination={false} dataSource={statuses}
      columns={[
        { title: "وضعیت", render: (_, s) => <Space size={4} wrap><Tag color={s.color ?? undefined}>{s.label}</Tag>{s.value === initial && <Tag>آغازین</Tag>}</Space> },
        {
          title: "دسته",
          width: 130,
          render: (_, s) => (
            <Select size="small" style={{ width: 120 }} value={s.category} onChange={(category) => onChange(s.value, { category })} aria-label={`دستهٔ ${s.label}`}
              options={CATEGORIES.map((c) => ({ value: c, label: CATEGORY_LABELS[c] }))} />
          ),
        },
        {
          title: "رنگ",
          width: 130,
          render: (_, s) => (
            <Select size="small" style={{ width: 120 }} value={s.color ?? "default"} onChange={(c) => onChange(s.value, { color: c })} aria-label={`رنگ ${s.label}`}
              options={COLORS.map((c) => ({
                value: c,
                label: <Space size={6}><span style={{ display: "inline-block", width: 10, height: 10, borderRadius: 2, background: COLOR_HEX[c] }} />{COLOR_LABELS[c]}</Space>,
              }))} />
          ),
        },
      ]} />
  );
}

/** A transition's rules in short: who, condition, required fields, its screen, actions. */
function Rules({ t, schema }: { t: WorkflowTransitionDef; schema: FormSchema }) {
  const fields = flattenFields(schema.components);
  const whoFields = whoFieldChoices(schema);
  const who = [...(t.who ?? []).map((p) => p.name || p.type), ...(t.whoFields ?? []).map((k) => whoFields.find((f) => f.key === k)?.label ?? k)];
  const require = (t.require ?? []).map((k) => fields.find((f) => f.key === k)?.label ?? k);
  const screen = (t.screen ?? []).map((k) => fields.find((f) => f.key === k)?.label ?? k);
  const conditional = !!t.condition || !!t.conditionText?.trim();
  const actions = t.actions?.length ?? 0;
  if (!who.length && !conditional && !require.length && !screen.length && !actions) return <span className="muted">همه</span>;
  return (
    <Space size={[4, 4]} wrap>
      {who.length > 0 && <Tooltip title={who.join("، ")}><Tag>فقط {who.length === 1 ? who[0] : `${faNum(who.length)} گیرنده`}</Tag></Tooltip>}
      {conditional && <Tag>شرط</Tag>}
      {require.length > 0 && <Tooltip title={require.join("، ")}><Tag>{faNum(require.length)} فیلد لازم</Tag></Tooltip>}
      {screen.length > 0 && <Tooltip title={screen.join("، ")}><Tag>صفحهٔ گذار</Tag></Tooltip>}
      {actions > 0 && <Tag color="purple">{faNum(actions)} اقدام</Tag>}
    </Space>
  );
}

/** «از وضعیت»: «هر وضعیت» stands alone. */
function pickFrom(before: string[], next: string[]): string[] {
  if (next.includes(ANY) && !before.includes(ANY)) return [ANY];
  return next.length > 1 ? next.filter((v) => v !== ANY) : next;
}

function TransitionDrawer({ editing, schema, wf, statuses, formId, workspaceId, onCancel, onApply, onDraft }: {
  editing: Editing; schema: FormSchema; wf: WorkflowDef; statuses: StatusInfo[]; formId: string; workspaceId: string;
  onCancel: () => void; onApply: (e: Editing) => void; onDraft: (draft: WorkflowTransitionDef) => void;
}) {
  const t = editing.draft;
  const set = (patch: Partial<WorkflowTransitionDef>) => onDraft({ ...t, ...patch });
  const actions = (t.actions ?? []) as unknown as RuleAction[];
  const setActions = (list: RuleAction[]) => set({ actions: list as unknown as Record<string, unknown>[] });

  // what the action editor offers: the draft's fields, forms and processes to start, the hosts webhooks may call
  const meta = useQuery({ queryKey: ["automation-meta", workspaceId, formId], queryFn: () => automationApi.meta(workspaceId, formId) });
  const forms = useQuery({ queryKey: ["automation-forms", "all"], queryFn: () => automationApi.forms("") });
  const processes = useQuery({ queryKey: ["automation-processes"], queryFn: automationApi.processes });
  const fields = useMemo(() => actionFields(schema), [schema]);
  const ctx: ActionContext = {
    fields, trigger: "record.status", forms: forms.data ?? [], processes: processes.data ?? [], allowedHosts: meta.data?.allowedHosts ?? [], noSecrets: true,
  };

  // this transition's issues, as the designer's checks find them with it in place
  const issues = useMemo(() => {
    const list = [...(wf.transitions ?? [])];
    if (editing.index === null) list.push(t);
    else list[editing.index] = t;
    return checkWorkflow({ ...schema, workflow: { ...wf, transitions: list } }).filter((i) => i.transition === t.id && i.severity === "error");
  }, [schema, wf, t, editing.index]);

  const statusOptions = statuses.map((s) => ({ value: s.value, label: s.label }));
  const finish = () => onApply({
    ...editing,
    draft: {
      ...t,
      label: t.label.trim(),
      id: t.id.trim(),
      conditionText: t.conditionText?.trim() ? t.conditionText : null,
      who: (t.who ?? []).map(({ type, id, name }) => ({ type, id, name })),
    },
  });

  return (
    <Drawer open size="large" onClose={onCancel} title={editing.index === null ? "گذار تازه" : `گذار «${t.label || "—"}»`}
      extra={<Space><Button onClick={onCancel}>انصراف</Button><Button type="primary" onClick={finish}>اعمال</Button></Space>}>
      <Form layout="vertical">
        <Row gutter={12}>
          <Col xs={24} md={14}>
            <Form.Item label="عنوان (متن دکمه)" required>
              <Input maxLength={60} value={t.label} onChange={(e) => set({ label: e.target.value })} placeholder="مثلاً: تأیید" />
            </Form.Item>
          </Col>
          <Col xs={24} md={10}>
            <Form.Item label="شناسه" required>
              <Input className="ltr" maxLength={40} value={t.id} onChange={(e) => set({ id: e.target.value })} placeholder="approve" />
            </Form.Item>
          </Col>
          <Col xs={24} md={14}>
            <Form.Item label="از وضعیت" required>
              <Select mode="multiple" value={t.from ?? []} onChange={(v: string[]) => set({ from: pickFrom(t.from ?? [], v) })}
                options={[{ value: ANY, label: "هر وضعیت" }, ...statusOptions]} placeholder="وضعیت‌هایی که گذار از آن‌ها انجام می‌شود" />
            </Form.Item>
          </Col>
          <Col xs={24} md={10}>
            <Form.Item label="به وضعیت" required>
              <Select value={t.to || undefined} onChange={(to: string) => set({ to })} options={statusOptions} />
            </Form.Item>
          </Col>
        </Row>
        <Form.Item label="چه کسی" extra="خالی: هر کس که رکورد را ویرایش می‌کند.">
          <Space orientation="vertical" style={{ width: "100%" }}>
            <PrincipalPicker multiple value={(t.who ?? []) as Principal[]} onChange={(who: Principal[]) => set({ who })} style={{ width: "100%" }}
              placeholder="کاربر، گروه، واحد یا سمت" />
            <Select mode="multiple" style={{ width: "100%" }} value={t.whoFields ?? []} onChange={(whoFields: string[]) => set({ whoFields })}
              placeholder="یا کسانی که در این فیلدهای رکورد آمده‌اند" options={whoFieldChoices(schema).map((f) => ({ value: f.key, label: f.label }))} />
          </Space>
        </Form.Item>
        <Form.Item label="شرط (روی رکورد پیش از گذار)">
          <Space orientation="vertical" style={{ width: "100%" }}>
            <ConditionBuilder value={t.condition ?? null} onChange={(condition) => set({ condition })} fields={conditionFieldsOf(schema)} allowUserRefs />
            <RqlInput value={t.conditionText ?? ""} onChange={(text) => set({ conditionText: text })} fields={rqlFields(schema)}
              placeholder="یا متن شرط، مثلاً: مبلغ < 1,000,000,000" style={{ width: "100%" }} />
          </Space>
        </Form.Item>
        <Form.Item label="فیلدهای لازم" extra="اگر خالی باشند، هنگام گذار پرسیده می‌شوند.">
          <Select mode="multiple" value={t.require ?? []} onChange={(require: string[]) => set({ require })}
            options={requireChoices(schema).map((f) => ({ value: f.key, label: f.label }))} />
        </Form.Item>
        <Form.Item label="صفحهٔ گذار" extra="فیلدهایی که هنگام گذار نشان داده می‌شوند تا همراه آن پر یا اصلاح شوند.">
          <Select mode="multiple" value={t.screen ?? []} onChange={(screen: string[]) => set({ screen })}
            options={screenChoices(schema).map((f) => ({ value: f.key, label: f.label }))} />
        </Form.Item>
        <Card size="small" title="اقدام‌های پس از گذار"
          extra={
            <Dropdown menu={{
              items: ACTIONS.map((a) => ({ key: a.value, label: <span>{a.label} <span className="muted" style={{ fontSize: 12 }}>— {a.help}</span></span> })),
              onClick: ({ key }) => setActions([...actions, newAction(key as ActionType)]),
            }}>
              <Button size="small" icon={<PlusOutlined />}>اقدام</Button>
            </Dropdown>
          }>
          {actions.length === 0 ? <Typography.Text type="secondary">بدون اقدام</Typography.Text> : (
            <Space orientation="vertical" style={{ width: "100%" }} size={12}>
              {actions.map((a, i) => (
                <Card key={a.id ?? i} size="small" type="inner"
                  title={<Space><Tag>{faNum(i + 1)}</Tag>{actionLabel(a.type)}<span className="muted" style={{ fontSize: 12 }}>{describeAction(a, fields)}</span></Space>}
                  extra={
                    <Space size={0}>
                      <Button type="text" size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => setActions(move(actions, i, i - 1))} aria-label="بالاتر" />
                      <Button type="text" size="small" icon={<ArrowDownOutlined />} disabled={i === actions.length - 1} onClick={() => setActions(move(actions, i, i + 1))} aria-label="پایین‌تر" />
                      <Button type="text" size="small" danger icon={<DeleteOutlined />} onClick={() => setActions(actions.filter((_, j) => j !== i))} aria-label="حذف" />
                    </Space>
                  }>
                  <ActionEditor action={a} onChange={(x) => setActions(actions.map((y, j) => (j === i ? x : y)))} ctx={ctx} />
                </Card>
              ))}
              <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                با انتشار فرم، قاعدهٔ اتوماسیونی می‌شوند که یک بار پس از هر انجام این گذار اجرا می‌شود.
              </Typography.Text>
            </Space>
          )}
        </Card>
        {issues.length > 0 && (
          <Alert style={{ marginTop: 12 }} type="error" showIcon title={<ul style={{ margin: 0, paddingInlineStart: 16 }}>{issues.map((i, n) => <li key={n}>{i.message}</li>)}</ul>} />
        )}
      </Form>
    </Drawer>
  );
}
