import { useMemo, useState } from "react";
import ReactECharts from "echarts-for-react";
import { Alert, Button, Card, Col, Empty, List, Progress, Row, Segmented, Select, Space, Spin, Table, Tabs, Tag, Tooltip, Typography, message } from "antd";
import { CheckCircleOutlined, CloseCircleOutlined, ExclamationCircleOutlined, MinusCircleOutlined, ThunderboltOutlined, WarningOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { Link, useSearchParams } from "react-router";
import { errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { QueryResult, ResultColumn, Row as DataRow } from "@/modules/reports/api";
import { faPagination, fmt, fmtWorkHours } from "@/modules/reports/format";
import { buildOption, STATUS } from "@/modules/reports/charts/options";
import { KpiTiles, ResultTable } from "@/modules/reports/charts/ReportChart";
import { analyticsApi, type CaseRef, type Mining, type TaskRisk } from "./api";
import { dfgOption, forecastOption, WARNING_INK } from "./charts";
import { InsightsList } from "./Insights";

const PERIODS = [
  { value: "last_30_days", label: "۳۰ روز اخیر" },
  { value: "last_90_days", label: "۹۰ روز اخیر" },
  { value: "this_year", label: "امسال" },
  { value: "last_12_months", label: "۱۲ ماه اخیر" },
  { value: "last_year", label: "پارسال" },
];

/** A small result object so analytics tables and charts reuse the report renderers. */
function result(columns: Partial<ResultColumn>[], rows: DataRow[], totals?: DataRow): QueryResult {
  return {
    dataset: "analytics", datasetLabel: "", noun: "", truncated: false, cached: false, elapsedMs: 0, warnings: [],
    columns: columns.map((c) => ({ masked: false, type: c.role === "measure" ? "number" : "text", ...c }) as ResultColumn),
    rows, totals,
  };
}

const RISK: Record<TaskRisk["level"], { color: string; icon: React.ReactNode }> = {
  breached: { color: STATUS.critical, icon: <CloseCircleOutlined /> },
  high: { color: STATUS.serious, icon: <ExclamationCircleOutlined /> },
  medium: { color: STATUS.warning, icon: <WarningOutlined /> },
  low: { color: STATUS.good, icon: <CheckCircleOutlined /> },
  none: { color: "default", icon: <MinusCircleOutlined /> },
};

export function RiskTag({ r }: { r: TaskRisk }) {
  const s = RISK[r.level];
  return <Tag icon={s.icon} color={s.color} style={r.level === "medium" ? { color: WARNING_INK } : undefined}>{r.levelLabel}</Tag>;
}

/** A case's link to its page: its number, else the start of its id. */
const CaseLink = ({ c }: { c: CaseRef }) => <Link to={`/instances/${c.id}`} className="ltr">{c.number ?? c.id.slice(0, 8)}</Link>;

/** The cases behind a figure (a path's latest, a step's slowest) as links to their pages, and how many more there are. */
export function CaseLinks({ title, cases, total }: { title: string; cases: CaseRef[]; total: number }) {
  if (!cases.length) return null;
  const more = total - cases.length;
  return (
    <Space size={6} wrap>
      <Typography.Text type="secondary">{title}:</Typography.Text>
      {cases.map((c) => <CaseLink key={c.id} c={c} />)}
      {more > 0 && <Typography.Text type="secondary">و {faNum(more)} پروندهٔ دیگر</Typography.Text>}
    </Space>
  );
}

function Summary({ m }: { m: Mining }) {
  const tiles = result(
    [
      { key: "m0", label: "پرونده‌ها", role: "measure", format: "integer" },
      { key: "m1", label: "میانهٔ زمان پرونده (تکمیل‌شده)", role: "measure", format: "hours" },
      { key: "m2", label: "انطباق با مدل", role: "measure", format: "percent" },
      { key: "m3", label: "پرونده‌های دارای دوباره‌کاری", role: "measure", format: "percent" },
    ],
    [],
    { m0: m.summary.cases, m1: m.summary.medianHours ?? null, m2: m.conformance?.available ? m.conformance.fitness : null, m3: m.rework.share },
  );
  return <KpiTiles result={tiles} />;
}

function MapTab({ m }: { m: Mining }) {
  const [mode, setMode] = useState<"frequency" | "performance">("frequency");
  const option = useMemo(() => dfgOption(m, mode), [m, mode]);
  if (!m.nodes.length) return <Empty description="رویدادی در این بازه ثبت نشده است" />;
  return (
    <>
      <Space style={{ marginBottom: 8 }} wrap>
        <Segmented value={mode} onChange={(v) => setMode(v as any)} options={[{ value: "frequency", label: "فراوانی" }, { value: "performance", label: "زمان" }]} />
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
          {mode === "frequency" ? "ضخامت و عدد هر پیکان: تعداد گذر بین دو گام." : "عدد هر پیکان: میانگین فاصلهٔ دو گام؛ رنگ تیره‌تر یعنی کندتر."} با چرخ موس بزرگ‌نمایی کنید.
        </Typography.Text>
      </Space>
      <ReactECharts option={option} style={{ height: 520 }} notMerge />
    </>
  );
}

function VariantsTab({ m }: { m: Mining }) {
  return (
    <Table
      size="small"
      rowKey="rank"
      dataSource={m.variants}
      pagination={false}
      // a path's cases: its latest, each to its page
      expandable={{
        rowExpandable: (v) => !!v.examples?.length,
        expandedRowRender: (v) => <CaseLinks title="آخرین پرونده‌های این مسیر" cases={v.examples ?? []} total={v.cases} />,
      }}
      columns={[
        { key: "rank", title: "#", width: 50, render: (_, v) => faNum(v.rank) },
        { key: "path", title: "مسیر", render: (_, v) => <Space size={2} wrap>{v.labels.map((l, i) => <span key={i} className="rpt-variant-step">{i > 0 && <span className="muted">←</span>}<Tag>{l}</Tag></span>)}</Space> },
        { key: "cases", title: "پرونده", width: 90, render: (_, v) => faNum(v.cases) },
        { key: "share", title: "سهم", width: 140, render: (_, v) => <Progress percent={Math.round(v.share * 100)} size="small" format={(p) => `${faNum(p ?? 0)}٪`} /> },
        { key: "time", title: "میانهٔ زمان", width: 120, render: (_, v) => fmt(v.medianHours, "hours") },
      ]}
    />
  );
}

function BottlenecksTab({ m }: { m: Mining }) {
  return (
    <Row gutter={[16, 16]}>
      <Col xs={24} lg={14}>
        <Card size="small" title="گلوگاه‌ها: زمان صرف‌شده در هر گام">
          <List
            dataSource={m.bottlenecks}
            locale={{ emptyText: <Empty description="داده‌ای نیست" /> }}
            renderItem={(b) => (
              <List.Item>
                <List.Item.Meta
                  title={<Space>{b.name}<Tag>{faNum(Math.round(b.timeShare * 100))}٪ زمان</Tag></Space>}
                  description={<>
                    <Progress percent={Math.round(b.timeShare * 100)} showInfo={false} size="small" />
                    <div>انتظار پیش از گام: {fmt(b.meanWaitHours, "hours")} · انجام: {fmt(b.meanProcessingHours, "hours")} · صدک ۹۰: {fmt(b.p90Hours, "hours")}</div>
                    <Typography.Text type="secondary" style={{ fontSize: 12 }}>{b.reason}</Typography.Text>
                    {!!b.slowest?.length && <div><CaseLinks title="کندترین پرونده‌ها در این گام" cases={b.slowest} total={b.slowest.length} /></div>}
                  </>}
                />
              </List.Item>
            )}
          />
        </Card>
      </Col>
      <Col xs={24} lg={10}>
        <Card size="small" title="دوباره‌کاری" style={{ marginBottom: 16 }}>
          <Typography.Paragraph>{faNum(m.rework.cases)} پرونده ({faNum(Math.round(m.rework.share * 100))}٪) دست‌کم یک گام را بیش از یک بار طی کرده‌اند.</Typography.Paragraph>
          <ResultTable result={result(
            [{ key: "d0", label: "گام", role: "dimension" }, { key: "m0", label: "پرونده", role: "measure", format: "integer" }, { key: "m1", label: "تکرار اضافه", role: "measure", format: "integer" }],
            m.rework.activities.map((a) => ({ d0: a.name, d0Label: a.name, m0: a.cases, m1: a.extra })))} />
        </Card>
        <Card size="small" title="واحدهای کندتر از میانگین در یک گام">
          <ResultTable result={result(
            [{ key: "d0", label: "گام", role: "dimension" }, { key: "d1", label: "واحد", role: "dimension" }, { key: "m0", label: "میانگین انجام", role: "measure", format: "hours" }, { key: "m1", label: "برابر میانگین", role: "measure", format: "decimal" }],
            m.slowUnits.map((s) => ({ d0: s.activityName, d0Label: s.activityName, d1: s.unitName, d1Label: s.unitName, m0: s.meanHours, m1: s.ratio })))} />
        </Card>
      </Col>
    </Row>
  );
}

function ConformanceTab({ m }: { m: Mining }) {
  const c = m.conformance;
  if (!c?.available) return <Alert type="info" showIcon title="مدل این فرایند جریان قابل خواندنی ندارد؛ انطباق محاسبه نشد." />;
  const name = (id: string) => (id === "__start__" ? "شروع" : id === "__end__" ? "پایان" : m.nodes.find((n) => n.id === id)?.name ?? id);
  const gauge = buildOption(result([{ key: "m0", label: "انطباق گذرها با مدل", role: "measure", format: "percent" }], [{ m0: c.fitness }], { m0: c.fitness }), "gauge");
  return (
    <Row gutter={[16, 16]}>
      <Col xs={24} md={8}>
        <Card size="small">
          {gauge && <ReactECharts option={gauge} style={{ height: 220 }} />}
          <Typography.Paragraph style={{ textAlign: "center" }}>{faNum(c.conformingCases)} از {faNum(c.cases)} پرونده کاملاً مطابق مدل</Typography.Paragraph>
        </Card>
      </Col>
      <Col xs={24} md={16}>
        <Card size="small" title="گذرهای خارج از مدل">
          <ResultTable result={result(
            [{ key: "d0", label: "از", role: "dimension" }, { key: "d1", label: "به", role: "dimension" }, { key: "m0", label: "دفعات", role: "measure", format: "integer" }, { key: "m1", label: "پرونده", role: "measure", format: "integer" }],
            c.deviations.map((d) => ({ d0: d.source, d0Label: name(d.source), d1: d.target, d1Label: name(d.target), m0: d.count, m1: d.cases })))} />
          {c.notInModel.length > 0 && <Typography.Paragraph type="warning">گام‌های اجراشده‌ای که در مدل نیستند: {c.notInModel.map(name).join("، ")}</Typography.Paragraph>}
          {c.neverExecuted.length > 0 && <Typography.Paragraph type="secondary">گام‌های مدل که در این بازه اجرا نشده‌اند: {c.neverExecuted.map(name).join("، ")}</Typography.Paragraph>}
        </Card>
      </Col>
    </Row>
  );
}

function HandoversTab({ m }: { m: Mining }) {
  const units = result(
    [{ key: "d0", label: "از واحد", role: "dimension" }, { key: "d1", label: "به واحد", role: "dimension" }, { key: "m0", label: "تحویل کار", role: "measure", format: "integer", agg: "sum" }],
    m.unitHandovers.map((h) => ({ d0: h.from, d0Label: h.fromName, d1: h.to, d1Label: h.toName, m0: h.count })));
  const sankey = units.rows.length ? buildOption(units, "sankey") : null;
  return (
    <Row gutter={[16, 16]}>
      <Col xs={24} lg={14}>
        <Card size="small" title="تحویل کار بین واحدها">{sankey ? <ReactECharts option={sankey} style={{ height: 380 }} /> : <Empty description="تحویلی بین واحدها نیست" />}</Card>
      </Col>
      <Col xs={24} lg={10}>
        <Card size="small" title="تحویل کار بین افراد">
          <ResultTable result={result(
            [{ key: "d0", label: "از", role: "dimension" }, { key: "d1", label: "به", role: "dimension" }, { key: "m0", label: "دفعات", role: "measure", format: "integer" }],
            m.peopleHandovers.map((h) => ({ d0: h.from, d0Label: h.fromName, d1: h.to, d1Label: h.toName, m0: h.count })))} pageSize={10} />
        </Card>
      </Col>
    </Row>
  );
}

function ForecastTab({ processId }: { processId: string }) {
  const [metric, setMetric] = useState("cases");
  const [grain, setGrain] = useState("day");
  const f = useQuery({ queryKey: ["forecast", processId, metric, grain], queryFn: () => analyticsApi.forecast(metric, grain, processId) });
  return (
    <>
      <Space wrap style={{ marginBottom: 8 }}>
        <Select value={metric} onChange={setMetric} style={{ minWidth: 190 }}
          options={[{ value: "cases", label: "پرونده‌های آغازشده" }, { value: "completed", label: "پرونده‌های پایان‌یافته" }, { value: "tasks", label: "کارهای ایجادشده" }, { value: "tasksCompleted", label: "کارهای انجام‌شده" }]} />
        <Segmented value={grain} onChange={(v) => setGrain(String(v))} options={[{ value: "day", label: "روزانه" }, { value: "month", label: "ماهانه" }]} />
      </Space>
      {f.isLoading ? <Spin /> : f.error ? <Alert type="error" title={errorMessage(f.error)} /> : f.data && (
        <>
          <Alert type="info" showIcon style={{ marginBottom: 8 }} title={f.data.summary}
            description={<span className="muted">مدل: {f.data.model} · خطای میانگین (RMSE): {faNum(Math.round(f.data.rmse * 100) / 100)}{f.data.mape != null && <> · خطای درصدی: {faNum(Math.round(f.data.mape * 100))}٪</>}</span>} />
          <ReactECharts option={forecastOption(f.data)} style={{ height: 380 }} notMerge />
        </>
      )}
    </>
  );
}

/** The open tasks of a process by SLA-breach risk: the case, the holder and a link to the task. */
export function RiskTab({ processId }: { processId: string }) {
  const q = useQuery({ queryKey: ["open-risks", processId], queryFn: () => analyticsApi.openRisks(processId) });
  const counts = (q.data ?? []).reduce<Record<string, number>>((a, r) => ({ ...a, [r.level]: (a[r.level] ?? 0) + 1 }), {});
  return (
    <>
      <Space wrap style={{ marginBottom: 8 }}>
        {(["breached", "high", "medium", "low"] as const).map((l) => counts[l] ? <RiskTag key={l} r={{ level: l, levelLabel: `${({ breached: "نقض‌شده", high: "ریسک زیاد", medium: "ریسک متوسط", low: "ریسک کم" })[l]}: ${faNum(counts[l])}` } as TaskRisk} /> : null)}
      </Space>
      <Table
        size="small"
        rowKey="taskId"
        loading={q.isLoading}
        dataSource={q.data ?? []}
        locale={{ emptyText: <Empty description="کار باز ندارد" /> }}
        pagination={faPagination(20)}
        columns={[
          { key: "step", title: "مرحله", render: (_, r) => <Link to={`/tasks/${r.taskId}`}>{r.step}</Link> },
          { key: "case", title: "پرونده", render: (_, r) => <Link to={`/instances/${r.instanceId}`}><bdi className="ltr">{r.number ?? "—"}</bdi></Link> },
          { key: "holder", title: "انجام‌دهنده", render: (_, r) => r.holderName ?? <span className="muted">صف گروهی</span> },
          { key: "level", title: "وضعیت", render: (_, r) => <RiskTag r={r} /> },
          { key: "risk", title: "احتمال نقض", render: (_, r) => (r.risk == null ? "—" : `${faNum(Math.round(r.risk * 100))}٪`) },
          { key: "elapsed", title: "گذشته (زمان کاری)", render: (_, r) => fmtWorkHours(r.elapsedHours) },
          { key: "budget", title: "مهلت (زمان کاری)", render: (_, r) => fmtWorkHours(r.budgetHours) },
          { key: "due", title: "موعد", render: (_, r) => (r.dueAt ? formatJalali(r.dueAt, true) : "—") },
          { key: "finish", title: "پایان محتمل", render: (_, r) => (r.expectedFinish ? formatJalali(r.expectedFinish, true) : "—") },
          { key: "basis", title: "مبنا", render: (_, r) => <Tooltip title={r.samples != null ? `${faNum(r.samples)} کار انجام‌شدهٔ قبلی` : undefined}>{({ step: "سابقهٔ همین مرحله", process: "سابقهٔ فرایند", heuristic: "نسبت زمان", overdue: "گذشته از موعد", none: "—", history: "سابقه" } as Record<string, string>)[r.basis] ?? r.basis}</Tooltip> },
        ]}
      />
    </>
  );
}

function WorkloadTab({ processId }: { processId: string }) {
  const q = useQuery({ queryKey: ["workload", processId], queryFn: () => analyticsApi.workload(processId) });
  if (q.isLoading) return <Spin />;
  if (q.error || !q.data) return <Alert type="error" title={errorMessage(q.error)} />;
  const w = q.data;
  const people = result(
    [{ key: "d0", label: "همکار", role: "dimension" }, { key: "m0", label: "کار باز", role: "measure", format: "integer", agg: "count" }, { key: "m1", label: "از موعد گذشته", role: "measure", format: "integer", agg: "count" }],
    w.people.filter((p) => p.open > 0).slice(0, 20).map((p) => ({ d0: p.assigneeId, d0Label: p.name ?? "—", m0: p.open, m1: p.overdue })));
  const bars = people.rows.length ? buildOption(people, "hbar") : null;
  return (
    <>
      {w.balance.imbalanced && <Alert type="warning" showIcon style={{ marginBottom: 12 }} title={`توزیع نامتوازن: بیشترین کار باز یک نفر ${faNum(w.balance.max)} و میانه ${faNum(w.balance.median)} است.`} />}
      <Row gutter={[16, 16]}>
        <Col xs={24} lg={12}><Card size="small" title="کار باز و دارای تأخیر هر همکار">{bars ? <ReactECharts option={bars} style={{ height: Math.max(220, people.rows.length * 34) }} /> : <Empty description="کار بازی نیست" />}</Card></Col>
        <Col xs={24} lg={12}>
          <Card size="small" title="همکاران">
            <ResultTable pageSize={10} result={result(
              [{ key: "d0", label: "همکار", role: "dimension" }, { key: "d1", label: "واحد", role: "dimension" }, { key: "m0", label: "باز", role: "measure", format: "integer" },
               { key: "m1", label: "انجام در ۳۰ روز", role: "measure", format: "integer" }, { key: "m2", label: "میانهٔ انجام", role: "measure", format: "hours" }],
              w.people.map((p) => ({ d0: p.assigneeId, d0Label: p.name, d1: p.unitId, d1Label: p.unitName ?? "—", m0: p.open, m1: p.completed30, m2: p.medianHours30 })))} />
          </Card>
        </Col>
        {w.queues.length > 0 && (
          <Col xs={24}>
            <Card size="small" title="صف‌های برداشته‌نشده (گروه‌ها و واحدها)">
              <ResultTable result={result([{ key: "d0", label: "صف", role: "dimension" }, { key: "m0", label: "کار باز", role: "measure", format: "integer" }],
                w.queues.map((x) => ({ d0: x.id, d0Label: `${x.kind === "group" ? "گروه" : "واحد"} ${x.name}`, m0: x.open })))} />
            </Card>
          </Col>
        )}
      </Row>
    </>
  );
}

function AnomaliesTab({ processId }: { processId: string }) {
  const q = useQuery({ queryKey: ["anomalies", processId], queryFn: () => analyticsApi.anomalies(processId, 30) });
  return (
    <List
      loading={q.isLoading}
      dataSource={q.data ?? []}
      locale={{ emptyText: <Empty description="در ۳۰ روز اخیر روز غیرعادی‌ای دیده نشد" /> }}
      renderItem={(a) => (
        <List.Item>
          <List.Item.Meta
            title={<Space><Tag icon={a.severity === "critical" ? <ExclamationCircleOutlined /> : <WarningOutlined />} color={a.severity === "critical" ? STATUS.critical : STATUS.warning}
              style={a.severity === "warning" ? { color: WARNING_INK } : undefined}>{a.severity === "critical" ? "بحرانی" : "هشدار"}</Tag>{a.metricLabel} · {a.dayLabel}</Space>}
            description={a.text}
          />
        </List.Item>
      )}
    />
  );
}

export function ProcessAnalysis() {
  const { me } = useAuth();
  const [params, setParams] = useSearchParams();
  const processes = useQuery({ queryKey: ["analytics-processes"], queryFn: analyticsApi.processes });
  const processId = params.get("process") ?? processes.data?.[0]?.id;
  const [period, setPeriod] = useState("last_90_days");
  const mining = useQuery({ queryKey: ["mining", processId, period], queryFn: () => analyticsApi.mining(processId!, period), enabled: !!processId });

  const header = (
    <PageHeader
      title="تحلیل فرایند"
      extra={
        <Space wrap className="no-print">
          <Select style={{ minWidth: 220 }} placeholder="فرایند" value={processId} showSearch optionFilterProp="label"
            options={(processes.data ?? []).map((p) => ({ value: p.id, label: p.name }))} onChange={(v) => setParams({ process: v })} />
          <Select style={{ minWidth: 140 }} value={period} options={PERIODS} onChange={setPeriod} />
        </Space>
      }
      actions={me.user.isSystemAdmin && (
        <Button className="no-print" icon={<ThunderboltOutlined />} onClick={async () => {
          try { await analyticsApi.runInsights(); message.success("محاسبهٔ بینش‌ها در صف قرار گرفت."); } catch (e) { message.error(errorMessage(e)); }
        }}>محاسبهٔ بینش‌ها</Button>
      )}
    />
  );
  if (processes.isLoading) return <div className="page">{header}<Spin /></div>;
  if (!processes.data?.length) return <div className="page">{header}<Empty description="فرایندی نیست که اجازهٔ نظارت بر پرونده‌هایش را داشته باشید." /></div>;
  const m = mining.data;
  return (
    <div className="page">
      {header}
      {mining.error && <Alert type="error" title={errorMessage(mining.error)} />}
      <Spin spinning={mining.isFetching}>
        {m && (
          <>
            <Summary m={m} />
            <Typography.Paragraph type="secondary" style={{ fontSize: 12, margin: "8px 0 12px" }}>
              {m.period.label} · {faNum(m.summary.events)} رویداد{m.versions > 1 ? ` · ${faNum(m.versions)} نسخهٔ مدل` : ""}{m.truncated ? " · فقط بخشی از رویدادها خوانده شد" : ""}
            </Typography.Paragraph>
            <Tabs
              destroyOnHidden
              items={[
                { key: "map", label: "نقشهٔ فرایند", children: <MapTab m={m} /> },
                { key: "variants", label: "مسیرها", children: <VariantsTab m={m} /> },
                { key: "bottlenecks", label: "گلوگاه‌ها", children: <BottlenecksTab m={m} /> },
                { key: "conformance", label: "انطباق با مدل", children: <ConformanceTab m={m} /> },
                { key: "handovers", label: "تحویل کار", children: <HandoversTab m={m} /> },
                { key: "forecast", label: "پیش‌بینی", children: <ForecastTab processId={processId!} /> },
                { key: "risk", label: "ریسک موعد", children: <RiskTab processId={processId!} /> },
                { key: "workload", label: "بار کاری", children: <WorkloadTab processId={processId!} /> },
                { key: "anomalies", label: "ناهنجاری‌ها", children: <AnomaliesTab processId={processId!} /> },
                { key: "insights", label: "بینش‌ها", children: <InsightsList processId={processId} /> },
              ]}
            />
          </>
        )}
      </Spin>
    </div>
  );
}
