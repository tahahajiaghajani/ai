// «فرایندها»: the processes a person can see (all workspaces, or one workspace's tab), creating a process,
// and the process page (cases, versions, settings, permissions).
import { useState } from "react";
import { useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Alert, App, Button, Card, Col, Dropdown, Empty, Form, Input, InputNumber, Modal, Radio, Result, Row, Select, Space, Spin, Table, Tabs, Tag, message,
} from "antd";
import { ApartmentOutlined, EditOutlined, LockOutlined, MoreOutlined, PlayCircleOutlined, PlusOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, refusedSecurable, requestAccessItem } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import type { FieldDef } from "@/components/ConditionBuilder";
import { faNum } from "@/lib/persian";
import { BpmnViewerView } from "./bpmn/bpmn";
import { processApi, useReference, type ProcessSummary } from "./api";
import { CasesPage } from "./CasesPage";
import { DueEditor } from "./designer/sla";
import { DateText } from "./shared";

export const PROCESS_STATUS: Record<string, { label: string; color: string }> = {
  draft: { label: "پیش‌نویس", color: "default" },
  published: { label: "منتشرشده", color: "green" },
  archived: { label: "بایگانی", color: "default" },
};

/** Instance fields for item-level row filters of a process (MonitorInstances/ManageInstances on «some cases»). */
export const INSTANCE_ROW_FIELDS: FieldDef[] = [
  { key: "number", label: "شمارهٔ پرونده" },
  { key: "title", label: "عنوان" },
  { key: "status", label: "وضعیت", type: "select", options: [{ value: "active", label: "در جریان" }, { value: "completed", label: "پایان‌یافته" }, { value: "cancelled", label: "لغوشده" }, { value: "suspended", label: "معلق" }] },
  { key: "initiatorId", label: "آغازگر", type: "user" },
  { key: "orgUnitId", label: "واحد آغازگر", type: "unit" },
  { key: "businessKey", label: "شناسهٔ کسب‌وکار" },
  { key: "startedAt", label: "تاریخ آغاز", type: "date" },
  { key: "priority", label: "اولویت", type: "number" },
];

function useWorkspacesList() {
  return useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces"), staleTime: 60_000 });
}

export function ProcessList({ workspace }: { workspace?: Workspace }) {
  const nav = useNavigate();
  const [q, setQ] = useState("");
  const [creating, setCreating] = useState(false);
  const [perm, setPerm] = useState<ProcessSummary | null>(null);
  const list = useQuery({ queryKey: ["processes", workspace?.id ?? "all"], queryFn: () => processApi.list(workspace?.id) });
  const workspaces = useWorkspacesList();
  // an archived workspace's processes start no case and are not designed until it is restored (the server refuses both)
  const frozen = !!workspace?.archivedAt;
  const designable = (workspace ? [workspace] : workspaces.data ?? []).filter((w) => !w.archivedAt && w.permissions.includes("design_process"));
  const wsName = (id: string) => workspaces.data?.find((w) => w.id === id)?.name;
  const rows = (list.data ?? []).filter((p) => !q || (p.name + p.key + (p.category ?? "")).includes(q));

  const table = (
    <>
      <Space style={{ marginBottom: 12 }} wrap>
        <Input.Search allowClear placeholder="جستجو" style={{ width: 240 }} onSearch={setQ} onChange={(e) => !e.target.value && setQ("")} />
        {workspace && designable.length > 0 && <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>فرایند تازه</Button>}
      </Space>
      <Table<ProcessSummary>
        size="small"
        rowKey="id"
        loading={list.isLoading}
        dataSource={rows}
        pagination={rows.length > 30 ? { pageSize: 30 } : false}
        locale={{ emptyText: <Empty description="فرایندی نیست" /> }}
        columns={[
          { title: "نام", key: "n", render: (p) => <a onClick={() => nav(`/processes/${p.id}`)}>{p.name}</a> },
          { title: "دسته", dataIndex: "category", render: (c?: string) => c ?? "—" },
          ...(workspace ? [] : [{ title: "فضای کاری", key: "w", render: (p: ProcessSummary) => wsName(p.workspaceId) ?? "—" }]),
          { title: "وضعیت", key: "s", render: (p) => <Tag color={PROCESS_STATUS[p.status]?.color}>{PROCESS_STATUS[p.status]?.label ?? p.status}</Tag> },
          { title: "نسخه", dataIndex: "currentVersion", render: (v?: number) => (v ? faNum(v) : "—") },
          { title: "پرونده‌های در جریان", dataIndex: "activeInstances", render: (v?: number | null) => (v == null ? "—" : faNum(v)) },
          { title: "به‌روزرسانی", dataIndex: "updatedAt", render: (v: string) => <DateText value={v} withTime={false} /> },
          {
            title: "", key: "x", render: (p) => (
              <Space size={4}>
                {!frozen && p.status === "published" && p.permissions.includes("start") && <Button size="small" icon={<PlayCircleOutlined />} onClick={() => nav(`/processes/${p.id}/start`)}>شروع</Button>}
                {!frozen && p.permissions.includes("design_process") && <Button size="small" icon={<EditOutlined />} onClick={() => nav(`/processes/${p.id}/design`)}>طراحی</Button>}
                {p.permissions.includes("manage_permissions") && <PermissionsButton item="process" size="small" onClick={() => setPerm(p)} />}
              </Space>
            ),
          },
        ]}
      />
      <CreateProcess open={creating} workspaces={designable} fixed={workspace} onClose={() => setCreating(false)} />
      {perm && (
        <PermissionsPanel securableId={perm.securableId} open onClose={() => setPerm(null)} title={`دسترسی‌های «${perm.name}»`} rowFields={INSTANCE_ROW_FIELDS} />
      )}
    </>
  );
  if (workspace) return table;
  return (
    <div className="page">
      <PageHeader title="فرایندها" actions={designable.length > 0 && <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>فرایند تازه</Button>} />
      {table}
    </div>
  );
}

