// The case page: the diagram with done/active/incident steps, steps and tasks, history, variables, incidents,
// timers, files, comments, AI summary and the administrator's actions (suspend, cancel, retry, variables, migrate).
import { useMemo, useState } from "react";
import { useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Alert, Button, Card, Col, Descriptions, Dropdown, Empty, Input, Modal, Popconfirm, Result, Row, Select, Space, Spin, Table, Tabs, Tag, Tooltip, Typography, message,
} from "antd";
import {
  BulbOutlined, DeleteOutlined, EditOutlined, LockOutlined, MoreOutlined, PauseCircleOutlined, PlayCircleOutlined, PlusOutlined, PrinterOutlined, RedoOutlined, StopOutlined, SwapOutlined,
} from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { faNum } from "@/lib/persian";
import { BpmnViewerView } from "./bpmn/bpmn";
import { useKartableLive, type InstanceDetail } from "./api";
import { AttachmentList, CaseNumber, CaseTimeline, DateText, OutcomeTag, SlaTag, StatusTag, TASK_KIND, TaskStatusTag, TextPrompt, ltrText } from "./shared";

const json = (v: unknown) => (typeof v === "string" ? v : JSON.stringify(v));

export function InstancePage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  useKartableLive();
  const q = useQuery({ queryKey: ["instance", id], queryFn: () => api.get<InstanceDetail>(`/instances/${id}`) });
  const [node, setNode] = useState<string | null>(null);
  const [dialog, setDialog] = useState<null | "cancel" | "suspend" | "comment" | "migrate" | { variable: string | null }>(null);
  const [perm, setPerm] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const summary = useQuery({
    queryKey: ["case-summary", id],
    queryFn: () => api.post<{ summary: string; ai: boolean; message?: string }>(`/instances/${id}/ai/summary`),
    enabled: false,
  });

  const refresh = () => {
    qc.invalidateQueries({ queryKey: ["instance", id] });
    qc.invalidateQueries({ queryKey: ["instances"] });
  };
  const run = async (fn: () => Promise<any>, ok: string) => {
    setBusy(true);
    try {
      const r = await fn();
      message.success(ok);
      refresh();
      return r;
    } catch (e) {
      message.error(errorMessage(e));
      throw e;
    } finally {
      setBusy(false);
    }
  };

  const nodeNames = useMemo(() => {
    const names: Record<string, string> = {};
    if (!q.data?.xml) return names;
    try {
      const doc = new DOMParser().parseFromString(q.data.xml, "application/xml");
      doc.querySelectorAll("[id]").forEach((el) => { names[el.getAttribute("id")!] = el.getAttribute("name") || el.getAttribute("id")!; });
    } catch { /* names stay ids */ }
    return names;
  }, [q.data?.xml]);

  if (q.isLoading) return <div className="page"><Spin /></div>;
  if (refusedSecurable(q.error)) return <div className="page"><AccessDenied error={q.error} extra={<Button onClick={() => nav("/cases")}>پرونده‌ها</Button>} /></div>;
  if (q.error || !q.data) return <div className="page"><Result status="404" title="پرونده پیدا نشد" subTitle={errorMessage(q.error)} extra={<Button onClick={() => nav("/cases")}>پرونده‌ها</Button>} /></div>;
  const d = q.data;
  const i = d.instance;
  const live = i.status === "active" || i.status === "suspended";
  const openIncidents = (d.incidents ?? []).filter((x) => !x.resolvedAt);
  const known = new Set<string>([...d.tasks.map((t) => t.nodeId), ...d.timeline.map((e) => e.nodeId ?? "")].filter(Boolean));
  const tasks = node ? d.tasks.filter((t) => t.nodeId === node) : d.tasks;
  const timeline = node ? d.timeline.filter((e) => e.nodeId === node || (e.taskId && d.tasks.some((t) => t.id === e.taskId && t.nodeId === node))) : d.timeline;

  const adminItems: any[] = [];
  if (d.rights.manage && live) {
    if (openIncidents.length > 0) adminItems.push({ key: "retry", icon: <RedoOutlined />, label: "تلاش دوباره برای همهٔ خطاها", onClick: () => run(() => api.post(`/instances/${id}/retry`), "دوباره تلاش شد.") });
    if (i.status === "active") adminItems.push({ key: "suspend", icon: <PauseCircleOutlined />, label: "تعلیق پرونده", onClick: () => setDialog("suspend") });
    if (i.status === "suspended") adminItems.push({ key: "resume", icon: <PlayCircleOutlined />, label: "ادامهٔ پرونده", onClick: () => run(() => api.post(`/instances/${id}/resume`), "پرونده ادامه یافت.") });
    if (d.versions.length > 1) adminItems.push({ key: "migrate", icon: <SwapOutlined />, label: "انتقال به نسخهٔ دیگر", onClick: () => setDialog("migrate") });
    adminItems.push({ key: "cancel", icon: <StopOutlined />, danger: true, label: "لغو پرونده", onClick: () => setDialog("cancel") });
  }
  if (d.rights.managePermissions)
    adminItems.push({
      key: "perm", icon: <LockOutlined />, label: "دسترسی‌های این پرونده",
      onClick: async () => {
        try {
          const r = i.securableId ? { securableId: i.securableId } : await api.post<{ securableId: string }>(`/instances/${id}/securable`);
          setPerm(r.securableId);
        } catch (e) { message.error(errorMessage(e)); }
      },
    });

  return (
    <div className="page">
      <PageHeader
        title={<>پروندهٔ <CaseNumber value={i.number} /> <StatusTag status={i.status} /> <SlaTag status={i.slaStatus} dueAt={live ? i.dueAt : null} /></>}
        subtitle={<>{i.process.name}{i.title && i.title !== i.process.name ? ` · ${i.title}` : ""} · نسخهٔ {faNum(i.version)}</>}
        actions={
          <>
            {d.rights.view && <Button onClick={() => setDialog("comment")}>نوشتن نظر</Button>}
            <Tooltip title="نسخهٔ چاپی پرونده"><Button icon={<PrinterOutlined />} aria-label="نسخهٔ چاپی پرونده" onClick={() => nav(`/instances/${i.id}/print`)} /></Tooltip>
            {adminItems.length > 0 && <Dropdown menu={{ items: adminItems }}><Button icon={<MoreOutlined />} loading={busy}>مدیریت</Button></Dropdown>}
            {/* the case's own permissions, or its process's (not while a step of the case about them is open: they would
                get nothing to use until it is done) */}
            {!d.rights.managePermissions && !d.rights.subject && <RequestAccessButton securableId={i.securableId ?? i.process.securableId} compact />}
          </>
        }
      />
      {d.managedByOthers && <Alert type="info" showIcon style={{ marginBottom: 12 }} title={d.managedByOthers} />}
      {i.status === "suspended" && <Alert type="warning" showIcon style={{ marginBottom: 12 }} title={<>این پرونده از <DateText value={i.suspendedAt} /> معلق است؛ کارها و زمان‌سنج‌ها متوقف‌اند.</>} />}
      {openIncidents.length > 0 && d.rights.monitor && (
        <Alert type="error" showIcon style={{ marginBottom: 12 }} title={`${faNum(openIncidents.length)} خطای حل‌نشده در این پرونده هست.`} description={openIncidents[0].error} />
      )}
      {i.endReason && !live && <Alert type="info" style={{ marginBottom: 12 }} title={i.endReason} />}
      <Row gutter={16}>
        <Col xs={24} lg={16}>
          <Card size="small" title="نمودار" extra={node && <a onClick={() => setNode(null)}>نمایش همه ({nodeNames[node] ?? node})</a>}>
            <BpmnViewerView xml={d.xml} tone="status" done={d.completedNodes} active={d.activeNodes} incident={d.incidentNodes} onClick={(eid) => setNode(known.has(eid) ? eid : null)} height={380} />
            <Space size={4} style={{ marginTop: 6, fontSize: 12 }} className="muted">
              <Tag color="blue">در جریان</Tag><Tag color="green">انجام‌شده</Tag><Tag color="red">خطا</Tag> برای دیدن کارهای یک مرحله روی آن بزنید.
            </Space>
          </Card>
          <Card size="small" style={{ marginTop: 12 }}>
            <Tabs
              items={[
                { key: "history", label: "سوابق", children: <CaseTimeline items={timeline} /> },
                {
                  key: "tasks", label: `کارها (${faNum(tasks.length)})`, children: (
                    <Table size="small" rowKey="id" dataSource={tasks} pagination={false} scroll={{ x: true }}
                      columns={[
                        { title: "کار", key: "n", render: (t: any) => <a onClick={() => nav(`/tasks/${t.id}`)}>{t.name}</a> },
                        { title: "نوع", dataIndex: "kind", render: (k: string) => TASK_KIND[k] ?? k },
                        { title: "وضعیت", key: "s", render: (t: any) => <><TaskStatusTag status={t.status} /><OutcomeTag outcome={t.outcome} label={t.outcomeLabel} /></> },
                        { title: "انجام‌دهنده", key: "a", render: (t: any) => t.completedByName ? <>{t.completedByName}{t.onBehalfOfName && <span className="muted"> (به جانشینی از {t.onBehalfOfName})</span>}</> : t.assigneeName ?? <span className="muted">صف گروهی</span> },
                        { title: "رسیدن", dataIndex: "createdAt", render: (v: string) => <DateText value={v} /> },
                        { title: "مهلت", key: "d", render: (t: any) => t.status === "open" || t.status === "waiting" ? <><DateText value={t.dueAt} /> <SlaTag status={t.slaStatus} /></> : <DateText value={t.completedAt} /> },
                      ]} />
                  ),
                },
                ...(d.variables ? [{
                  key: "vars", label: "داده‌ها", children: (
                    <Variables vars={d.variables} masked={d.maskedVariables ?? []} editable={d.rights.manage && live} onEdit={(k) => setDialog({ variable: k })}
                      onRemove={(k) => run(() => api.put(`/instances/${id}/variables`, { remove: [k] }), "حذف شد.")} />
                  ),
                }] : []),
                ...(d.incidents ? [{
                  key: "incidents", label: `خطاها (${faNum(openIncidents.length)})`, children: (
                    <Table size="small" rowKey="id" dataSource={d.incidents} pagination={false} locale={{ emptyText: "خطایی ثبت نشده است" }}
                      columns={[
                        // an incident of the case itself (a deadline an event's start could not read) has no step
                        { title: "مرحله", dataIndex: "nodeId", render: (n?: string | null) => (n ? nodeNames[n] ?? n : "کل پرونده") },
                        { title: "خطا", dataIndex: "error", render: (e: string) => <span style={{ whiteSpace: "pre-wrap" }}>{e}</span> },
                        { title: "تلاش", dataIndex: "attempts", render: (n: number) => faNum(n) },
                        { title: "زمان", dataIndex: "createdAt", render: (v: string) => <DateText value={v} /> },
                        {
                          title: "", key: "x", render: (x: any) => x.resolvedAt
                            ? <span className="muted">رفع شد{x.resolvedByName ? ` (${x.resolvedByName})` : ""}</span>
                            : d.rights.manage && (x.nodeId
                              ? <Button size="small" icon={<RedoOutlined />} onClick={() => run(() => api.post(`/instances/${id}/incidents/${x.id}/retry`), "دوباره تلاش شد.")}>تلاش دوباره</Button>
                              // nothing to run again: retrying it closes it
                              : <Button size="small" onClick={() => run(() => api.post(`/instances/${id}/incidents/${x.id}/retry`), "بسته شد.")}>بستن</Button>),
                        },
                      ]} />
                  ),
                }] : []),
                ...(d.timers.length > 0 ? [{
                  key: "timers", label: "زمان‌سنج‌ها", children: (
                    <Table size="small" rowKey="id" dataSource={d.timers} pagination={false}
                      columns={[
                        { title: "مرحله", dataIndex: "nodeId", render: (n: string) => nodeNames[n] ?? n },
                        { title: "نوع", dataIndex: "kind", render: (k: string) => ({ boundary: "مرزی", catch: "انتظار", start: "شروع" } as Record<string, string>)[k] ?? k },
                        { title: "سررسید", dataIndex: "dueAt", render: (v: string) => <DateText value={v} /> },
                      ]} />
                  ),
                }] : []),
                {
                  key: "files", label: `فایل‌ها (${faNum(d.attachments.length)})`, children: (
                    <AttachmentList items={d.attachments} canAttach={d.rights.view}
                      onAttach={async (blobIds) => { await api.post(`/instances/${id}/attachments`, { blobIds }); refresh(); }} />
                  ),
                },
              ]}
            />
          </Card>
        </Col>
        <Col xs={24} lg={8}>
          <Card size="small" title="مشخصات">
            <Descriptions column={1} size="small" items={[
              { key: "p", label: "فرایند", children: <a onClick={() => nav(`/processes/${i.process.id}`)}>{i.process.name}</a> },
              { key: "v", label: "نسخه", children: <>{faNum(i.version)}{i.process.currentVersion && i.process.currentVersion !== i.version && <Tag style={{ marginInlineStart: 6 }}>نسخهٔ جاری: {faNum(i.process.currentVersion)}</Tag>}</> },
              { key: "i", label: "آغازگر", children: i.initiatorName ?? "سامانه" },
              { key: "s", label: "آغاز", children: <DateText value={i.startedAt} /> },
              ...(i.endedAt ? [{ key: "e", label: "پایان", children: <DateText value={i.endedAt} /> }] : []),
              ...(i.dueAt ? [{ key: "d", label: "مهلت پرونده", children: <DateText value={i.dueAt} /> }] : []),
              ...(i.businessKey ? [{ key: "b", label: "شناسهٔ کسب‌وکار", children: <span className="ltr">{i.businessKey}</span> }] : []),
              ...(d.activeNodes.length ? [{ key: "c", label: "مرحلهٔ جاری", children: d.activeNodes.map((n) => <Tag key={n} color="blue">{nodeNames[n] ?? n}</Tag>) }] : []),
              ...(d.parent ? [{ key: "parent", label: "پروندهٔ مادر", children: <a onClick={() => nav(`/instances/${d.parent!.id}`)}>{d.parent.processName} · <CaseNumber value={d.parent.number} /></a> }] : []),
            ]} />
          </Card>
          {(d.minutes?.length ?? 0) > 0 && (
            <Card size="small" title="صورتجلسه‌ها" style={{ marginTop: 12 }}>
              {d.minutes!.map((m) => (
                <div key={m.id} style={{ marginBottom: 6 }}>
                  <a onClick={() => nav(`/instances/${i.id}/minutes/${m.id}`)}>{m.title}</a>{" "}
                  <Tag color={m.approved ? "green" : "red"}>{m.approved ? "تصویب" : "رد"}</Tag>
                  <span className="muted" style={{ fontSize: 12 }}><DateText value={m.decidedAt} /></span>
                </div>
              ))}
            </Card>
          )}
          {d.children.length > 0 && (
            <Card size="small" title="پرونده‌های فرعی" style={{ marginTop: 12 }}>
              {d.children.map((c) => (
                <div key={c.id} style={{ marginBottom: 6 }}>
                  <a onClick={() => nav(`/instances/${c.id}`)}>{c.processName} · <CaseNumber value={c.number} /></a> <StatusTag status={c.status} />
                </div>
              ))}
            </Card>
          )}
          <Card size="small" title={<><BulbOutlined /> خلاصهٔ پرونده</>} style={{ marginTop: 12 }}
            extra={<Button size="small" loading={summary.isFetching} onClick={() => summary.refetch()}>{summary.data ? "تازه‌سازی" : "ساخت خلاصه"}</Button>}>
            {summary.error ? <Alert type="error" title={errorMessage(summary.error)} /> : summary.data ? (
              <>
                {!summary.data.ai && summary.data.message && <Alert type="warning" style={{ marginBottom: 8 }} title={summary.data.message} />}
                <Typography.Paragraph style={{ whiteSpace: "pre-wrap", margin: 0 }}>{summary.data.summary}</Typography.Paragraph>
              </>
            ) : <span className="muted">خلاصه از سوابق پرونده ساخته می‌شود؛ داده‌های حساس به مدل فرستاده نمی‌شود.</span>}
          </Card>
        </Col>
      </Row>

      <TextPrompt open={dialog === "comment"} title="نظر تازه" label="متن نظر (همهٔ مشارکت‌کنندگان می‌بینند)" required onCancel={() => setDialog(null)}
        onOk={async (body) => { await run(() => api.post(`/instances/${id}/comments`, { body }), "نظر ثبت شد."); setDialog(null); }} />
      <TextPrompt open={dialog === "suspend"} title="تعلیق پرونده" label="علت تعلیق" onCancel={() => setDialog(null)} okText="تعلیق"
        onOk={async (reason) => { await run(() => api.post(`/instances/${id}/suspend`, { reason }), "پرونده معلق شد."); setDialog(null); }} />
      <TextPrompt open={dialog === "cancel"} title="لغو پرونده" label="علت لغو (در سوابق می‌ماند؛ کارهای باز بسته می‌شوند)" required onCancel={() => setDialog(null)} okText="لغو پرونده"
        onOk={async (reason) => { await run(() => api.post(`/instances/${id}/cancel`, { reason }), "پرونده لغو شد."); setDialog(null); }} />
      {typeof dialog === "object" && dialog && "variable" in dialog && (
        <VariableDialog name={dialog.variable} value={dialog.variable ? d.variables?.[dialog.variable] : undefined} onCancel={() => setDialog(null)}
          onOk={async (k, v) => { await run(() => api.put(`/instances/${id}/variables`, { set: { [k]: v } }), "ذخیره شد."); setDialog(null); }} />
      )}
      {dialog === "migrate" && (
        <MigrateDialog instanceId={id!} processId={i.process.id} current={i.version} versions={d.versions} nodeNames={nodeNames} onClose={() => setDialog(null)} onDone={refresh} />
      )}
      {perm && <PermissionsPanel securableId={perm} open onClose={() => setPerm(null)} title={`دسترسی‌های پروندهٔ ${ltrText(i.number)}`} />}
    </div>
  );
}

