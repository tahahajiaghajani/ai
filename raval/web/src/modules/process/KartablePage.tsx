// «کارتابل»: folders (current, group queues, follow-up, done, drafts, CC) with counts and live refresh; bulk complete,
// forward and initial over selected tasks (a result per task) and the recall of a forward from the follow-up folder;
// the SLA-breach risk of each open task, a high-risk filter and the sort by risk.
import { useMemo, useState } from "react";
import { useNavigate, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, App, Badge, Button, Col, Dropdown, Empty, Input, List, Menu, Modal, Radio, Row, Select, Space, Switch, Table, Tag, Tooltip, message, theme } from "antd";
import { InboxOutlined, PlayCircleOutlined, TeamOutlined, UndoOutlined, UserSwitchOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { faNum } from "@/lib/persian";
import { formatJalali, tehranInstant } from "@/lib/jalali";
import { PersonName } from "@/components/PersonAvatar";
import { processApi, useKartable, useKartableCounts, useKartableLive, type BulkResult, type FollowUpItem, type Outcome, type TaskListItem } from "./api";
import { CaseNumber, DateText, OutcomeTag, SlaRiskTag, SlaTag, StatusTag, TASK_KIND } from "./shared";

type BulkAction = "complete" | "forward" | "paraf";
const BULK_LABEL: Record<BulkAction, string> = { complete: "انجام گروهی", forward: "ارجاع گروهی", paraf: "پاراف گروهی" };
/** As many tasks as one bulk action takes (KartableActions.BulkLimit on the server). */
export const BULK_LIMIT = 100;

const FOLDERS = [
  { key: "current", label: "کارتابل جاری" },
  { key: "group", label: "صف‌های گروهی" },
  { key: "followup", label: "پیگیری" },
  { key: "done", label: "انجام‌شده" },
  { key: "drafts", label: "پیش‌نویس‌ها" },
  { key: "cc", label: "رونوشت‌ها" },
];

export function StartMenu({ size }: { size?: "small" | "middle" }) {
  const nav = useNavigate();
  const startable = useQuery({ queryKey: ["processes", "startable"], queryFn: processApi.startable, staleTime: 60_000 });
  const items = (startable.data ?? []).map((p) => ({ key: p.id, label: p.name, onClick: () => nav(`/processes/${p.id}/start`) }));
  return (
    <Dropdown menu={{ items: items.length ? items : [{ key: "none", label: "فرایندی برای شروع ندارید", disabled: true }] }}>
      <Button type="primary" size={size} icon={<PlayCircleOutlined />}>شروع پرونده</Button>
    </Dropdown>
  );
}

export function KartablePage() {
  const nav = useNavigate();
  const { token } = theme.useToken();
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const folder = params.get("folder") ?? "current";
  const queue = params.get("queue") ?? undefined;
  const [q, setQ] = useState("");
  const [overdue, setOverdue] = useState(params.get("overdue") === "1");
  const [highRisk, setHighRisk] = useState(params.get("risk") === "high");
  const [sort, setSort] = useState(params.get("sort") === "risk" ? "risk" : "");
  const [state, setState] = useState("open");
  const [page, setPage] = useState(1);
  const [delegOpen, setDelegOpen] = useState(false);
  const [selected, setSelected] = useState<TaskListItem[]>([]);
  const [bulk, setBulk] = useState<BulkAction | null>(null);
  const [results, setResults] = useState<{ action: BulkAction; result: BulkResult; tasks: TaskListItem[] } | null>(null);
  const { modal } = App.useApp();
  useKartableLive();
  const counts = useKartableCounts();
  const openFolder = folder === "current" || folder === "group";
  const list = useKartable(folder, {
    queue, q: q || undefined, overdue: overdue || undefined, state: folder === "followup" ? state : undefined,
    risk: openFolder && highRisk ? "high" : undefined, sort: openFolder && sort ? sort : undefined, page, pageSize: 20,
  });
  const c = counts.data?.counts;
  const go = (f: string, qu?: string) => {
    setPage(1);
    setSelected([]);
    setParams(qu ? { folder: f, queue: qu } : { folder: f });
  };
  const selectable = openFolder;

  // the forward of mine its receiver has not opened or claimed yet comes back to my kartable
  const recall = (taskId: string) => modal.confirm({
    title: "بازپس‌گیری ارجاع",
    content: "کار به کارتابل شما برمی‌گردد و گیرنده آن را دیگر نمی‌بیند.",
    okText: "بازپس‌گیری", cancelText: "انصراف",
    onOk: async () => {
      try {
        await api.post(`/tasks/${taskId}/recall`);
        message.success("ارجاع بازپس گرفته شد؛ کار در کارتابل جاری شماست.");
      } catch (e) {
        message.error(errorMessage(e));
      }
      qc.invalidateQueries({ queryKey: ["kartable"] });
    },
  });

  const menuItems = useMemo(() => FOLDERS.map((f) => {
    const n = f.key === "current" ? c?.current : f.key === "group" ? c?.group : f.key === "followup" ? c?.followup : f.key === "drafts" ? c?.drafts : f.key === "cc" ? c?.cc : undefined;
    // the count on the folder's line, at its middle (a flex row stretches the badge to the item's height otherwise)
    const label = (
      <span className="kartable-folder" style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 8 }}>
        {f.label}
        {!!n && <Badge count={faNum(n)} style={{ backgroundColor: f.key === "cc" ? token.purple : token.colorPrimary }} />}
      </span>
    );
    if (f.key === "group" && (counts.data?.queues.length ?? 0) > 0)
      return {
        key: f.key, label, children: counts.data!.queues.map((qq) => ({
          key: `group|${qq.key}`, label: <span className="kartable-folder" style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 8 }}>{qq.name}<Badge count={faNum(qq.count)} /></span>,
        })),
      };
    return { key: f.key, label };
  }), [c, counts.data, token]);

  const taskColumns = [
    {
      title: "کار", key: "name", render: (t: TaskListItem) => (
        <div>
          <a onClick={() => nav(`/tasks/${t.id}`)}>{t.name}</a>{" "}
          {t.kind !== "user" && <Tag>{TASK_KIND[t.kind] ?? t.kind}</Tag>}
          {t.status === "waiting" && <Tag color="warning">در انتظار اطلاعات</Tag>}
          {t.returned && <Tag color="orange">برگشتی</Tag>}
          {t.hasDraft && <Tag>پیش‌نویس</Tag>}
          {t.escalationLevel > 0 && <Tag color="red">تشدید</Tag>}
          {t.claimable && folder === "current" && <Tag color="purple" icon={<TeamOutlined />}>صف</Tag>}
          {t.actingFor && <Tooltip title="به جانشینی"><Tag color="cyan">از طرف {t.actingFor}</Tag></Tooltip>}
        </div>
      ),
    },
    {
      title: "پرونده", key: "case", render: (t: TaskListItem) => (
        <div>
          <div>{t.processName} · <CaseNumber value={t.number} /></div>
          {t.title && t.title !== t.processName && <div className="muted" style={{ fontSize: 12 }}>{t.title}</div>}
        </div>
      ),
    },
    { title: "آغازگر", key: "init", render: (t: TaskListItem) => <PersonName name={t.initiatorName} /> },
    folder === "done"
      ? { title: "انجام", key: "done", render: (t: TaskListItem) => <><DateText value={t.completedAt} /> <OutcomeTag outcome={t.outcome} label={t.outcomeLabel} /></> }
      : { title: "مهلت", key: "due", render: (t: TaskListItem) => <><SlaTag status={t.slaStatus} dueAt={t.dueAt} /><SlaRiskTag risk={t.risk} /></> },
    { title: "رسیدن", key: "created", render: (t: TaskListItem) => <DateText value={t.createdAt} /> },
  ];

  const followColumns = [
    { title: "شماره", key: "n", render: (r: FollowUpItem) => <a onClick={() => nav(`/instances/${r.instanceId}`)}><CaseNumber value={r.number} /></a> },
    { title: "پرونده", key: "t", render: (r: FollowUpItem) => <><div>{r.processName}</div><div className="muted" style={{ fontSize: 12 }}>{r.title}</div></> },
    { title: "مرحلهٔ جاری", key: "s", render: (r: FollowUpItem) => r.currentSteps ? <>{r.currentSteps}<div className="muted" style={{ fontSize: 12 }}>{r.currentAssignees}</div></> : <span className="muted">{r.endReason ?? "—"}</span> },
    { title: "وضعیت", key: "st", render: (r: FollowUpItem) => <><StatusTag status={r.status} /><SlaTag status={r.slaStatus} dueAt={r.status === "active" ? r.dueAt : null} /></> },
    { title: "آغاز", key: "a", render: (r: FollowUpItem) => <DateText value={r.startedAt} /> },
    {
      title: "", key: "recall", render: (r: FollowUpItem) => r.recallTaskId && (
        <Button size="small" icon={<UndoOutlined />} onClick={() => recall(r.recallTaskId!)}>بازپس‌گیری ارجاع</Button>
      ),
    },
  ];

  const draftColumns = [
    { title: "پیش‌نویس", key: "t", render: (r: any) => <a onClick={() => nav(r.kind === "start" ? `/processes/${r.processId}/start?draft=${r.id}` : `/tasks/${r.taskId}`)}>{r.title}</a> },
    { title: "نوع", key: "k", render: (r: any) => <Tag>{r.kind === "start" ? "فرم شروع" : "کار"}</Tag> },
    { title: "فرایند", dataIndex: "processName", key: "p" },
    { title: "ذخیره", key: "u", render: (r: any) => <DateText value={r.updatedAt} /> },
    {
      title: "", key: "x", render: (r: any) => r.kind === "start" && (
        <Button size="small" type="text" danger onClick={async () => { await api.del(`/kartable/drafts/${r.id}`); qc.invalidateQueries({ queryKey: ["kartable"] }); }}>حذف</Button>
      ),
    },
  ];

  const ccColumns = [
    {
      title: "رونوشت", key: "t", render: (r: any) => (
        <a style={{ fontWeight: r.readAt ? 400 : 600 }} onClick={async () => {
          if (!r.readAt) await api.post(`/kartable/cc/${r.id}/read`);
          qc.invalidateQueries({ queryKey: ["kartable"] });
          nav(r.taskId ? `/tasks/${r.taskId}` : `/instances/${r.instanceId}`);
        }}>{r.taskName ?? r.title ?? <CaseNumber value={r.number} />}</a>
      ),
    },
    { title: "از", key: "f", render: (r: any) => <PersonName name={r.fromName} /> },
    { title: "هامش", dataIndex: "note", key: "n" },
    { title: "پرونده", key: "c", render: (r: any) => <>{r.processName} · <CaseNumber value={r.number} /></> },
    { title: "زمان", key: "z", render: (r: any) => <DateText value={r.createdAt} /> },
  ];

  const columns: any[] = folder === "followup" ? followColumns : folder === "drafts" ? draftColumns : folder === "cc" ? ccColumns : taskColumns;
  return (
    <div className="page">
      <PageHeader
        title="کارتابل"
        subtitle={c ? <>کارهای جاری: {faNum(c.current)}{c.overdue ? <> · <span style={{ color: token.colorError }}>گذشته از مهلت: {faNum(c.overdue)}</span></> : null}{counts.data?.delegations ? <> · کار جانشینی برای {faNum(counts.data.delegations)} نفر</> : null}</> : undefined}
        actions={<><Button icon={<UserSwitchOutlined />} onClick={() => setDelegOpen(true)}>جانشین</Button><StartMenu /></>}
      />
      <Row gutter={16}>
        <Col xs={24} md={6} lg={5}>
          <Menu mode="inline" items={menuItems} selectedKeys={[queue ? `group|${queue}` : folder]} defaultOpenKeys={["group"]}
            onClick={(e) => { const [f, qu] = e.key.split("|"); go(f, qu); }} style={{ borderRadius: 8 }} />
        </Col>
        <Col xs={24} md={18} lg={19}>
          <Space style={{ marginBottom: 12 }} wrap>
            <Input.Search allowClear placeholder="جستجو در شماره، عنوان و کار" onSearch={(v) => { setQ(v); setPage(1); }} style={{ width: 280 }} />
            {openFolder && <Space><Switch size="small" checked={overdue} onChange={(v) => { setOverdue(v); setPage(1); }} /> فقط گذشته از مهلت</Space>}
            {openFolder && <Space><Switch size="small" aria-label="فقط پرریسک" checked={highRisk} onChange={(v) => { setHighRisk(v); setPage(1); }} /> فقط پرریسک</Space>}
            {openFolder && (
              <Select aria-label="ترتیب" value={sort} onChange={(v) => { setSort(v); setPage(1); }} style={{ width: 170 }}
                options={[{ value: "", label: "ترتیب کارتابل" }, { value: "risk", label: "بیشترین ریسک مهلت" }]} />
            )}
            {folder === "followup" && (
              <Select value={state} onChange={setState} style={{ width: 160 }} options={[{ value: "open", label: "در جریان" }, { value: "closed", label: "بسته‌شده" }, { value: "all", label: "همه" }]} />
            )}
          </Space>
          {selectable && selected.length > 0 && (
            <Space className="raval-bulk-bar" wrap>
              <span>{faNum(selected.length)} کار انتخاب شده</span>
              {selected.length > BULK_LIMIT && <span style={{ color: token.colorError }}>در هر بار حداکثر {faNum(BULK_LIMIT)} کار</span>}
              {(Object.keys(BULK_LABEL) as BulkAction[]).map((a) => (
                <Button key={a} size="small" disabled={selected.length > BULK_LIMIT} onClick={() => setBulk(a)}>{BULK_LABEL[a]}</Button>
              ))}
              <Button size="small" type="text" onClick={() => setSelected([])}>لغو انتخاب</Button>
            </Space>
          )}
          <Table
            size="middle"
            rowKey={(r: any) => r.id ?? r.instanceId}
            rowSelection={selectable ? {
              selectedRowKeys: selected.map((t) => t.id), preserveSelectedRowKeys: true,
              onChange: (_keys, rows) => setSelected((rows as (TaskListItem | undefined)[]).filter((t): t is TaskListItem => !!t)),
            } : undefined}
            loading={list.isLoading}
            dataSource={list.data?.items ?? []}
            columns={columns}
            locale={{ emptyText: <Empty image={<InboxOutlined style={{ fontSize: 48, color: token.colorTextQuaternary }} />} description={folder === "current" ? "کاری در کارتابل شما نیست" : "موردی نیست"} /> }}
            rowClassName={(r: any) => (r.slaStatus === "breached" && (folder === "current" || folder === "group") ? "raval-task-row-overdue" : !r.claimedAt && folder === "current" && !r.claimable ? "raval-task-row-unseen" : "")}
            onRow={(r: any) => ({ onDoubleClick: () => r.id && folder !== "drafts" && folder !== "cc" && folder !== "followup" && nav(`/tasks/${r.id}`) })}
            pagination={{ current: page, pageSize: 20, total: list.data?.total ?? 0, onChange: setPage, showTotal: (t) => `${faNum(t)} مورد`, hideOnSinglePage: true }}
          />
        </Col>
      </Row>
      <DelegationsModal open={delegOpen} onClose={() => setDelegOpen(false)} />
      <BulkDialog action={bulk} tasks={selected} onClose={() => setBulk(null)}
        onDone={(action, result) => {
          setBulk(null);
          setResults({ action, result, tasks: selected });
          // what was refused stays selected, to be looked at or tried again
          const failed = new Set(result.results.filter((r) => !r.ok).map((r) => r.taskId));
          setSelected(selected.filter((t) => failed.has(t.id)));
          qc.invalidateQueries({ queryKey: ["kartable"] });
        }} />
      <BulkResults value={results} onClose={() => setResults(null)} />
    </div>
  );
}

