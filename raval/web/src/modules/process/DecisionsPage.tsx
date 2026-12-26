// «جدول‌های تصمیم» (DMN): list, editor (hit policy, inputs, outputs, rules), tester and the authority-matrix template.
// A table's key belongs to its workspace; saving keeps an edit as the table's draft, publishing makes it the table's next
// version, and each process version decides with the table version that was published when it was, so the editor lists
// those versions and deleting keeps a table older process versions still decide with.
import { useEffect, useMemo, useState } from "react";
import { useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, App, Button, Card, Col, Dropdown, Empty, Form, Input, List, Modal, Radio, Result, Row, Select, Space, Spin, Table, Tag, Tooltip, Typography, message } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, CloudUploadOutlined, DeleteOutlined, ExperimentOutlined, MoreOutlined, PlusOutlined, SaveOutlined } from "@ant-design/icons";
import { api, ApiError, errorMessage } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import type { DecisionDefinition, DecisionUse } from "./api";
import { DateText, TextPrompt, useUnsavedChanges } from "./shared";

interface DecisionSummary { id: string; workspaceId?: string; key: string; name: string; description?: string; version: number; updatedAt: string; canEdit: boolean; hasDraft?: boolean }

const HIT_POLICIES = [
  { value: "UNIQUE", label: "یکتا — فقط یک قاعده منطبق شود" },
  { value: "FIRST", label: "نخستین قاعدهٔ منطبق (از بالا)" },
  { value: "PRIORITY", label: "بالاترین اولویت خروجی" },
  { value: "ANY", label: "هر قاعده (خروجی‌ها یکسان باشند)" },
  { value: "COLLECT", label: "همهٔ قاعده‌های منطبق (فهرست یا تجمیع)" },
  { value: "RULE ORDER", label: "همه، به ترتیب قاعده‌ها" },
  { value: "OUTPUT ORDER", label: "همه، به ترتیب اولویت خروجی" },
];
const TYPES = [{ value: "string", label: "متن" }, { value: "number", label: "عدد" }, { value: "boolean", label: "بله/خیر" }, { value: "date", label: "تاریخ" }];

const EMPTY: DecisionDefinition = {
  hitPolicy: "UNIQUE",
  inputs: [{ id: "in1", label: "ورودی", expression: "amount", type: "number" }],
  outputs: [{ id: "out1", label: "نتیجه", name: "result", type: "string" }],
  rules: [{ inputs: ["-"], outputs: ['"ok"'] }],
};

/** «ماتریس اختیارات»: approval level by amount and product, first match wins. */
export const AUTHORITY_MATRIX: DecisionDefinition = {
  hitPolicy: "FIRST",
  inputs: [
    { id: "amount", label: "مبلغ (ریال)", expression: "amount", type: "number" },
    { id: "product", label: "نوع تسهیلات", expression: "product", type: "string" },
  ],
  outputs: [{ id: "level", label: "سطح تأیید", name: "level", type: "string", values: ["board", "committee", "region", "branch"] }],
  rules: [
    { inputs: ["<= 500_000_000", "-"], outputs: ['"branch"'], annotation: "اختیار رئیس شعبه" },
    { inputs: ["]500_000_000..5_000_000_000]", "-"], outputs: ['"region"'], annotation: "اختیار مدیریت منطقه" },
    { inputs: ["> 5_000_000_000", '"مسکن"'], outputs: ['"committee"'], annotation: "کمیتهٔ اعتباری" },
    { inputs: ["> 5_000_000_000", "-"], outputs: ['"board"'], annotation: "هیئت‌مدیره" },
  ],
};