// a value shown masked (sensitive, without «دیدن داده‌های حساس») is not the value: it is never edited or removed here
export function Variables({ vars, masked, editable, onEdit, onRemove }: {
  vars: Record<string, any>; masked: string[]; editable: boolean; onEdit: (k: string | null) => void; onRemove: (k: string) => void;
}) {
  const rows = Object.entries(vars).filter(([k]) => k !== "tasks").map(([key, value]) => ({ key, value, masked: masked.includes(key) }));
  return (
    <>
      {editable && <Button size="small" icon={<PlusOutlined />} style={{ marginBottom: 8 }} onClick={() => onEdit(null)}>داده‌ی تازه</Button>}
      <Table size="small" rowKey="key" dataSource={rows} pagination={false} locale={{ emptyText: <Empty description="داده‌ای ندارد" image={Empty.PRESENTED_IMAGE_SIMPLE} /> }}
        columns={[
          { title: "نام", dataIndex: "key", render: (k: string) => <span className="ltr">{k}</span> },
          {
            title: "مقدار", key: "value", render: (r: { value: any; masked: boolean }) => (
              <>
                <span className="ltr" style={{ wordBreak: "break-all" }}>{json(r.value)?.slice(0, 300)}</span>
                {r.masked && <Tag icon={<LockOutlined />} style={{ marginInlineStart: 8 }}>محرمانه</Tag>}
              </>
            ),
          },
          ...(editable ? [{
            title: "", key: "x", width: 90, render: (r: { key: string; masked: boolean }) => r.masked ? null : (
              <Space>
                <Button size="small" type="text" icon={<EditOutlined />} onClick={() => onEdit(r.key)} />
                <Popconfirm title="این داده حذف شود؟" onConfirm={() => onRemove(r.key)}><Button size="small" type="text" danger icon={<DeleteOutlined />} /></Popconfirm>
              </Space>
            ),
          }] : []),
        ]} />
    </>
  );
}

