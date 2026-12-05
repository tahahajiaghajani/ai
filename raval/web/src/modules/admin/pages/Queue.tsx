import { useState } from "react";
import { Alert, Button, Card, Col, Form, Input, InputNumber, Popconfirm, Row, Select, Space, Table, Tabs, Tag, Tooltip, Typography } from "antd";
import { PauseCircleOutlined, PlayCircleOutlined, ReloadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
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
  const q = useQuery({ queryKey: ["queue-jobs", lane, status, kind, page], queryFn: () => api.get<Paged<any>>("/admin/queue/jobs", { lane, status, kind, page, pageSize: 50 }), refetchInterval: 10_000 });
  const refresh = useRefresh();
  return (
    <>
      <Space wrap style={{ marginBottom: 12 }}>
        <Select value={lane} onChange={(v) => { setLane(v); setPage(1); }} style={{ width: 170 }} options={[{ value: "", label: "همهٔ خط‌ها" }, ...Object.entries(LANES).map(([value, label]) => ({ value, label }))]} />
        <Select value={status} onChange={(v) => { setStatus(v); setPage(1); }} style={{ width: 190 }} options={[{ value: "", label: "همهٔ وضعیت‌ها" }, ...Object.entries(JOB_STATUS).map(([value, s]) => ({ value, label: s.label }))]} />
        <Input.Search allowClear placeholder="نوع کار (مثل notify.deliver)" className="ltr" style={{ width: 240 }} onSearch={(v) => { setKind(v.trim()); setPage(1); }} />
        <Button icon={<ReloadOutlined />} onClick={() => q.refetch()} />
      </Space>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="id" loading={q.isLoading} dataSource={q.data?.items ?? []}
        pagination={{ current: page, pageSize: 50, total: q.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        expandable={{ expandedRowRender: (j: any) => <>{j.lastError && <Alert type="error" title={j.lastError} style={{ marginBottom: 8 }} />}{j.progress && <JsonView value={j.progress} />}<Typography.Text type="secondary" className="ltr">{j.id}</Typography.Text></> }}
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

/** Where a kind's time limit comes from (server: JobLimits.For). */
const LIMIT_SOURCE: Record<string, string> = { kind: "تنظیم همین نوع", handler: "پیش‌فرض همین نوع", lane: "تنظیم خط", default: "پیش‌فرض خط" };
const MAX_LIMIT_MINUTES = 7 * 24 * 60;

type Limits = {
  lanes: { lane: string; defaultMinutes: number; minutes?: number | null }[];
  kinds: { kind: string; lane: string; handlerMinutes?: number | null; minutes: number; source: string }[];
};

function QueueSettingsForm() {
  const qc = useQueryClient();
  const refresh = useRefresh();
  const limits = useQuery({ queryKey: ["queue-limits"], queryFn: () => api.get<Limits>("/admin/queue/limits") });
  const lane = (name: string) => limits.data?.lanes.find((l) => l.lane === name);
  return (
    <SettingsForm section="queue" title="ظرفیت خط‌ها و ساعت کم‌باری"
      onSaved={() => refresh("queue-limits")}
      transformIn={(v) => ({ ...v, laneConcurrency: Object.fromEntries(Object.keys(LANES).map((l) => [l, v.laneConcurrency?.[l] ?? null])) })}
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
        };
      }}>
      <Card size="small" type="inner" title="کارگر هم‌زمان هر خط (خالی = از روی سخت‌افزار)" style={{ marginBottom: 16 }}>
        <Row gutter={12}>
          {Object.entries(LANES).map(([l, label]) => (
            <Col key={l} xs={12} md={8}><Form.Item name={["laneConcurrency", l]} label={label}><InputNumber min={1} max={64} /></Form.Item></Col>
          ))}
        </Row>
      </Card>
      <Card size="small" type="inner" title="مهلت اجرای هر کار به دقیقه (خالی = پیش‌فرض)" style={{ marginBottom: 16 }}>
        <ErrorAlert error={limits.error} />
        <Typography.Paragraph type="secondary">
          کاری که از مهلت خود بگذرد متوقف می‌شود و تا پایان تلاش‌هایش دوباره اجرا می‌شود. مهلت یک نوع کار بر مهلت خط آن مقدم است.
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