export function DecisionsPage({ workspace }: { workspace?: Workspace }) {
  const nav = useNavigate();
  const list = useQuery({ queryKey: ["decisions", workspace?.id ?? "all"], queryFn: () => api.get<DecisionSummary[]>("/decisions", { workspaceId: workspace?.id }) });
  const workspaces = useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces"), staleTime: 60_000 });
  // no new tables in an archived workspace (its tables answer canEdit false)
  const designable = (workspace ? [workspace] : workspaces.data ?? []).filter((w) => !w.archivedAt && w.permissions.includes("design_process"));
  const [creating, setCreating] = useState(false);
  const table = (
    <>
      {workspace && designable.length > 0 && <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 12 }} onClick={() => setCreating(true)}>جدول تازه</Button>}
      <Table<DecisionSummary> size="small" rowKey="id" loading={list.isLoading} dataSource={list.data ?? []} pagination={false}
        locale={{ emptyText: <Empty description="جدول تصمیمی نیست" /> }}
        onRow={(r) => ({ onClick: () => nav(`/decisions/${r.id}`), style: { cursor: "pointer" } })}
        columns={[
          { title: "نام", dataIndex: "name" },
          { title: "کلید", dataIndex: "key", render: (k: string) => <span className="ltr">{k}</span> },
          { title: "نسخه", dataIndex: "version", render: (v: number, r: DecisionSummary) => <>{faNum(v)} {r.hasDraft && <Tag color="gold">پیش‌نویس</Tag>}</> },
          { title: "توضیح", dataIndex: "description" },
          { title: "به‌روزرسانی", dataIndex: "updatedAt", render: (v: string) => <DateText value={v} withTime={false} /> },
        ]} />
      <CreateDecision open={creating} workspaces={designable} fixed={workspace} onClose={() => setCreating(false)} />
    </>
  );
  if (workspace) return table;
  return (
    <div className="page">
      <PageHeader title="جدول‌های تصمیم" actions={designable.length > 0 && <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>جدول تازه</Button>} />
      {table}
    </div>
  );
}

function CreateDecision({ open, workspaces, fixed, onClose }: { open: boolean; workspaces: Workspace[]; fixed?: Workspace; onClose: () => void }) {
  const nav = useNavigate();
  const qc = useQueryClient();
  const [form] = Form.useForm();
  const [busy, setBusy] = useState(false);
  const submit = async (v: any) => {
    setBusy(true);
    try {
      const r = await api.post<{ id: string }>("/decisions", {
        workspaceId: fixed?.id ?? v.workspaceId, key: v.key, name: v.name, description: v.description,
        definition: v.template === "authority" ? AUTHORITY_MATRIX : EMPTY,
      });
      qc.invalidateQueries({ queryKey: ["decisions"] });
      onClose();
      form.resetFields();
      nav(`/decisions/${r.id}`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title="جدول تصمیم تازه" open={open} onCancel={onClose} onOk={() => form.submit()} okText="ساخت" cancelText="انصراف" confirmLoading={busy} destroyOnHidden>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ template: "empty", workspaceId: workspaces.length === 1 ? workspaces[0].id : undefined }}>
        {!fixed && (
          <Form.Item name="workspaceId" label="فضای کاری" rules={[{ required: true, message: "فضای کاری را انتخاب کنید" }]}>
            <Select options={workspaces.map((w) => ({ value: w.id, label: w.name }))} />
          </Form.Item>
        )}
        <Form.Item name="name" label="نام" rules={[{ required: true, message: "نام لازم است" }]}><Input /></Form.Item>
        <Form.Item name="key" label="کلید لاتین (فرایندهای همین فضای کاری با آن به جدول ارجاع می‌دهند)" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,60}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}>
          <Input className="ltr" />
        </Form.Item>
        <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        <Form.Item name="template" label="الگو">
          <Radio.Group options={[{ value: "empty", label: "خالی" }, { value: "authority", label: "ماتریس اختیارات (مبلغ × نوع تسهیلات)" }]} />
        </Form.Item>
      </Form>
    </Modal>
  );
}

let seq = 0;
const newId = (p: string) => `${p}${Date.now().toString(36)}${(seq++).toString(36)}`;

