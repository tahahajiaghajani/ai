// «کارتابل»: folders (current, group queues, follow-up, done, drafts, CC) with counts and live refresh.
import { useMemo, useState } from "react";
import { useNavigate, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Badge, Button, Col, Dropdown, Empty, Input, List, Menu, Modal, Row, Select, Space, Switch, Table, Tag, Tooltip, message } from "antd";
import { InboxOutlined, PlayCircleOutlined, TeamOutlined, UserSwitchOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { faNum } from "@/lib/persian";
import { formatJalali, tehranInstant } from "@/lib/jalali";
import { processApi, useKartable, useKartableCounts, useKartableLive, type TaskListItem } from "./api";
import { CaseNumber, DateText, OutcomeTag, SlaTag, StatusTag, TASK_KIND } from "./shared";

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
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const folder = params.get("folder") ?? "current";
  const queue = params.get("queue") ?? undefined;
  const [q, setQ] = useState("");
  const [overdue, setOverdue] = useState(params.get("overdue") === "1");
  const [state, setState] = useState("open");
  const [page, setPage] = useState(1);
  const [delegOpen, setDelegOpen] = useState(false);
  useKartableLive();
  const counts = useKartableCounts();
  const list = useKartable(folder, { queue, q: q || undefined, overdue: overdue || undefined, state: folder === "followup" ? state : undefined, page, pageSize: 20 });
  const c = counts.data?.counts;
  const go = (f: string, qu?: string) => {
    setPage(1);
    setParams(qu ? { folder: f, queue: qu } : { folder: f });
  };

  const menuItems = useMemo(() => FOLDERS.map((f) => {
    const n = f.key === "current" ? c?.current : f.key === "group" ? c?.group : f.key === "followup" ? c?.followup : f.key === "drafts" ? c?.drafts : f.key === "cc" ? c?.cc : undefined;
    const label = (
      <span style={{ display: "flex", justifyContent: "space-between", gap: 8 }}>
        {f.label}
        {!!n && <Badge count={faNum(n)} style={{ backgroundColor: f.key === "cc" ? "#722ed1" : "#1677ff" }} />}
      </span>
    );
    if (f.key === "group" && (counts.data?.queues.length ?? 0) > 0)
      return {
        key: f.key, label, children: counts.data!.queues.map((qq) => ({
          key: `group|${qq.key}`, label: <span style={{ display: "flex", justifyContent: "space-between" }}>{qq.name}<Badge count={faNum(qq.count)} /></span>,
        })),
      };
    return { key: f.key, label };
  }), [c, counts.data]);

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
    { title: "آغازگر", dataIndex: "initiatorName", key: "init" },
    folder === "done"
      ? { title: "انجام", key: "done", render: (t: TaskListItem) => <><DateText value={t.completedAt} /> <OutcomeTag outcome={t.outcome} label={t.outcomeLabel} /></> }
      : { title: "مهلت", key: "due", render: (t: TaskListItem) => <SlaTag status={t.slaStatus} dueAt={t.dueAt} /> },
    { title: "رسیدن", key: "created", render: (t: TaskListItem) => <DateText value={t.createdAt} /> },
  ];

  const followColumns = [
    { title: "شماره", key: "n", render: (r: any) => <a onClick={() => nav(`/instances/${r.instanceId}`)}><CaseNumber value={r.number} /></a> },
    { title: "پرونده", key: "t", render: (r: any) => <><div>{r.processName}</div><div className="muted" style={{ fontSize: 12 }}>{r.title}</div></> },
    { title: "مرحلهٔ جاری", key: "s", render: (r: any) => r.currentSteps ? <>{r.currentSteps}<div className="muted" style={{ fontSize: 12 }}>{r.currentAssignees}</div></> : <span className="muted">{r.endReason ?? "—"}</span> },
    { title: "وضعیت", key: "st", render: (r: any) => <><StatusTag status={r.status} /><SlaTag status={r.slaStatus} dueAt={r.status === "active" ? r.dueAt : null} /></> },
    { title: "آغاز", key: "a", render: (r: any) => <DateText value={r.startedAt} /> },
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
    { title: "از", dataIndex: "fromName", key: "f" },
    { title: "هامش", dataIndex: "note", key: "n" },
    { title: "پرونده", key: "c", render: (r: any) => <>{r.processName} · <CaseNumber value={r.number} /></> },
    { title: "زمان", key: "z", render: (r: any) => <DateText value={r.createdAt} /> },
  ];

  const columns: any[] = folder === "followup" ? followColumns : folder === "drafts" ? draftColumns : folder === "cc" ? ccColumns : taskColumns;
  return (
    <div className="page">
      <PageHeader
        title="کارتابل"
        subtitle={c ? <>کارهای جاری: {faNum(c.current)}{c.overdue ? <> · <span style={{ color: "#cf1322" }}>گذشته از مهلت: {faNum(c.overdue)}</span></> : null}{counts.data?.delegations ? <> · کار جانشینی برای {faNum(counts.data.delegations)} نفر</> : null}</> : undefined}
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
            {(folder === "current" || folder === "group") && <Space><Switch size="small" checked={overdue} onChange={setOverdue} /> فقط گذشته از مهلت</Space>}
            {folder === "followup" && (
              <Select value={state} onChange={setState} style={{ width: 160 }} options={[{ value: "open", label: "در جریان" }, { value: "closed", label: "بسته‌شده" }, { value: "all", label: "همه" }]} />
            )}
          </Space>
          <Table
            size="middle"
            rowKey={(r: any) => r.id ?? r.instanceId}
            loading={list.isLoading}
            dataSource={list.data?.items ?? []}
            columns={columns}
            locale={{ emptyText: <Empty image={<InboxOutlined style={{ fontSize: 48, color: "#ccc" }} />} description={folder === "current" ? "کاری در کارتابل شما نیست" : "موردی نیست"} /> }}
            rowClassName={(r: any) => (r.slaStatus === "breached" && (folder === "current" || folder === "group") ? "raval-task-row-overdue" : !r.claimedAt && folder === "current" && !r.claimable ? "raval-task-row-unseen" : "")}
            onRow={(r: any) => ({ onDoubleClick: () => r.id && folder !== "drafts" && folder !== "cc" && folder !== "followup" && nav(`/tasks/${r.id}`) })}
            pagination={{ current: page, pageSize: 20, total: list.data?.total ?? 0, onChange: setPage, showTotal: (t) => `${faNum(t)} مورد`, hideOnSinglePage: true }}
          />
        </Col>
      </Row>
      <DelegationsModal open={delegOpen} onClose={() => setDelegOpen(false)} />
    </div>
  );
}

/** Personal out-of-office delegations («جانشین»): my work goes to a colleague for a period. */
function DelegationsModal({ open, onClose }: { open: boolean; onClose: () => void }) {
  const qc = useQueryClient();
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
      <div style={{ borderTop: "1px solid #f0f0f0", paddingTop: 12, marginTop: 8, display: "grid", gap: 8 }}>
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
