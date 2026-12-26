import { useEffect, useRef, useState } from "react";
import { Card, Col, Descriptions, Progress, Row, Space, Table, Tag, Tooltip, Typography, theme } from "antd";
import ReactECharts from "echarts-for-react";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { tehranOffset } from "@/lib/jalali";
import { faDigits, faNum } from "@/lib/persian";
import { CAPABILITY_LABELS, stateColor, stateLabel } from "@/modules/ai/labels";
import type { AiCapability } from "@/modules/ai/types";
import { ErrorAlert, HARDWARE_TIERS, LANES } from "../shared";

const PRESSURE: Record<string, { label: string; color: string }> = {
  normal: { label: "عادی", color: "green" },
  high: { label: "زیاد (کارهای پس‌زمینه متوقف)", color: "orange" },
  critical: { label: "بحرانی (فقط کارهای تعاملی)", color: "red" },
};

interface Sample { t: number; cpu: number; mem: number }

/** Live CPU, memory, pressure, queue lanes and AI status (polled every 3 seconds). */
export default function ResourcesPage() {
  const { token } = theme.useToken();
  const q = useQuery({ queryKey: ["admin-resources"], queryFn: () => api.get<any>("/admin/resources"), refetchInterval: 3000 });
  const [history, setHistory] = useState<Sample[]>([]);
  const last = useRef<string>("");
  useEffect(() => {
    const s = q.data?.snapshot;
    if (!s || s.at === last.current) return;
    last.current = s.at;
    setHistory((h) => [...h.slice(-119), { t: Date.parse(s.at), cpu: s.cpuPercent, mem: s.memoryLoadPercent }]);
  }, [q.data]);
  const d = q.data;
  const s = d?.snapshot;
  const pressure = String(s?.pressure ?? "normal").toLowerCase();
  const option = {
    grid: { left: 40, right: 16, top: 24, bottom: 24 },
    tooltip: { trigger: "axis" },
    legend: { data: ["پردازنده", "حافظه"], top: 0 },
    xAxis: { type: "time", axisLabel: { formatter: (v: number) => faDigits(new Date(v + tehranOffset(v) * 60_000).toISOString().slice(11, 19)) } },
    yAxis: { type: "value", min: 0, max: 100, axisLabel: { formatter: (v: number) => `${faDigits(v)}٪` } },
    series: [
      { name: "پردازنده", type: "line", showSymbol: false, smooth: true, data: history.map((h) => [h.t, h.cpu]) },
      { name: "حافظه", type: "line", showSymbol: false, smooth: true, data: history.map((h) => [h.t, h.mem]) },
    ],
  };
  return (
    <div className="page">
      <PageHeader title="پایش منابع" />
      <ErrorAlert error={q.error} />
      {s && (
        <>
          <Row gutter={[16, 16]}>
            <Col xs={24} md={8}>
              <Card size="small" title="پردازنده">
                <Space align="center" size="large">
                  <Progress type="dashboard" percent={Math.round(s.cpuPercent)} format={(p) => `${faNum(p ?? 0)}٪`} />
                  <span className="muted">میانگین ۳۰ ثانیه: {faNum(d.cpuAverage, 1)}٪</span>
                </Space>
              </Card>
            </Col>
            <Col xs={24} md={8}>
              <Card size="small" title="حافظه">
                <Space align="center" size="large">
                  <Progress type="dashboard" percent={Math.round(s.memoryLoadPercent)} format={(p) => `${faNum(p ?? 0)}٪`}
                    status={pressure === "critical" ? "exception" : undefined} strokeColor={pressure === "high" ? token.colorWarning : undefined} />
                  <div>
                    <div>آزاد: {faNum(s.availableRamMb)} از {faNum(s.totalRamMb)} مگابایت</div>
                    <div className="muted">روال: {faNum(s.processWorkingSetMb)} مگابایت (GC {faNum(s.gcHeapMb)})</div>
                  </div>
                </Space>
              </Card>
            </Col>
            <Col xs={24} md={8}>
              <Card size="small" title="وضعیت">
                <Descriptions size="small" column={1} items={[
                  { key: "p", label: "فشار منابع", children: <Tag color={PRESSURE[pressure]?.color}>{PRESSURE[pressure]?.label ?? pressure}</Tag> },
                  { key: "o", label: "ساعت کم‌باری", children: s.offPeak ? <Tag color="blue">بله</Tag> : "خیر" },
                  { key: "r", label: "درخواست‌های در جریان", children: faNum(s.activeRequests) },
                  { key: "t", label: "رده سخت‌افزار", children: HARDWARE_TIERS[d.profile?.tier] ?? d.profile?.tier },
                ]} />
              </Card>
            </Col>
          </Row>
          <Card size="small" title="روند چند دقیقهٔ اخیر" style={{ marginTop: 16 }}>
            <ReactECharts option={option} style={{ height: 240 }} notMerge={false} lazyUpdate />
          </Card>
          <Row gutter={[16, 16]} style={{ marginTop: 16 }}>
            <Col xs={24} lg={14}>
              <Card size="small" title="خط‌های صف">
                <Table size="small" rowKey="lane" dataSource={d.lanes} pagination={false} columns={[
                  { title: "خط", dataIndex: "lane", render: (l) => LANES[l] ?? l },
                  { title: "اجرا", render: (_, l: any) => `${faNum(l.running)}/${faNum(l.concurrency)}` },
                  { title: "وضعیت", render: (_, l: any) => <>{l.paused && <Tag color="orange">متوقف</Tag>}{l.throttled && <Tag color="red">کندشده</Tag>}{!l.paused && !l.throttled && <Tag color="green">فعال</Tag>}</> },
                  { title: "انجام / ناموفق", render: (_, l: any) => `${faNum(l.completed)} / ${faNum(l.failed)}` },
                  { title: "میانگین", render: (_, l: any) => `${faNum(l.avgMs)} ms` },
                ]} />
              </Card>
            </Col>
            <Col xs={24} lg={10}>
              <Card size="small" title="هوش مصنوعی">
                <Typography.Paragraph>
                  {d.ai?.enabled ? <Tag color="green">فعال</Tag> : <Tag>غیرفعال</Tag>} در صف: {faNum(d.ai?.queued ?? 0)} · در حال اجرا: {faNum(d.ai?.running ?? 0)}
                </Typography.Paragraph>
                <Table size="small" rowKey="capability" dataSource={d.ai?.capabilities ?? []} pagination={false} columns={[
                  { title: "قابلیت", dataIndex: "capability", render: (v: AiCapability) => CAPABILITY_LABELS[v] ?? v },
                  { title: "مدل", dataIndex: "model", render: (v) => v ? <span className="ltr">{v}</span> : "—" },
                  {
                    title: "وضعیت",
                    render: (_, c: any) => (
                      <Tooltip title={c.message}>
                        <Tag color={stateColor(c.state)}>{stateLabel(c.state)}</Tag>
                      </Tooltip>
                    ),
                  },
                ]} />
                <Descriptions size="small" column={1} style={{ marginTop: 8 }} items={[
                  { key: "slots", label: "اسلات‌ها", children: faNum(d.profile?.aiSlots ?? 0) },
                  { key: "ctx", label: "context هر اسلات", children: faNum(d.profile?.aiContext ?? 0) },
                  { key: "threads", label: "رشته‌ها", children: faNum(d.profile?.aiThreads ?? 0) },
                ]} />
              </Card>
            </Col>
          </Row>
          <Card size="small" title="سخت‌افزار" style={{ marginTop: 16 }}>
            <Descriptions size="small" column={{ xs: 1, md: 3 }} items={[
              { key: "os", label: "سیستم‌عامل", children: <span className="ltr">{d.hardware?.os}</span> },
              { key: "cores", label: "هسته‌ها", children: `${faNum(d.hardware?.physicalCores)} فیزیکی / ${faNum(d.hardware?.logicalCores)} منطقی` },
              { key: "ram", label: "حافظه", children: `${faNum(Math.round((d.hardware?.totalRamMb ?? 0) / 1024))} گیگابایت` },
              { key: "avx", label: "AVX2 / AVX-512", children: `${d.hardware?.avx2 ? "دارد" : "ندارد"} / ${d.hardware?.avx512 ? "دارد" : "ندارد"}` },
              { key: "gpu", label: "پردازندهٔ گرافیکی", children: (d.hardware?.gpus ?? []).map((g: any) => (g.totalMb > 0 ? `${g.name} (${faNum(g.totalMb)} MB)` : g.name)).join("، ") || "—" },
              { key: "kind", label: "نوع دستگاه", children: d.hardware?.kind ? `${d.hardware.kind.laptop ? "لپ‌تاپ" : "سرور یا رایانهٔ رومیزی"}: ${d.hardware.kind.persian}` : "—" },
              { key: "disk", label: "فضای آزاد داده‌ها", children: `${faNum(Math.round((d.hardware?.dataDiskFreeMb ?? 0) / 1024))} گیگابایت` },
            ]} />
          </Card>
        </>
      )}
    </div>
  );
}