function VariableDialog({ name, value, onCancel, onOk }: { name: string | null; value: any; onCancel: () => void; onOk: (k: string, v: any) => Promise<void> }) {
  const [key, setKey] = useState(name ?? "");
  const [text, setText] = useState(value === undefined ? "" : JSON.stringify(value, null, 2));
  const [busy, setBusy] = useState(false);
  // JSON when it parses (numbers, booleans, objects), otherwise the text itself
  const parsed = useMemo(() => {
    if (text.trim() === "") return null;
    try { return JSON.parse(text); } catch { return text; }
  }, [text]);
  const keyOk = /^[\p{L}_$][\p{L}\p{N}_$]*$/u.test(key);
  return (
    <Modal open title={name ? `ویرایش «${name}»` : "داده‌ی تازه"} onCancel={onCancel} okText="ذخیره" cancelText="انصراف" confirmLoading={busy}
      okButtonProps={{ disabled: !keyOk }}
      onOk={async () => { setBusy(true); try { await onOk(key, parsed); } catch { /* shown */ } finally { setBusy(false); } }}>
      <Alert type="warning" style={{ marginBottom: 12 }} title="تغییر داده‌های پرونده در ممیزی ثبت می‌شود و روی شرط‌های مراحل بعد اثر دارد." />
      <div style={{ marginBottom: 6 }}>نام</div>
      <Input className="ltr" value={key} disabled={!!name} onChange={(e) => setKey(e.target.value.trim())} status={key && !keyOk ? "error" : undefined} />
      <div style={{ margin: "12px 0 6px" }}>مقدار (JSON یا متن)</div>
      <Input.TextArea className="ltr" rows={6} value={text} onChange={(e) => setText(e.target.value)} />
    </Modal>
  );
}