function CreateProcess({ open, workspaces, fixed, onClose }: { open: boolean; workspaces: Workspace[]; fixed?: Workspace; onClose: () => void }) {
  const nav = useNavigate();
  const qc = useQueryClient();
  const [form] = Form.useForm();
  const [busy, setBusy] = useState(false);
  const start = Form.useWatch("start", form);
  const composing = start === "compose";
  const submit = async (v: any) => {
    if (v.start === "compose") {
      // the composer creates nothing until its preview is accepted: only the workspace and the name go along
      const qs = new URLSearchParams({ workspaceId: fixed?.id ?? v.workspaceId });
      if (v.name?.trim()) qs.set("name", v.name.trim());
      onClose();
      form.resetFields();
      nav(`/processes/compose?${qs}`);
      return;
    }
    setBusy(true);
    try {
      const r = await api.post<{ id: string }>("/processes", {
        workspaceId: fixed?.id ?? v.workspaceId, key: v.key, name: v.name, description: v.description, category: v.category,
      });
      qc.invalidateQueries({ queryKey: ["processes"] });
      onClose();
      form.resetFields();
      nav(v.start === "simple" ? `/processes/${r.id}/simple` : v.start === "ai" ? `/processes/${r.id}/design?ai=1` : `/processes/${r.id}/design`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title="فرایند تازه" open={open} onCancel={onClose} onOk={() => form.submit()} okText="ساخت" cancelText="انصراف" confirmLoading={busy} destroyOnHidden>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ start: "simple", workspaceId: workspaces.length === 1 ? workspaces[0].id : undefined }}>
        {!fixed && (
          <Form.Item name="workspaceId" label="فضای کاری" rules={[{ required: true, message: "فضای کاری را انتخاب کنید" }]}>
            <Select options={workspaces.map((w) => ({ value: w.id, label: w.name }))} />
          </Form.Item>
        )}
        <Form.Item name="name" label={composing ? "نام (اختیاری)" : "نام"} rules={[{ required: !composing, message: "نام لازم است" }]}><Input /></Form.Item>
        {!composing && (
          <>
            <Form.Item name="key" label="کلید لاتین" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,60}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}><Input className="ltr" /></Form.Item>
            <Form.Item name="category" label="دسته"><Input placeholder="مثلاً اعتبارات" /></Form.Item>
            <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
          </>
        )}
        <Form.Item name="start" label="شروع طراحی با">
          <Radio.Group>
            <Space orientation="vertical">
              <Radio value="simple">زنجیرهٔ تأیید ساده</Radio>
              <Radio value="design">طراح کامل BPMN</Radio>
              <Radio value="ai">پیش‌نویس از شرح فارسی (هوش مصنوعی)</Radio>
              <Radio value="compose">ساخت کامل با هوش مصنوعی (فرم‌ها، مراحل و مسئولان)</Radio>
            </Space>
          </Radio.Group>
        </Form.Item>
      </Form>
    </Modal>
  );
}