export function DecisionEditor() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["decision", id], queryFn: () => api.get<any>(`/decisions/${id}`) });
  const [def, setDef] = useState<DecisionDefinition | null>(null);
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [dirty, setDirty] = useState(false);
  const [problems, setProblems] = useState<string[]>([]);
  const [matched, setMatched] = useState<number[]>([]);
  const [busy, setBusy] = useState(false);
  const [testOpen, setTestOpen] = useState(false);
  const [saveOpen, setSaveOpen] = useState(false);
  const [publishOpen, setPublishOpen] = useState(false);
  const { modal } = App.useApp();
  const unsaved = useUnsavedChanges(dirty);
  useEffect(() => {
    if (q.data) {
      // the editor works on the draft when there is one; definition is the published version processes take
      setDef((q.data.draft ?? q.data.definition) as DecisionDefinition);
      setName(q.data.name);
      setDescription(q.data.description ?? "");
      setDirty(false);
    }
  }, [q.data]);

  if (q.isLoading || (q.data && !def)) return <div className="page"><Spin /></div>;
  if (q.error || !q.data || !def) return <div className="page"><Result status="404" title="جدول تصمیم پیدا نشد" subTitle={errorMessage(q.error)} /></div>;
  const canEdit: boolean = q.data.canEdit;
  const usedBy: DecisionUse[] = q.data.usedBy ?? [];
  const hasDraft = !!q.data.draft;
  const change = (next: DecisionDefinition) => { setDef(next); setDirty(true); setMatched([]); };
  const setRule = (i: number, patch: Partial<DecisionDefinition["rules"][number]>) => change({ ...def, rules: def.rules.map((r, j) => (j === i ? { ...r, ...patch } : r)) });
  const setCell = (i: number, side: "inputs" | "outputs", col: number, v: string) => {
    const cells = [...def.rules[i][side]];
    cells[col] = v;
    setRule(i, { [side]: cells } as any);
  };
  const moveRule = (i: number, d: number) => {
    const rules = [...def.rules];
    [rules[i], rules[i + d]] = [rules[i + d], rules[i]];
    change({ ...def, rules });
  };
  const addInput = () => change({ ...def, inputs: [...def.inputs, { id: newId("in"), label: "ورودی تازه", expression: "", type: "string" }], rules: def.rules.map((r) => ({ ...r, inputs: [...r.inputs, "-"] })) });
  const removeInput = (c: number) => change({ ...def, inputs: def.inputs.filter((_, j) => j !== c), rules: def.rules.map((r) => ({ ...r, inputs: r.inputs.filter((_, j) => j !== c) })) });
  const addOutput = () => change({ ...def, outputs: [...def.outputs, { id: newId("out"), label: "خروجی تازه", name: `output${def.outputs.length + 1}`, type: "string" }], rules: def.rules.map((r) => ({ ...r, outputs: [...r.outputs, '""'] })) });
  const removeOutput = (c: number) => change({ ...def, outputs: def.outputs.filter((_, j) => j !== c), rules: def.rules.map((r) => ({ ...r, outputs: r.outputs.filter((_, j) => j !== c) })) });

  const save = async (note: string) => {
    setBusy(true);
    try {
      const r = await api.put<{ version: number; draft: boolean }>(`/decisions/${id}`, { key: q.data.key, name, description, definition: def, note: note || undefined });
      setProblems([]);
      setDirty(false);
      setSaveOpen(false);
      // a save is the table's draft: no process takes it until the table is published
      message.success(r.draft
        ? `پیش‌نویس ذخیره شد؛ تا انتشار جدول، فرایندها با نسخهٔ ${faNum(r.version)} آن تصمیم می‌گیرند.`
        : "ذخیره شد؛ قاعده‌ها همان نسخهٔ منتشرشده است.");
      qc.invalidateQueries({ queryKey: ["decision", id] });
      qc.invalidateQueries({ queryKey: ["decisions"] });
    } catch (e) {
      if (e instanceof ApiError && e.errors?.definition) setProblems(e.errors.definition);
      message.error(errorMessage(e));
      setSaveOpen(false);
    } finally {
      setBusy(false);
    }
  };

  const publish = async (note: string) => {
    setBusy(true);
    try {
      const r = await api.post<{ version: number }>(`/decisions/${id}/publish`, { note: note || undefined });
      setPublishOpen(false);
      // published process versions keep the table version they were published with
      message.success(usedBy.length > 0
        ? `نسخهٔ ${faNum(r.version)} جدول منتشر شد؛ هر فرایند از انتشار بعدی خود با آن تصمیم می‌گیرد.`
        : `نسخهٔ ${faNum(r.version)} جدول منتشر شد.`);
      qc.invalidateQueries({ queryKey: ["decision", id] });
      qc.invalidateQueries({ queryKey: ["decisions"] });
    } catch (e) {
      if (e instanceof ApiError && e.errors?.definition) setProblems(e.errors.definition);
      message.error(errorMessage(e));
      setPublishOpen(false);
    } finally {
      setBusy(false);
    }
  };

  const discard = () => modal.confirm({
    title: "پیش‌نویس دور انداخته شود؟", content: `جدول به نسخهٔ منتشرشدهٔ ${faNum(q.data.version)} برمی‌گردد.`, okText: "دور انداختن", cancelText: "انصراف",
    okButtonProps: { danger: true },
    onOk: async () => {
      try {
        await api.del(`/decisions/${id}/draft`);
        message.success("پیش‌نویس دور انداخته شد.");
        qc.invalidateQueries({ queryKey: ["decision", id] });
        qc.invalidateQueries({ queryKey: ["decisions"] });
      } catch (e) { message.error(errorMessage(e)); }
    },
  });

  const remove = () => modal.confirm({
    title: "این جدول حذف شود؟", okText: "حذف", cancelText: "انصراف", okButtonProps: { danger: true },
    onOk: async () => {
      try {
        const r = await api.del<{ ok: boolean; keptFor: number }>(`/decisions/${id}`);
        message.success(r.keptFor > 0
          ? `جدول حذف شد؛ برای ${faNum(r.keptFor)} نسخهٔ پیشین فرایندها که با آن تصمیم می‌گیرند نگه داشته شد.`
          : "جدول حذف شد.");
        qc.invalidateQueries({ queryKey: ["decisions"] });
        qc.invalidateQueries({ queryKey: ["process-reference"] });
        unsaved.allowLeave();
        nav("/decisions");
      } catch (e) { message.error(errorMessage(e)); }
    },
  });

  const cell = (value: string, onChange: (v: string) => void, placeholder?: string) => (
    <Input size="small" className="ltr" variant="borderless" value={value} placeholder={placeholder} readOnly={!canEdit} onChange={(e) => onChange(e.target.value)} />
  );

  const columns: any[] = [
    { title: "#", key: "i", width: 44, fixed: "left", render: (_: any, __: any, i: number) => <span className="num">{faNum(i + 1)}</span> },
    ...def.inputs.map((inp, c) => ({
      key: `in-${inp.id}`,
      title: (
        <ColumnHead kind="ورودی" label={inp.label} canEdit={canEdit} onRemove={def.inputs.length > 1 ? () => removeInput(c) : undefined}
          fields={[
            { label: "عنوان", value: inp.label ?? "", onChange: (v) => change({ ...def, inputs: def.inputs.map((x, j) => (j === c ? { ...x, label: v } : x)) }) },
            { label: "متغیر یا عبارت", ltr: true, value: inp.expression, onChange: (v) => change({ ...def, inputs: def.inputs.map((x, j) => (j === c ? { ...x, expression: v } : x)) }) },
          ]}
          type={inp.type} onType={(t) => change({ ...def, inputs: def.inputs.map((x, j) => (j === c ? { ...x, type: t } : x)) })}
          sub={<span className="ltr">{inp.expression}</span>} />
      ),
      render: (_: any, r: DecisionDefinition["rules"][number], i: number) => cell(r.inputs[c] ?? "", (v) => setCell(i, "inputs", c, v), "-"),
    })),
    ...def.outputs.map((out, c) => ({
      key: `out-${out.id}`,
      className: "raval-dmn-output",
      title: (
        <ColumnHead kind="خروجی" label={out.label} canEdit={canEdit} onRemove={def.outputs.length > 1 ? () => removeOutput(c) : undefined}
          fields={[
            { label: "عنوان", value: out.label ?? "", onChange: (v) => change({ ...def, outputs: def.outputs.map((x, j) => (j === c ? { ...x, label: v } : x)) }) },
            { label: "نام متغیر نتیجه", ltr: true, value: out.name, onChange: (v) => change({ ...def, outputs: def.outputs.map((x, j) => (j === c ? { ...x, name: v } : x)) }) },
            {
              label: "مقادیر مجاز به ترتیب اولویت (با ویرگول)",
              input: <ValueListInput values={out.values ?? []} onChange={(values) => change({ ...def, outputs: def.outputs.map((x, j) => (j === c ? { ...x, values } : x)) })} />,
            },
          ]}
          type={out.type ?? undefined} onType={(t) => change({ ...def, outputs: def.outputs.map((x, j) => (j === c ? { ...x, type: t } : x)) })}
          sub={<span className="ltr">{out.name}</span>} />
      ),
      render: (_: any, r: DecisionDefinition["rules"][number], i: number) => cell(r.outputs[c] ?? "", (v) => setCell(i, "outputs", c, v)),
    })),
    {
      title: "توضیح", key: "a", render: (_: any, r: DecisionDefinition["rules"][number], i: number) => (
        <Input size="small" variant="borderless" value={r.annotation ?? ""} readOnly={!canEdit} onChange={(e) => setRule(i, { annotation: e.target.value || undefined })} />
      ),
    },
    ...(canEdit ? [{
      title: "", key: "x", width: 100, render: (_: any, __: any, i: number) => (
        <Space size={0}>
          <Button size="small" type="text" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => moveRule(i, -1)} />
          <Button size="small" type="text" icon={<ArrowDownOutlined />} disabled={i === def.rules.length - 1} onClick={() => moveRule(i, 1)} />
          <Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={() => change({ ...def, rules: def.rules.filter((_, j) => j !== i) })} />
        </Space>
      ),
    }] : []),
  ];

  return (
    <div className="page">
      <PageHeader
        title={<>{name} {dirty ? <Tag color="orange">ذخیره نشده</Tag> : hasDraft && <Tag color="gold">پیش‌نویس منتشرنشده</Tag>}</>}
        subtitle={<><span className="ltr">{q.data.key}</span> · نسخهٔ منتشرشده {faNum(q.data.version)}</>}
        actions={
          <>
            <Button icon={<ExperimentOutlined />} onClick={() => setTestOpen(true)}>آزمون</Button>
            {canEdit && <Button icon={<SaveOutlined />} loading={busy} onClick={() => setSaveOpen(true)}>ذخیره</Button>}
            {canEdit && (
              <Tooltip title={dirty ? "نخست تغییرها را ذخیره کنید" : !hasDraft ? "پیش‌نویسی برای انتشار نیست" : undefined}>
                <Button type="primary" icon={<CloudUploadOutlined />} disabled={dirty || !hasDraft} loading={busy} onClick={() => setPublishOpen(true)}>انتشار</Button>
              </Tooltip>
            )}
            {canEdit && (
              <Dropdown menu={{
                items: [
                  ...(hasDraft ? [{ key: "discard", label: "دور انداختن پیش‌نویس", onClick: discard }] : []),
                  { key: "del", danger: true, label: "حذف جدول", onClick: remove },
                ],
              }}><Button icon={<MoreOutlined />} /></Dropdown>
            )}
          </>
        }
      />
      {problems.length > 0 && <Alert type="error" showIcon style={{ marginBottom: 12 }} title="جدول ایراد دارد" description={<ul style={{ margin: 0 }}>{problems.map((p) => <li key={p}>{p}</li>)}</ul>} />}
      <Card size="small" style={{ marginBottom: 12 }}>
        <Row gutter={12}>
          <Col xs={24} md={8}><div className="muted" style={{ fontSize: 12 }}>نام</div><Input value={name} readOnly={!canEdit} onChange={(e) => { setName(e.target.value); setDirty(true); }} /></Col>
          <Col xs={24} md={8}>
            <div className="muted" style={{ fontSize: 12 }}>سیاست تطبیق</div>
            <Select style={{ width: "100%" }} value={def.hitPolicy} disabled={!canEdit} options={HIT_POLICIES}
              onChange={(hitPolicy) => change({ ...def, hitPolicy, aggregation: hitPolicy === "COLLECT" ? def.aggregation : null })} />
          </Col>
          {def.hitPolicy === "COLLECT" && (
            <Col xs={24} md={8}>
              <div className="muted" style={{ fontSize: 12 }}>تجمیع</div>
              <Select style={{ width: "100%" }} value={def.aggregation ?? ""} disabled={!canEdit} onChange={(a) => change({ ...def, aggregation: a || null })}
                options={[{ value: "", label: "بدون تجمیع (فهرست)" }, { value: "SUM", label: "جمع" }, { value: "MIN", label: "کمینه" }, { value: "MAX", label: "بیشینه" }, { value: "COUNT", label: "تعداد" }]} />
            </Col>
          )}
          <Col xs={24} style={{ marginTop: 8 }}><Input placeholder="توضیح" value={description} readOnly={!canEdit} onChange={(e) => { setDescription(e.target.value); setDirty(true); }} /></Col>
        </Row>
      </Card>
      <Card size="small"
        title="قاعده‌ها"
        extra={canEdit && (
          <Space>
            <Button size="small" icon={<PlusOutlined />} onClick={addInput}>ستون ورودی</Button>
            <Button size="small" icon={<PlusOutlined />} onClick={addOutput}>ستون خروجی</Button>
          </Space>
        )}>
        <Table size="small" className="raval-rules" bordered rowKey={(_, i) => String(i)} dataSource={def.rules} columns={columns} pagination={false} scroll={{ x: true }}
          rowClassName={(_, i) => (matched.includes(i + 1) ? "raval-rule-hit" : "")} />
        {canEdit && (
          <Button icon={<PlusOutlined />} block style={{ marginTop: 8 }}
            onClick={() => change({ ...def, rules: [...def.rules, { inputs: def.inputs.map(() => "-"), outputs: def.outputs.map(() => '""') }] })}>
            قاعدهٔ تازه
          </Button>
        )}
        <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8, marginBottom: 0 }}>
          شرط ورودی: <span className="ltr">-</span> (هر مقدار)، <span className="ltr">{"< 1000"}</span>، <span className="ltr">[1..5]</span>، <span className="ltr">]500..1000]</span>، <span className="ltr">"الف","ب"</span>، <span className="ltr">not("x")</span> یا عبارت. خروجی: مقدار ثابت (<span className="ltr">"متن"</span>، عدد، <span className="ltr">true</span>) یا عبارت.
        </Typography.Paragraph>
      </Card>
      {usedBy.length > 0 && (
        <Card size="small" title="فرایندهایی که با این جدول تصمیم می‌گیرند" style={{ marginTop: 12 }}>
          <List size="small" dataSource={usedBy} rowKey={(u) => `${u.processId}-${u.processVersion}`}
            renderItem={(u) => (
              <List.Item>
                <Space wrap size={6}>
                  <a onClick={() => nav(`/processes/${u.processId}`)}>{u.processName}</a>
                  <span>نسخهٔ {faNum(u.processVersion)} فرایند با نسخهٔ {faNum(u.decisionVersion)} جدول</span>
                  {u.current && <Tag color="green">نسخهٔ جاری فرایند</Tag>}
                  {u.decisionVersion !== q.data.version && <Tag color="orange">نسخهٔ پیشین جدول</Tag>}
                </Space>
              </List.Item>
            )} />
        </Card>
      )}
      <DecisionTester open={testOpen} def={def} onClose={() => setTestOpen(false)} onMatched={setMatched} />
      <TextPrompt open={saveOpen} title="ذخیرهٔ پیش‌نویس" label="شرح تغییر (اختیاری)" okText="ذخیره" onCancel={() => setSaveOpen(false)} onOk={save} />
      <TextPrompt open={publishOpen} title="انتشار نسخهٔ تازهٔ جدول" label="شرح تغییر (اختیاری؛ بی آن، شرح پیش‌نویس)" okText="انتشار"
        onCancel={() => setPublishOpen(false)} onOk={publish} />
    </div>
  );
}