interface Migration { ok: boolean; applied: boolean; fromVersion: number; toVersion: number; steps: { tokenId: string; from: string; fromName?: string; to: string; toName?: string; problem?: string }[]; errors: string[] }

function MigrateDialog({ instanceId, processId, current, versions, nodeNames, onClose, onDone }: {
  instanceId: string; processId: string; current: number; versions: number[]; nodeNames: Record<string, string>; onClose: () => void; onDone: () => void;
}) {
  const others = versions.filter((v) => v !== current);
  const [target, setTarget] = useState<number>(others[others.length - 1]);
  const [mapping, setMapping] = useState<Record<string, string>>({});
  const [plan, setPlan] = useState<Migration | null>(null);
  const [busy, setBusy] = useState(false);
  const targetXml = useQuery({ queryKey: ["process-version", processId, target], queryFn: () => api.get<{ xml: string }>(`/processes/${processId}/versions/${target}`), enabled: !!target });
  const targetNodes = useMemo(() => {
    if (!targetXml.data?.xml) return [];
    const doc = new DOMParser().parseFromString(targetXml.data.xml, "application/xml");
    const out: { value: string; label: string }[] = [];
    doc.querySelectorAll("*").forEach((el) => {
      if (!/Task$|^task$|Event$|Gateway$|^subProcess$|^callActivity$/.test(el.localName) || !el.getAttribute("id") || el.localName === "boundaryEvent") return;
      out.push({ value: el.getAttribute("id")!, label: `${el.getAttribute("name") || el.getAttribute("id")} (${el.getAttribute("id")})` });
    });
    return out;
  }, [targetXml.data?.xml]);

  const call = async (dryRun: boolean) => {
    setBusy(true);
    try {
      const r = await api.post<Migration>(`/instances/${instanceId}/migrate`, { targetVersion: target, mapping, dryRun });
      setPlan(r);
      if (!dryRun && r.applied) { message.success(`پرونده به نسخهٔ ${faNum(r.toVersion)} منتقل شد.`); onDone(); onClose(); }
      else if (!dryRun) message.error(r.errors.join(" "));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal open title="انتقال پرونده به نسخهٔ دیگر" width={720} onCancel={onClose} cancelText="بستن" okText="انتقال" confirmLoading={busy}
      okButtonProps={{ disabled: !plan?.ok }} onOk={() => call(false)}>
      <Space wrap style={{ marginBottom: 12 }}>
        <span>از نسخهٔ {faNum(current)} به</span>
        <Select style={{ width: 120 }} value={target} onChange={(v) => { setTarget(v); setPlan(null); }} options={others.map((v) => ({ value: v, label: `نسخهٔ ${faNum(v)}` }))} />
        <Button onClick={() => call(true)} loading={busy}>بررسی (بدون تغییر)</Button>
      </Space>
      {plan && (
        <>
          {plan.errors.length > 0 && <Alert type="error" style={{ marginBottom: 8 }} title={plan.errors.join(" ")} />}
          {plan.ok && <Alert type="success" style={{ marginBottom: 8 }} title="نگاشت کامل است؛ «انتقال» را بزنید." />}
          <Table size="small" rowKey="tokenId" dataSource={plan.steps} pagination={false}
            columns={[
              { title: "مرحلهٔ فعلی", key: "f", render: (s: any) => s.fromName ?? nodeNames[s.from] ?? s.from },
              {
                title: "در نسخهٔ مقصد", key: "t", render: (s: any) => (
                  <Select size="small" style={{ minWidth: 220 }} showSearch optionFilterProp="label" value={mapping[s.from] ?? s.to}
                    options={targetNodes} onChange={(v) => { setMapping({ ...mapping, [s.from]: v }); setPlan(null); }} />
                ),
              },
              { title: "", key: "p", render: (s: any) => s.problem ? <Typography.Text type="danger">{s.problem}</Typography.Text> : <Tag color="green">درست</Tag> },
            ]} />
        </>
      )}
      <div className="muted" style={{ fontSize: 12, marginTop: 8 }}>
        فقط مرحله‌های هم‌نوع نگاشت می‌شوند؛ کارهای باز همان‌جا می‌مانند و زمان‌سنج‌های مرزی دوباره ساخته می‌شوند.
      </div>
    </Modal>
  );
}
