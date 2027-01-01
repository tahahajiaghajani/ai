import { useState } from "react";
import { Alert, Button, Card, Col, Descriptions, Form, Input, InputNumber, Modal, Popconfirm, Row, Select, Space, Spin, Table, Tabs, Tag, Tooltip, Typography, message } from "antd";
import { DeleteOutlined, PauseCircleOutlined, PlayCircleOutlined, RedoOutlined, ReloadOutlined } from "@ant-design/icons";
import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api, type Paged } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { ErrorAlert, JOB_STATUS, JsonView, LANES, Ltr, SettingsForm, TimeInput, When, run, timeRule, useRefresh } from "../shared";

export default function QueuePage() {
  const [params, setParams] = useSearchParams();
  return (
    <div className="page">
      <PageHeader title="صف کارها" />
      <Tabs activeKey={params.get("tab") ?? "lanes"} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={[
        { key: "lanes", label: "خطوط و آمار", children: <Lanes /> },
        { key: "jobs", label: "کارها", children: <Jobs initialStatus={params.get("status") ?? ""} /> },
        { key: "dead", label: "کارهای ناموفق", children: <DeadLetters /> },
        { key: "settings", label: "تنظیمات صف", children: <QueueSettingsForm /> },
      ]} />
    </div>
  );
}

function Lanes() {
  const q = useQuery({ queryKey: ["queue-stats"], queryFn: () => api.get<any>("/admin/queue/stats"), refetchInterval: 5000 });
  const refresh = useRefresh();
  const counts = (lane: string, status: string) => ((q.data?.counts ?? []) as any[]).find((c) => c.lane === lane && c.status === status);
  const hour = (lane: string) => ((q.data?.lastHour ?? []) as any[]).find((h) => h.lane === lane);
  return (
    <>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="lane" loading={q.isLoading} dataSource={q.data?.lanes ?? []} pagination={false}
        columns={[
          { title: "خط", render: (_, l: any) => <>{LANES[l.lane] ?? l.lane}<div className="muted ltr" style={{ fontSize: 12 }}>{l.lane}</div></> },
          {
            title: "وضعیت",
            render: (_, l: any) => (
              <Space size={4}>
                {l.paused ? <Tag color="orange">متوقف</Tag> : <Tag color="green">فعال</Tag>}
                {l.throttled && <Tooltip title="به دلیل فشار حافظه موقتاً کار نمی‌گیرد"><Tag color="red">کندشده</Tag></Tooltip>}
              </Space>
            ),
          },
          { title: "در حال اجرا", render: (_, l: any) => `${faNum(l.running)} از ${faNum(l.concurrency)}` },
          { title: "در صف", render: (_, l: any) => <>{faNum(counts(l.lane, "queued")?.count ?? 0)}{counts(l.lane, "queued")?.oldestDueSeconds > 60 && <span className="muted"> (قدیمی‌ترین {faNum(Math.round(counts(l.lane, "queued").oldestDueSeconds / 60))} دقیقه)</span>}</> },
          { title: "ناموفق", render: (_, l: any) => faNum((counts(l.lane, "failed")?.count ?? 0) + (counts(l.lane, "dead")?.count ?? 0)) },
          { title: "یک ساعت اخیر", render: (_, l: any) => { const h = hour(l.lane); return h ? `${faNum(h.done)} انجام، ${faNum(h.failed)} ناموفق، میانگین ${faNum(h.avgMs ?? 0)} ms` : "—"; } },
          {
            title: "",
            width: 110,
            render: (_, l: any) => l.paused ? (
              <Button size="small" icon={<PlayCircleOutlined />} onClick={() => run(() => api.post(`/admin/queue/lanes/${l.lane}/resume`), "خط از سر گرفته شد.", () => refresh("queue-stats", "settings"))}>ادامه</Button>
            ) : (
              <Popconfirm title="این خط متوقف شود؟ کارهای در حال اجرا تمام می‌شوند ولی کار تازه گرفته نمی‌شود." onConfirm={() => run(() => api.post(`/admin/queue/lanes/${l.lane}/pause`), "خط متوقف شد.", () => refresh("queue-stats", "settings"))}>
                <Button size="small" icon={<PauseCircleOutlined />}>توقف</Button>
              </Popconfirm>
            ),
          },
        ]} />
      <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
        خط‌ها جدا از هم کار می‌کنند تا کار سنگین هوش مصنوعی یا نمایه‌سازی موتور فرایند را کند نکند. کارهای انبوه (اولویت منفی) فقط بیرون از ساعت اوج یا هنگام بیکاری سرور اجرا می‌شوند.
      </Typography.Paragraph>
    </>
  );
}