const splitList = (text: string) => text.split(/[,،]/).map((s) => s.trim()).filter(Boolean);
const sameList = (a: string[], b: string[]) => a.length === b.length && a.every((x, i) => x === b[i]);

/**
 * A list typed as text («board, committee, region»; the Persian comma separates too). The text stays as typed while the
 * list follows it on every key — re-joining it at once would swallow a trailing comma or space — and is tidied on blur
 * or rewritten when the list changes from elsewhere.
 */
function ValueListInput({ values, onChange }: { values: string[]; onChange: (values: string[]) => void }) {
  const [text, setText] = useState(values.join(", "));
  useEffect(() => setText((t) => (sameList(splitList(t), values) ? t : values.join(", "))), [values]);
  return (
    <Input className="ltr" value={text} onBlur={() => setText(splitList(text).join(", "))}
      onChange={(e) => { setText(e.target.value); onChange(splitList(e.target.value)); }} />
  );
}

function ColumnHead({ kind, label, sub, fields, type, onType, canEdit, onRemove }: {
  kind: string; label?: string; sub: React.ReactNode; canEdit: boolean; onRemove?: () => void;
  /** a text field (value, onChange) or an input of its own */
  fields: { label: string; value?: string; ltr?: boolean; onChange?: (v: string) => void; input?: React.ReactNode }[];
  type?: string; onType: (t: string) => void;
}) {
  const [open, setOpen] = useState(false);
  return (
    <div style={{ minWidth: 140 }}>
      <Tooltip title={canEdit ? "برای ویرایش ستون بزنید" : undefined}>
        <a onClick={() => canEdit && setOpen(true)} style={{ color: "inherit" }}>
          <div><Tag color={kind === "ورودی" ? "blue" : "green"} style={{ marginInlineEnd: 4 }}>{kind}</Tag>{label}</div>
          <div className="muted" style={{ fontSize: 12, fontWeight: 400 }}>{sub}</div>
        </a>
      </Tooltip>
      <Modal open={open} title={`ستون ${kind}`} onCancel={() => setOpen(false)} footer={<Space>{onRemove && <Button danger onClick={() => { onRemove(); setOpen(false); }}>حذف ستون</Button>}<Button type="primary" onClick={() => setOpen(false)}>بستن</Button></Space>}>
        <Form layout="vertical">
          {fields.map((f) => (
            <Form.Item key={f.label} label={f.label}>
              {f.input ?? <Input className={f.ltr ? "ltr" : undefined} value={f.value} onChange={(e) => f.onChange?.(e.target.value)} />}
            </Form.Item>
          ))}
          <Form.Item label="نوع"><Select value={type ?? "string"} onChange={onType} options={TYPES} /></Form.Item>
        </Form>
      </Modal>
    </div>
  );
}