export function ProcessPage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const proc = useQuery({ queryKey: ["process", id], queryFn: () => processApi.get(id!) });
  const [perm, setPerm] = useState(false);
  const [view, setView] = useState<number | null>(null);
  const { modal } = App.useApp();
  if (proc.isLoading) return <div className="page"><Spin /></div>;
  if (refusedSecurable(proc.error)) return <div className="page"><AccessDenied error={proc.error} /></div>;
  if (proc.error || !proc.data) return <div className="page"><Result status="404" title="فرایند پیدا نشد" subTitle={errorMessage(proc.error)} /></div>;
  const p = proc.data;
  const can = (code: string) => p.permissions.includes(code);
  const more: any[] = [];
  if (can("design_process")) more.push({ key: "simple", label: "طراح ساده (زنجیرهٔ تأیید)", onClick: () => nav(`/processes/${id}/simple`) });
  if (can("manage_permissions")) more.push({ key: "perm", icon: <LockOutlined />, label: "دسترسی‌ها", onClick: () => setPerm(true) });
  else more.push(requestAccessItem(p.securableId, nav)!);
  if (can("design_process") && p.status !== "archived")
    more.push({
      key: "archive", danger: true, label: "بایگانی فرایند",
      onClick: () => modal.confirm({
        title: "این فرایند بایگانی شود؟", content: "پرونده‌های بسته می‌مانند؛ پرونده‌ی تازه آغاز نمی‌شود.", okText: "بایگانی", cancelText: "انصراف", okButtonProps: { danger: true },
        onOk: async () => {
          try { await api.del(`/processes/${id}`); message.success("بایگانی شد."); qc.invalidateQueries({ queryKey: ["processes"] }); nav("/processes"); }
          catch (e) { message.error(errorMessage(e)); }
        },
      }),
    });

  return (
    <div className="page">
      <PageHeader
        title={<>{p.name} <Tag color={PROCESS_STATUS[p.status]?.color}>{PROCESS_STATUS[p.status]?.label}</Tag></>}
        subtitle={<><span className="ltr">{p.key}</span>{p.category ? ` · ${p.category}` : ""}{p.currentVersion ? ` · نسخهٔ ${faNum(p.currentVersion)}` : ""}</>}
        actions={
          <>
            {p.status === "published" && can("start") && <Button type="primary" icon={<PlayCircleOutlined />} onClick={() => nav(`/processes/${id}/start`)}>شروع پرونده</Button>}
            {can("design_process") && <Button icon={<ApartmentOutlined />} onClick={() => nav(`/processes/${id}/design`)}>طراحی</Button>}
            {can("manage_permissions") && <PermissionsButton item="process" onClick={() => setPerm(true)} />}
            {more.length > 0 && <Dropdown menu={{ items: more }}><Button icon={<MoreOutlined />} /></Dropdown>}
          </>
        }
      />
      {p.description && <Alert type="info" style={{ marginBottom: 12 }} title={p.description} />}
      <Tabs
        destroyOnHidden
        items={[
          { key: "cases", label: "پرونده‌ها", children: <CasesPage processId={p.id} embedded /> },
          {
            key: "versions", label: `نسخه‌ها (${faNum(p.versions.length)})`, children: (
              <Table size="small" rowKey="version" dataSource={p.versions} pagination={false} locale={{ emptyText: "هنوز منتشر نشده است" }}
                columns={[
                  { title: "نسخه", dataIndex: "version", render: (v: number) => <>{faNum(v)} {v === p.currentVersion && <Tag color="green">جاری</Tag>}</> },
                  { title: "انتشار", dataIndex: "publishedAt", render: (v: string) => <DateText value={v} /> },
                  { title: "منتشرکننده", dataIndex: "publishedByName" },
                  { title: "شرح تغییرات", dataIndex: "note" },
                  { title: "پرونده‌های در جریان", dataIndex: "activeInstances", render: (n: number) => faNum(n) },
                  { title: "", key: "x", render: (v: any) => <a onClick={() => setView(v.version)}>نمودار</a> },
                ]} />
            ),
          },
          ...(can("design_process") ? [{ key: "settings", label: "تنظیمات", children: <ProcessSettings processId={p.id} p={p} /> }] : []),
        ]}
      />
      {view !== null && <VersionDiagram processId={p.id} version={view} onClose={() => setView(null)} />}
      <PermissionsPanel securableId={p.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${p.name}»`} rowFields={INSTANCE_ROW_FIELDS} />
    </div>
  );
}

function VersionDiagram({ processId, version, onClose }: { processId: string; version: number; onClose: () => void }) {
  const q = useQuery({ queryKey: ["process-version", processId, version], queryFn: () => api.get<{ xml: string; note?: string }>(`/processes/${processId}/versions/${version}`) });
  return (
    <Modal open title={`نسخهٔ ${faNum(version)}`} onCancel={onClose} footer={null} width="90vw">
      {q.isLoading ? <Spin /> : q.data ? <BpmnViewerView xml={q.data.xml} height={560} /> : <Alert type="error" title={errorMessage(q.error)} />}
    </Modal>
  );
}

function ProcessSettings({ processId, p }: { processId: string; p: ProcessSummary & { settings: Record<string, any> } }) {
  const qc = useQueryClient();
  const [form] = Form.useForm();
  const [busy, setBusy] = useState(false);
  const decisions = useReference().data?.decisions ?? [];
  const s = p.settings ?? {};
  const save = async (v: any) => {
    setBusy(true);
    try {
      const settings = {
        ...s,
        numbering: v.prefix || v.digits ? { prefix: v.prefix || undefined, digits: v.digits || undefined } : undefined,
        titleTemplate: v.titleTemplate || undefined,
        due: v.due ?? undefined,
        priority: v.priority || undefined,
        sensitiveVariables: v.sensitiveVariables?.length ? v.sensitiveVariables : undefined,
      };
      await api.put(`/processes/${processId}`, { key: p.key, name: v.name, description: v.description, category: v.category, icon: p.icon, settings });
      message.success("ذخیره شد.");
      qc.invalidateQueries({ queryKey: ["process", processId] });
      qc.invalidateQueries({ queryKey: ["processes"] });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card size="small" style={{ maxWidth: 720 }}>
      <Form form={form} layout="vertical" onFinish={save} initialValues={{
        name: p.name, description: p.description, category: p.category, prefix: s.numbering?.prefix, digits: s.numbering?.digits,
        titleTemplate: s.titleTemplate, due: s.due,
        priority: s.priority, sensitiveVariables: s.sensitiveVariables ?? [],
      }}>
        <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input /></Form.Item>
        <Row gutter={12}>
          <Col span={12}><Form.Item name="category" label="دسته"><Input /></Form.Item></Col>
          <Col span={12}><Form.Item name="priority" label="اولویت پیش‌فرض پرونده‌ها"><InputNumber min={0} max={100} style={{ width: "100%" }} /></Form.Item></Col>
        </Row>
        <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        <Row gutter={12}>
          <Col span={12}><Form.Item name="prefix" label="پیشوند شمارهٔ پرونده" help="شماره: پیشوند-سال شمسی-ردیف"><Input className="ltr" placeholder="LOAN" /></Form.Item></Col>
          <Col span={12}><Form.Item name="digits" label="تعداد رقم ردیف"><InputNumber min={1} max={12} style={{ width: "100%" }} placeholder="5" /></Form.Item></Col>
        </Row>
        <Form.Item name="titleTemplate" label="قالب عنوان پرونده" help="مثلاً: درخواست {{customerName}} — {{amount}}"><Input /></Form.Item>
        <Form.Item name="due" label="مهلت کل پرونده" help="از شروع پرونده؛ یا تاریخی که در فرم شروع آمده (مثلاً تاریخ وعده به مشتری) یا جدول تصمیم">
          <DueEditor onChange={() => {}} decisions={decisions} />
        </Form.Item>
        <Form.Item name="sensitiveVariables" label="داده‌های حساس (به هوش مصنوعی فرستاده نمی‌شوند)">
          <Select mode="tags" className="ltr" placeholder="نام متغیر" />
        </Form.Item>
        <Button type="primary" htmlType="submit" loading={busy}>ذخیره</Button>
      </Form>
    </Card>
  );
}