function Jobs({ initialStatus }: { initialStatus: string }) {
  const [lane, setLane] = useState("");
  const [status, setStatus] = useState(initialStatus);
  const [kind, setKind] = useState("");
  const [page, setPage] = useState(1);
  const [shown, setShown] = useState<string | null>(null);
  // the rows shown stay until those of another filter or page arrive (no «nothing here» in between)
  const q = useQuery({ queryKey: ["queue-jobs", lane, status, kind, page], queryFn: () => api.get<Paged<any>>("/admin/queue/jobs", { lane, status, kind, page, pageSize: 50 }), refetchInterval: 10_000, placeholderData: keepPreviousData });
  const refresh = useRefresh();
  return (
    <>
      <JobDetails id={shown} onClose={() => setShown(null)} />
      <Space wrap style={{ marginBottom: 12 }}>
        <Select value={lane} onChange={(v) => { setLane(v); setPage(1); }} style={{ width: 170 }} options={[{ value: "", label: "همهٔ خط‌ها" }, ...Object.entries(LANES).map(([value, label]) => ({ value, label }))]} />
        <Select value={status} onChange={(v) => { setStatus(v); setPage(1); }} style={{ width: 190 }} options={[{ value: "", label: "همهٔ وضعیت‌ها" }, ...Object.entries(JOB_STATUS).map(([value, s]) => ({ value, label: s.label }))]} />
        <Input.Search allowClear placeholder="نوع کار (مثل notify.deliver)" className="ltr" style={{ width: 240 }} onSearch={(v) => { setKind(v.trim()); setPage(1); }} />
        <Button icon={<ReloadOutlined />} onClick={() => q.refetch()} />
      </Space>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="id" loading={q.isLoading || q.isPlaceholderData} dataSource={q.data?.items ?? []}
        pagination={{ current: page, pageSize: 50, total: q.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        expandable={{
          expandedRowRender: (j: any) => (
            <>
              {j.lastError && <Alert type="error" title={j.lastError} style={{ marginBottom: 8 }} />}
              {j.progress && <JsonView value={j.progress} />}
              <Space style={{ marginTop: 8 }}>
                <Button size="small" onClick={() => setShown(j.id)}>داده‌های کار</Button>
                <Typography.Text type="secondary" className="ltr">{j.id}</Typography.Text>
              </Space>
            </>
          ),
        }}
        columns={[
          { title: "نوع", dataIndex: "kind", render: (v) => <Ltr>{v}</Ltr> },
          { title: "خط", dataIndex: "lane", render: (v) => LANES[v] ?? v },
          { title: "وضعیت", dataIndex: "status", render: (s) => <Tag color={JOB_STATUS[s]?.color}>{JOB_STATUS[s]?.label ?? s}</Tag> },
          { title: "اولویت", dataIndex: "priority", render: (v) => faNum(v) },
          { title: "تلاش", render: (_, j: any) => `${faNum(j.attempts)}/${faNum(j.maxAttempts)}` },
          { title: "ساخت", render: (_, j: any) => <When value={j.createdAt} /> },
          { title: "زمان اجرا", render: (_, j: any) => <When value={j.status === "queued" ? j.runAt : j.status === "running" ? j.runStartedAt ?? j.startedAt : j.finishedAt ?? j.startedAt} /> },
          {
            title: "",
            width: 110,
            render: (_, j: any) => ["failed", "dead", "cancelled"].includes(j.status) ? (
              <Button size="small" onClick={() => run(() => api.post(`/admin/queue/jobs/${j.id}/retry`), "دوباره در صف قرار گرفت.", () => refresh("queue-jobs", "queue-stats"))}>اجرای دوباره</Button>
            ) : j.status === "queued" || j.status === "running" ? (
              <Popconfirm title="این کار لغو شود؟" onConfirm={() => run(() => api.post(`/admin/queue/jobs/${j.id}/cancel`), "لغو شد.", () => refresh("queue-jobs", "queue-stats"))}>
                <Button size="small" danger>لغو</Button>
              </Popconfirm>
            ) : null,
          },
        ]} />
    </>
  );
}

/** A group of the dead-letter view (server: DeadLetterService): one error signature of one kind in one lane and status. */
type DeadGroup = { lane: string; kind: string; status: string; error: string; count: number; firstAt?: string; lastAt?: string; sampleError?: string };
type DeadView = { failed: number; dead: number; groups: DeadGroup[] };
type DeadFilter = { lane?: string; kind?: string; status?: string; error?: string };

const groupFilter = (g: DeadGroup): DeadFilter => ({ lane: g.lane, kind: g.kind, status: g.status, error: g.error });

/** Failed jobs (a clear error) and dead ones (out of attempts), grouped by kind and error, run again or discarded together. */
function DeadLetters() {
  const [lane, setLane] = useState("");
  const [status, setStatus] = useState("");
  const [kind, setKind] = useState("");
  const [shown, setShown] = useState<string | null>(null);
  const q = useQuery({
    queryKey: ["queue-dead", lane, status, kind],
    queryFn: () => api.get<DeadView>("/admin/queue/dead-letters", { lane, status, kind }),
    refetchInterval: 15_000,
    placeholderData: keepPreviousData,
  });
  const refresh = useRefresh();
  const total = (q.data?.failed ?? 0) + (q.data?.dead ?? 0);
  // while another filter's view loads the groups before it stay on screen, but «all of this list» waits for its own count
  const whole = total > 0 && !q.isPlaceholderData;
  // a blank filter is left out: the server reads it as «any»
  const shownFilter: DeadFilter = { lane: lane || undefined, kind: kind || undefined, status: status || undefined };
  const after = () => refresh("queue-dead", "queue-jobs", "queue-stats");

  const retry = async (filter: DeadFilter) => {
    const r = await run(() => api.post<{ matched: number; retried: number; skipped: number }>("/admin/queue/dead-letters/retry", filter), undefined, after);
    if (r) message.success(`${faNum(r.retried)} کار دوباره در صف قرار گرفت.` + (r.skipped > 0 ? ` ${faNum(r.skipped)} کار اجرا نشد چون همان کار هم‌اکنون در صف است.` : ""));
  };
  const discard = async (filter: DeadFilter) => {
    const r = await run(() => api.post<{ discarded: number }>("/admin/queue/dead-letters/discard", filter), undefined, after);
    if (r) message.success(`${faNum(r.discarded)} کار کنار گذاشته شد.`);
  };
  const discardNote = "این کارها «لغو شد» می‌شوند و پس از دورهٔ نگهداری کارهای پایان‌یافته پاک می‌شوند؛ تا آن زمان از زبانهٔ «کارها» دوباره اجرا می‌شوند.";

  return (
    <>
      <JobDetails id={shown} onClose={() => setShown(null)} />
      <Space wrap style={{ marginBottom: 12 }}>
        <Select value={lane} onChange={setLane} style={{ width: 170 }} options={[{ value: "", label: "همهٔ خط‌ها" }, ...Object.entries(LANES).map(([value, label]) => ({ value, label }))]} />
        <Select value={status} onChange={setStatus} style={{ width: 210 }} options={[
          { value: "", label: "ناموفق و متوقف" },
          { value: "failed", label: JOB_STATUS.failed.label },
          { value: "dead", label: JOB_STATUS.dead.label },
        ]} />
        <Input.Search allowClear placeholder="نوع کار (مثل notify.deliver)" className="ltr" style={{ width: 240 }} onSearch={(v) => setKind(v.trim())} />
        <Button icon={<ReloadOutlined />} onClick={() => q.refetch()} />
        {whole && (
          <>
            <Popconfirm title={`همهٔ ${faNum(total)} کار این فهرست دوباره اجرا شوند؟`} onConfirm={() => retry(shownFilter)}>
              <Button icon={<RedoOutlined />}>اجرای دوبارهٔ همه</Button>
            </Popconfirm>
            <Popconfirm title={`همهٔ ${faNum(total)} کار این فهرست کنار گذاشته شوند؟`} description={discardNote} okButtonProps={{ danger: true }} onConfirm={() => discard(shownFilter)}>
              <Button danger icon={<DeleteOutlined />}>کنار گذاشتن همه</Button>
            </Popconfirm>
          </>
        )}
      </Space>
      <ErrorAlert error={q.error} />
      {q.data && (
        <Typography.Paragraph type="secondary">
          {faNum(q.data.failed)} کار ناموفق و {faNum(q.data.dead)} کار متوقف پس از تلاش‌ها
        </Typography.Paragraph>
      )}
      <Table size="small" loading={q.isLoading || q.isPlaceholderData} dataSource={q.data?.groups ?? []} pagination={{ pageSize: 20, hideOnSinglePage: true }}
        rowKey={(g) => [g.lane, g.kind, g.status, g.error].join("\n")}
        locale={{ emptyText: "کار ناموفقی نیست." }}
        expandable={{ expandedRowRender: (g) => <GroupJobs group={g} onShow={setShown} /> }}
        columns={[
          { title: "نوع کار", render: (_, g) => <><Ltr>{g.kind}</Ltr><div className="muted" style={{ fontSize: 12 }}>{LANES[g.lane] ?? g.lane}</div></> },
          { title: "وضعیت", dataIndex: "status", render: (s) => <Tag color={JOB_STATUS[s]?.color}>{JOB_STATUS[s]?.label ?? s}</Tag> },
          {
            title: "خطا",
            render: (_, g) => (
              <Tooltip title={g.sampleError}>
                <Typography.Text style={{ maxWidth: 420 }} ellipsis>{g.sampleError ?? g.error}</Typography.Text>
              </Tooltip>
            ),
          },
          { title: "تعداد", dataIndex: "count", render: (n) => faNum(n) },
          { title: "آخرین بار", render: (_, g) => <When value={g.lastAt} /> },
          {
            title: "",
            width: 210,
            render: (_, g) => (
              <Space size={4}>
                <Popconfirm title={`${faNum(g.count)} کار این گروه دوباره اجرا شوند؟`} onConfirm={() => retry(groupFilter(g))}>
                  <Button size="small">اجرای دوباره</Button>
                </Popconfirm>
                <Popconfirm title={`${faNum(g.count)} کار این گروه کنار گذاشته شوند؟`} description={discardNote} okButtonProps={{ danger: true }} onConfirm={() => discard(groupFilter(g))}>
                  <Button size="small" danger>کنار گذاشتن</Button>
                </Popconfirm>
              </Space>
            ),
          },
        ]} />
    </>
  );
}

/** The jobs of one group, newest failure first. */
function GroupJobs({ group, onShow }: { group: DeadGroup; onShow: (id: string) => void }) {
  const [page, setPage] = useState(1);
  const q = useQuery({
    queryKey: ["queue-dead", "jobs", group.lane, group.kind, group.status, group.error, page],
    queryFn: () => api.get<Paged<any>>("/admin/queue/dead-letters/jobs", { ...groupFilter(group), page, pageSize: 10 }),
    placeholderData: keepPreviousData,
  });
  return (
    <>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="id" loading={q.isLoading || q.isPlaceholderData} dataSource={q.data?.items ?? []}
        pagination={{ current: page, pageSize: 10, total: q.data?.total ?? 0, onChange: setPage, showSizeChanger: false, hideOnSinglePage: true }}
        columns={[
          { title: "خطا", dataIndex: "lastError", render: (v) => <Typography.Text style={{ maxWidth: 420 }} ellipsis={{ tooltip: v }}>{v}</Typography.Text> },
          { title: "تلاش", render: (_, j: any) => `${faNum(j.attempts)}/${faNum(j.maxAttempts)}` },
          { title: "ساخت", render: (_, j: any) => <When value={j.createdAt} /> },
          { title: "پایان", render: (_, j: any) => <When value={j.finishedAt} /> },
          { title: "", width: 90, render: (_, j: any) => <Button size="small" onClick={() => onShow(j.id)}>داده‌ها</Button> },
        ]} />
    </>
  );
}

/** One job with its data (payload, result, progress); the server hides the secrets in them. */
function JobDetails({ id, onClose }: { id: string | null; onClose: () => void }) {
  const q = useQuery({ queryKey: ["queue-job", id], queryFn: () => api.get<any>(`/admin/queue/jobs/${id}`), enabled: !!id });
  const j = q.data;
  return (
    <Modal open={!!id} onCancel={onClose} footer={null} width={760} title="داده‌های کار" destroyOnHidden>
      <ErrorAlert error={q.error} />
      {q.isLoading && <Spin />}
      {j && (
        <>
          <Descriptions size="small" column={2} style={{ marginBottom: 12 }} items={[
            { key: "kind", label: "نوع", children: <Ltr>{j.kind}</Ltr> },
            { key: "lane", label: "خط", children: LANES[j.lane] ?? j.lane },
            { key: "status", label: "وضعیت", children: <Tag color={JOB_STATUS[j.status]?.color}>{JOB_STATUS[j.status]?.label ?? j.status}</Tag> },
            { key: "attempts", label: "تلاش", children: `${faNum(j.attempts)}/${faNum(j.maxAttempts)}` },
            { key: "created", label: "ساخت", children: <When value={j.createdAt} /> },
            { key: "finished", label: "پایان", children: <When value={j.finishedAt} /> },
            { key: "id", label: "شناسه", span: 2, children: <Ltr>{j.id}</Ltr> },
          ]} />
          {j.lastError && <Alert type="error" title={j.lastError} style={{ marginBottom: 12 }} />}
          <Typography.Title level={5}>ورودی کار</Typography.Title>
          <JsonView value={j.payload ?? {}} />
          {j.result != null && <><Typography.Title level={5} style={{ marginTop: 12 }}>نتیجه</Typography.Title><JsonView value={j.result} /></>}
          {j.progress != null && <><Typography.Title level={5} style={{ marginTop: 12 }}>پیشرفت</Typography.Title><JsonView value={j.progress} /></>}
          <Typography.Paragraph type="secondary" style={{ marginTop: 12, marginBottom: 0 }}>
            مقدار داده‌های کسب‌وکار، گذرواژه‌ها و کلیدها پوشانده شده‌اند؛ نام فیلدها و شناسه‌ها دیده می‌شوند.
          </Typography.Paragraph>
        </>
      )}
    </Modal>
  );
}

/** Where a kind's time limit comes from (server: JobLimits.For). */
const LIMIT_SOURCE: Record<string, string> = {
  kind: "تنظیم همین نوع", handler: "پیش‌فرض همین نوع", lane: "تنظیم خط", default: "پیش‌فرض خط", edition: "سقف نسخهٔ وب",
};
const MAX_LIMIT_MINUTES = 7 * 24 * 60;

type Limits = {
  /** The caps of work people ask for (uploads, AI requests, automation runs): in force, and the hardware profile's. */
  backlog?: { perOwner: number; perLane: number; defaultPerOwner: number; defaultPerLane: number };
  lanes: { lane: string; defaultMinutes: number; minutes?: number | null }[];
  kinds: { kind: string; lane: string; handlerMinutes?: number | null; minutes: number; source: string }[];
  /** The longest run there is whatever the others say: the web edition's, whose work runs inside requests. */
  longestMinutes?: number | null;
};

function QueueSettingsForm() {
  const qc = useQueryClient();
  const refresh = useRefresh();
  const limits = useQuery({ queryKey: ["queue-limits"], queryFn: () => api.get<Limits>("/admin/queue/limits") });
  const lane = (name: string) => limits.data?.lanes.find((l) => l.lane === name);
  return (
    <SettingsForm section="queue" title="ظرفیت خط‌ها و ساعت کم‌باری"
      onSaved={() => refresh("queue-limits")}
      transformIn={(v) => ({
        ...v,
        laneConcurrency: Object.fromEntries(Object.keys(LANES).map((l) => [l, v.laneConcurrency?.[l] ?? null])),
        // 0 is «from the hardware»: an empty box showing the profile's cap
        maxQueuedPerOwner: v.maxQueuedPerOwner || null,
        maxQueuedPerLane: v.maxQueuedPerLane || null,
      })}
      transformOut={(v) => {
        // limits of kinds the form does not list (a module no longer installed) stay as stored; a cleared box removes its own
        const timeLimitMinutes: Record<string, number> = { ...(qc.getQueryData<any>(["settings", "queue"])?.timeLimitMinutes ?? {}) };
        for (const [key, n] of Object.entries(v.timeLimitMinutes ?? {})) {
          if (typeof n === "number" && n > 0) timeLimitMinutes[key] = n;
          else delete timeLimitMinutes[key];
        }
        return {
          ...v,
          laneConcurrency: Object.fromEntries(Object.entries(v.laneConcurrency ?? {}).filter(([, n]) => typeof n === "number" && (n as number) > 0)),
          timeLimitMinutes,
          maxQueuedPerOwner: v.maxQueuedPerOwner || 0,
          maxQueuedPerLane: v.maxQueuedPerLane || 0,
        };
      }}>
      <Card size="small" type="inner" title="کارگر هم‌زمان هر خط (خالی = از روی سخت‌افزار)" style={{ marginBottom: 16 }}>
        <Row gutter={12}>
          {Object.entries(LANES).map(([l, label]) => (
            <Col key={l} xs={12} md={8}><Form.Item name={["laneConcurrency", l]} label={label}><InputNumber min={1} max={64} /></Form.Item></Col>
          ))}
        </Row>
      </Card>
      <Card size="small" type="inner" title="سقف کارهای در صف (خالی = از روی سخت‌افزار)" style={{ marginBottom: 16 }}>
        <Typography.Paragraph type="secondary">
          بارگذاری سند، درخواست هوش مصنوعی و اجرای خودکارسازی تا این سقف‌ها در صف می‌روند؛ پس از آن به کاربر گفته می‌شود کی دوباره تلاش کند و اجرای
          خودکارسازی در نوبت می‌ماند. کارهای انبوه (مثل نمایه‌سازی دوبارهٔ کتابخانه) جدا شمرده می‌شوند و کاری که هنوز وقتش نرسیده شمرده نمی‌شود. کارهای خود
          سامانه هیچ‌گاه رد نمی‌شوند.
        </Typography.Paragraph>
        <Space wrap>
          <Form.Item name="maxQueuedPerOwner" label="هر نفر در هر خط">
            <InputNumber min={10} max={1_000_000} placeholder={faNum(limits.data?.backlog?.defaultPerOwner)} />
          </Form.Item>
          <Form.Item name="maxQueuedPerLane" label="هر خط">
            <InputNumber min={10} max={1_000_000} placeholder={faNum(limits.data?.backlog?.defaultPerLane)} />
          </Form.Item>
        </Space>
      </Card>
      <Card size="small" type="inner" title="مهلت اجرای هر کار به دقیقه (خالی = پیش‌فرض)" style={{ marginBottom: 16 }}>
        <ErrorAlert error={limits.error} />
        <Typography.Paragraph type="secondary">
          کاری که از مهلت خود بگذرد متوقف می‌شود و تا پایان تلاش‌هایش دوباره اجرا می‌شود. مهلت یک نوع کار بر مهلت خط آن مقدم است.
          {limits.data?.longestMinutes ? ` در نسخهٔ وب هیچ اجرایی بیش از ${faNum(limits.data.longestMinutes)} دقیقه نیست، هرچه اینجا نوشته شود.` : ""}
        </Typography.Paragraph>
        <Row gutter={12}>
          {Object.entries(LANES).map(([l, label]) => (
            <Col key={l} xs={12} md={8}>
              <Form.Item name={["timeLimitMinutes", l]} label={label}>
                <InputNumber min={1} max={MAX_LIMIT_MINUTES} placeholder={faNum(lane(l)?.defaultMinutes)} />
              </Form.Item>
            </Col>
          ))}
        </Row>
        <Table size="small" rowKey="kind" loading={limits.isLoading} dataSource={limits.data?.kinds ?? []} pagination={{ pageSize: 10, hideOnSinglePage: true }}
          columns={[
            { title: "نوع کار", dataIndex: "kind", render: (v) => <Ltr>{v}</Ltr> },
            { title: "خط", dataIndex: "lane", render: (v) => LANES[v] ?? v },
            { title: "مهلت کنونی", render: (_, k) => <>{faNum(k.minutes)} دقیقه <Tag>{LIMIT_SOURCE[k.source] ?? k.source}</Tag></> },
            {
              title: "مهلت ویژه",
              width: 140,
              render: (_, k) => (
                <Form.Item name={["timeLimitMinutes", k.kind]} noStyle>
                  {/* without a limit of its own: its handler's, else its lane's */}
                  <InputNumber min={1} max={MAX_LIMIT_MINUTES} aria-label={`مهلت ${k.kind}`}
                    placeholder={faNum(k.handlerMinutes ?? lane(k.lane)?.minutes ?? lane(k.lane)?.defaultMinutes ?? k.minutes)} />
                </Form.Item>
              ),
            },
          ]} />
      </Card>
      <Space wrap>
        <Form.Item name="offPeakStart" label="آغاز ساعت کم‌باری" rules={[timeRule]}><TimeInput /></Form.Item>
        <Form.Item name="offPeakEnd" label="پایان ساعت کم‌باری" rules={[timeRule]}><TimeInput /></Form.Item>
        <Form.Item name="idleCpuPercent" label="بیکار دانستن سرور زیر (٪ پردازنده)"><InputNumber min={5} max={95} /></Form.Item>
      </Space>
    </SettingsForm>
  );
}