/** The outcomes every selected task has (bulk completion sends one outcome to all of them). */
export function sharedOutcomes(tasks: TaskListItem[]): Outcome[] {
  if (tasks.length === 0) return [];
  return (tasks[0].outcomes ?? []).filter((o) => tasks.every((t) => (t.outcomes ?? []).some((x) => x.key === o.key)));
}

/** One action over the selected tasks: each goes through the same server call (and checks) as the single action. */
function BulkDialog({ action, tasks, onClose, onDone }: {
  action: BulkAction | null; tasks: TaskListItem[]; onClose: () => void; onDone: (action: BulkAction, result: BulkResult) => void;
}) {
  const outcomes = useMemo(() => sharedOutcomes(tasks), [tasks]);
  const [outcome, setOutcome] = useState<string | undefined>();
  const [target, setTarget] = useState<Principal | null>(null);
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  const reset = () => { setOutcome(undefined); setTarget(null); setText(""); };
  const commentRequired = action === "complete" && !!outcome && tasks.some((t) => t.outcomes?.find((o) => o.key === outcome)?.requireComment);
  const ready = action === "complete" ? !!outcome && (!commentRequired || !!text.trim()) : action === "forward" ? !!target?.id : !!action;
  const send = async () => {
    if (!action) return;
    setBusy(true);
    try {
      const result = await api.post<BulkResult>("/tasks/bulk", {
        action, taskIds: tasks.map((t) => t.id),
        outcome: action === "complete" ? outcome : undefined,
        comment: action === "complete" ? text.trim() || undefined : undefined,
        targetId: action === "forward" ? target?.id : undefined,
        targetType: action === "forward" ? target?.type : undefined,
        note: action !== "complete" ? text.trim() || undefined : undefined,
      });
      reset();
      onDone(action, result);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title={action ? `${BULK_LABEL[action]} · ${faNum(tasks.length)} کار` : ""} open={!!action} okText="ثبت" cancelText="انصراف" confirmLoading={busy}
      okButtonProps={{ disabled: !ready }} onOk={send} onCancel={() => { reset(); onClose(); }} destroyOnHidden>
      {action === "complete" && (outcomes.length === 0 ? (
        <Alert type="warning" showIcon title="کارهای انتخاب‌شده نتیجهٔ مشترکی ندارند؛ کارهای یک مرحله را با هم انتخاب کنید." />
      ) : (
        <>
          <div style={{ marginBottom: 6 }}>نتیجه</div>
          <Radio.Group value={outcome} onChange={(e) => setOutcome(e.target.value)} options={outcomes.map((o) => ({ value: o.key, label: o.label }))} />
          <div className="muted" style={{ fontSize: 12, marginTop: 8 }}>فرم هر کار با آنچه در آن ذخیره شده فرستاده می‌شود.</div>
        </>
      ))}
      {action === "forward" && (
        <>
          <div style={{ marginBottom: 6 }}>گیرنده</div>
          <PrincipalPicker types={["user", "group", "org_unit"]} value={target} onChange={setTarget} style={{ width: "100%" }} />
        </>
      )}
      {action === "paraf" && <div className="muted" style={{ fontSize: 12 }}>پاراف هر کار با نام شما، زمان و اثر دادهٔ همان پرونده ثبت می‌شود.</div>}
      {action && (action !== "complete" || outcomes.length > 0) && (
        <>
          <div style={{ marginTop: 12, marginBottom: 6 }}>
            {action === "complete" ? (commentRequired ? "توضیح (برای این نتیجه لازم است)" : "توضیح (اختیاری)") : action === "forward" ? "هامش (در سوابق هر پرونده می‌ماند)" : "یادداشت (اختیاری)"}
          </div>
          <Input.TextArea rows={3} value={text} onChange={(e) => setText(e.target.value)} />
        </>
      )}
    </Modal>
  );
}

/** What happened to each selected task. */
function BulkResults({ value, onClose }: { value: { action: BulkAction; result: BulkResult; tasks: TaskListItem[] } | null; onClose: () => void }) {
  const rows = (value?.result.results ?? []).map((r) => ({ ...r, task: value!.tasks.find((t) => t.id === r.taskId) }));
  return (
    <Modal title={value ? `نتیجهٔ ${BULK_LABEL[value.action]}` : ""} open={!!value} onCancel={onClose} footer={<Button onClick={onClose}>بستن</Button>} width={680} destroyOnHidden>
      {value && (
        <>
          <div style={{ marginBottom: 8 }}>
            <Tag color="success">{faNum(value.result.done)} انجام شد</Tag>
            {value.result.failed > 0 && <Tag color="error">{faNum(value.result.failed)} انجام نشد</Tag>}
          </div>
          <Table size="small" pagination={false} rowKey="taskId" dataSource={rows} columns={[
            {
              title: "کار", key: "t", render: (r: (typeof rows)[number]) => (
                <>{r.task?.name ?? "—"} · <CaseNumber value={r.task?.number} /></>
              ),
            },
            {
              title: "نتیجه", key: "r", render: (r: (typeof rows)[number]) => r.ok
                ? <Tag color="success">انجام شد</Tag>
                : <><Tag color="error">انجام نشد</Tag><span>{r.error}</span></>,
            },
          ]} />
        </>
      )}
    </Modal>
  );
}

/** Personal out-of-office delegations («جانشین»): my work goes to a colleague for a period. */
function DelegationsModal({ open, onClose }: { open: boolean; onClose: () => void }) {
  const qc = useQueryClient();
  const { token } = theme.useToken();
  const list = useQuery({ queryKey: ["delegations"], queryFn: () => api.get<any[]>("/kartable/delegations"), enabled: open });
  const startable = useQuery({ queryKey: ["processes", "startable"], queryFn: processApi.startable, enabled: open });
  const [to, setTo] = useState<Principal | null>(null);
  const [from, setFrom] = useState<string | null>(null);
  const [until, setUntil] = useState<string | null>(null);
  const [reason, setReason] = useState("");
  const [processes, setProcesses] = useState<string[]>([]);
  const add = async () => {
    if (!to?.id || !until) return message.warning("جانشین و تاریخ پایان را مشخص کنید.");
    try {
      await api.post("/kartable/delegations", {
        toUserId: to.id, validFrom: from ? new Date(from).toISOString() : new Date().toISOString(),
        validTo: until.length <= 10 ? tehranInstant(until, 23 * 60 + 59) : new Date(until).toISOString(), reason, processes: processes.length ? processes : undefined,
      });
      setTo(null); setUntil(null); setReason(""); setProcesses([]);
      qc.invalidateQueries({ queryKey: ["delegations"] });
      message.success("جانشین ثبت شد.");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Modal title="جانشین من" open={open} onCancel={onClose} footer={null} width={640} destroyOnHidden>
      <List
        size="small"
        dataSource={list.data ?? []}
        locale={{ emptyText: "جانشینی ثبت نشده است" }}
        renderItem={(d: any) => (
          <List.Item actions={d.active && d.fromUser !== undefined ? [
            <Button key="x" size="small" danger onClick={async () => { await api.del(`/kartable/delegations/${d.id}`); qc.invalidateQueries({ queryKey: ["delegations"] }); }}>لغو</Button>,
          ] : []}>
            <div>
              <div>{d.fromName} ← {d.toName} {d.active ? <Tag color="green">فعال</Tag> : d.revokedAt ? <Tag>لغوشده</Tag> : <Tag>غیرفعال</Tag>}</div>
              <div className="muted" style={{ fontSize: 12 }}>
                {formatJalali(d.validFrom, true)} تا {formatJalali(d.validTo, true)}{d.reason ? ` · ${d.reason}` : ""}{d.scope?.processes ? " · فقط فرایندهای انتخابی" : ""}
              </div>
            </div>
          </List.Item>
        )}
      />
      <div style={{ borderTop: `1px solid ${token.colorBorderSecondary}`, paddingTop: 12, marginTop: 8, display: "grid", gap: 8 }}>
        <PrincipalPicker types={["user"]} value={to} onChange={setTo} placeholder="جانشین" style={{ width: "100%" }} />
        <Space wrap>
          <span>از</span><div style={{ width: 160 }}><JalaliDateInput value={from} onChange={setFrom} withTime /></div>
          <span>تا</span><div style={{ width: 160 }}><JalaliDateInput value={until} onChange={setUntil} /></div>
        </Space>
        <Select mode="multiple" allowClear placeholder="همهٔ فرایندها (یا فقط این‌ها)" value={processes} onChange={setProcesses}
          options={(startable.data ?? []).map((p) => ({ value: p.key, label: p.name }))} />
        <Input placeholder="علت (مثلاً مرخصی)" value={reason} onChange={(e) => setReason(e.target.value)} />
        <Button type="primary" onClick={add}>ثبت جانشین</Button>
      </div>
    </Modal>
  );
}