/** Values typed in the tester: numbers and booleans as such (Persian digits and separators accepted), the rest text. */
function typed(raw: string): unknown {
  const t = raw.trim().replace(/[۰-۹]/g, (d) => String("۰۱۲۳۴۵۶۷۸۹".indexOf(d))).replace(/[,٬_]/g, "");
  if (t === "") return null;
  if (/^-?\d+(\.\d+)?$/.test(t)) return Number(t);
  if (t === "true" || t === "بله") return true;
  if (t === "false" || t === "خیر") return false;
  return raw.trim();
}

function setPath(target: Record<string, any>, path: string, value: unknown) {
  const parts = path.split(".");
  let o = target;
  parts.slice(0, -1).forEach((p) => { o = o[p] = typeof o[p] === "object" && o[p] ? o[p] : {}; });
  o[parts[parts.length - 1]] = value;
}

export function DecisionTester({ open, def, onClose, onMatched }: { open: boolean; def: DecisionDefinition; onClose: () => void; onMatched?: (rules: number[]) => void }) {
  const simple = useMemo(() => def.inputs.filter((i) => /^[\p{L}_$][\p{L}\p{N}_$]*(\.[\p{L}_$][\p{L}\p{N}_$]*)*$/u.test(i.expression.trim())), [def.inputs]);
  const [values, setValues] = useState<Record<string, string>>({});
  const [extra, setExtra] = useState("");
  const [result, setResult] = useState<{ result: any; matchedRules: number[]; outputs: any[]; hitPolicy: string } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async () => {
    setBusy(true);
    setError(null);
    try {
      const inputs: Record<string, any> = {};
      if (extra.trim()) Object.assign(inputs, JSON.parse(extra));
      simple.forEach((i) => setPath(inputs, i.expression.trim(), typed(values[i.id] ?? "")));
      const r = await api.post<{ result: any; matchedRules: number[]; outputs: any[]; hitPolicy: string }>("/decisions/test", { definition: def, inputs });
      setResult(r);
      onMatched?.(r.matchedRules);
    } catch (e) {
      setResult(null);
      onMatched?.([]);
      setError(e instanceof SyntaxError ? "متغیرهای دیگر JSON درست نیست." : errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal open={open} title="آزمون جدول تصمیم" onCancel={onClose} width={640} footer={<Space><Button onClick={onClose}>بستن</Button><Button type="primary" loading={busy} onClick={run}>ارزیابی</Button></Space>}>
      <Form layout="vertical">
        {/* the gap goes on an RTL wrapper: on the LTR span itself «inline start» is its far (left) side */}
        {simple.map((i) => (
          <Form.Item key={i.id} label={<>{i.label ?? i.expression}<span className="muted" style={{ marginInlineStart: 6 }}><span className="ltr">{i.expression}</span></span></>}>
            <Input value={values[i.id] ?? ""} onChange={(e) => setValues({ ...values, [i.id]: e.target.value })} placeholder={i.type === "number" ? "عدد" : i.type === "boolean" ? "true / false" : "متن"} />
          </Form.Item>
        ))}
        {simple.length < def.inputs.length && (
          <Form.Item label="متغیرهای دیگر (JSON) برای ورودی‌های عبارتی" help={<span className="ltr">{'{"customer": {"grade": "A"}}'}</span>}>
            <Input.TextArea className="ltr" rows={3} value={extra} onChange={(e) => setExtra(e.target.value)} />
          </Form.Item>
        )}
      </Form>
      {error && <Alert type="error" title={error} />}
      {result && (
        <Alert type={result.matchedRules.length ? "success" : "warning"}
          title={result.matchedRules.length ? `قاعده‌های منطبق: ${result.matchedRules.map((n) => faNum(n)).join("، ")}` : "هیچ قاعده‌ای منطبق نشد"}
          description={<pre className="ltr" style={{ margin: 0, whiteSpace: "pre-wrap" }}>{JSON.stringify(result.result, null, 2)}</pre>} />
      )}
    </Modal>
  );
}
