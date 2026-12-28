import { useMemo, useState } from "react";
import { Alert, Card, Col, Empty, Row, Segmented, Space, Spin, Table, Typography } from "antd";
import ReactECharts from "echarts-for-react";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { faDigits, faNum } from "@/lib/persian";
import { PRIORITY_LABELS, STATUS_LABELS, featureLabel, msText } from "../labels";
import type { AiPriority, UsageDay, UsageResponse } from "../types";

// Chart colours: the reference palette's first two categorical slots (validated for colour-vision deficiency) and
// the fixed status palette for outcomes; text stays in ink colours, the tables below are the text view.
const INK = "#191919";
const INK_2 = "#666666";
const GRID = "#e7e7e7";
const AXIS = "#c2c2c2";
const SERIES_IN = "#257de0";
const SERIES_OUT = "#f47230";
const STATUS_OK = "#0aac23";
const STATUS_ERROR = "#dc3c3d";
const STATUS_REJECTED = "#fbb315";
const NEUTRAL = "#9c9c9c";

const shortDay = (d: string) => faDigits(d.slice(5).replace("-", "/"));

function barOption(days: UsageDay[], series: { name: string; color: string; value: (d: UsageDay) => number }[], unit: string) {
  return {
    textStyle: { fontFamily: "Vazirmatn, Tahoma, sans-serif", color: INK },
    grid: { top: 44, right: 56, left: 16, bottom: 28, containLabel: false },
    legend: { top: 0, right: 0, itemWidth: 12, itemHeight: 12, textStyle: { color: INK_2 }, data: series.map((s) => s.name) },
    tooltip: {
      trigger: "axis",
      axisPointer: { type: "shadow", shadowStyle: { color: "rgba(0,0,0,0.04)" } },
      textStyle: { fontFamily: "Vazirmatn, Tahoma, sans-serif" },
      formatter: (items: any[]) =>
        `<div dir="rtl" style="text-align:right"><b>${faDigits(days[items[0].dataIndex].day.replace(/-/g, "/"))}</b>` +
        items.map((i) => `<div>${i.marker} ${i.seriesName}: ${faNum(i.value)} ${unit}</div>`).join("") +
        "</div>",
    },
    xAxis: {
      type: "category",
      inverse: true, // right-to-left: the oldest day on the right
      data: days.map((d) => shortDay(d.day)),
      axisLine: { lineStyle: { color: AXIS } },
      axisTick: { show: false },
      axisLabel: { color: INK_2, hideOverlap: true },
    },
    yAxis: {
      type: "value",
      position: "right",
      splitLine: { lineStyle: { color: GRID } },
      axisLabel: { color: INK_2, formatter: (v: number) => faNum(v >= 10_000 ? Math.round(v / 1000) : v) + (v >= 10_000 ? " هزار" : "") },
    },
    series: series.map((s, i) => ({
      name: s.name,
      type: "bar",
      stack: "total",
      barMaxWidth: 28,
      data: days.map(s.value),
      itemStyle: {
        color: s.color,
        borderColor: "#ffffff",
        borderWidth: 1, // 2px surface gap between stacked segments
        borderRadius: i === series.length - 1 ? [4, 4, 0, 0] : 0,
      },
      emphasis: { focus: "series" },
    })),
  };
}

export function UsageTab() {
  const [days, setDays] = useState(30);
  const usage = useQuery({ queryKey: ["ai-usage", days], queryFn: () => api.get<UsageResponse>("/ai/admin/usage", { days }) });
  const tokens = useMemo(
    () =>
      usage.data &&
      barOption(usage.data.perDay, [
        { name: "توکن ورودی", color: SERIES_IN, value: (d) => d.tokensIn },
        { name: "توکن خروجی", color: SERIES_OUT, value: (d) => d.tokensOut },
      ], "توکن"),
    [usage.data],
  );
  const calls = useMemo(
    () =>
      usage.data &&
      barOption(usage.data.perDay, [
        { name: STATUS_LABELS.ok, color: STATUS_OK, value: (d) => d.ok },
        { name: "خطا یا پایان مهلت", color: STATUS_ERROR, value: (d) => d.errors },
        { name: STATUS_LABELS.rejected, color: STATUS_REJECTED, value: (d) => d.rejected },
        { name: STATUS_LABELS.cancelled, color: NEUTRAL, value: (d) => d.cancelled },
      ], "درخواست"),
    [usage.data],
  );

  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      <Segmented
        value={days}
        onChange={(v) => setDays(Number(v))}
        options={[
          { value: 7, label: "۷ روز" },
          { value: 30, label: "۳۰ روز" },
          { value: 90, label: "۹۰ روز" },
        ]}
      />
      {usage.isLoading && <Spin />}
      {usage.error && <Alert type="error" showIcon title={errorMessage(usage.error)} />}
      {usage.data && usage.data.perDay.length === 0 && <Empty description="در این بازه درخواستی ثبت نشده است." />}
      {usage.data && usage.data.perDay.length > 0 && (
        <>
          <Row gutter={[16, 16]}>
            <Col xs={24} xl={12}>
              <Card size="small" title="توکن مصرفی روزانه">
                <ReactECharts option={tokens!} style={{ height: 280 }} notMerge />
              </Card>
            </Col>
            <Col xs={24} xl={12}>
              <Card size="small" title="درخواست‌های روزانه بر حسب نتیجه">
                <ReactECharts option={calls!} style={{ height: 280 }} notMerge />
              </Card>
            </Col>
          </Row>
          <Card size="small" title="روزها">
            <Table<UsageDay>
              size="small"
              rowKey="day"
              pagination={{ pageSize: 10, hideOnSinglePage: true }}
              dataSource={[...usage.data.perDay].reverse()}
              columns={[
                { title: "روز", render: (_, d) => faDigits(d.day.replace(/-/g, "/")) },
                { title: "درخواست", render: (_, d) => faNum(d.calls) },
                { title: "موفق", render: (_, d) => faNum(d.ok) },
                { title: "خطا", render: (_, d) => faNum(d.errors) },
                { title: "ردشده", render: (_, d) => faNum(d.rejected) },
                { title: "توکن ورودی", render: (_, d) => faNum(d.tokensIn) },
                { title: "توکن خروجی", render: (_, d) => faNum(d.tokensOut) },
                { title: "انتظار در صف (میانگین / ۹۵٪)", render: (_, d) => `${msText(d.avgQueueMs)} / ${msText(d.p95QueueMs)}` },
                { title: "زمان پاسخ", render: (_, d) => msText(d.avgDurationMs) },
              ]}
            />
          </Card>
          <Row gutter={[16, 16]}>
            <Col xs={24} xl={12}>
              <Card size="small" title="بر حسب قابلیت">
                <Table
                  size="small"
                  rowKey="feature"
                  pagination={false}
                  dataSource={usage.data.byFeature}
                  columns={[
                    { title: "قابلیت", dataIndex: "feature", render: (v) => featureLabel(v) },
                    { title: "درخواست", dataIndex: "calls", render: (v) => faNum(v) },
                    { title: "موفق", dataIndex: "ok", render: (v) => faNum(v) },
                    { title: "ردشده", dataIndex: "rejected", render: (v) => faNum(v) },
                    { title: "توکن", render: (_, r: any) => faNum(r.tokensIn + r.tokensOut) },
                    { title: "زمان پاسخ", dataIndex: "avgDurationMs", render: (v) => msText(v) },
                  ]}
                />
              </Card>
            </Col>
            <Col xs={24} xl={12}>
              <Card size="small" title="بیشترین مصرف کاربران">
                <Table
                  size="small"
                  rowKey={(r: any) => r.userId ?? "system"}
                  pagination={false}
                  dataSource={usage.data.byUser}
                  columns={[
                    { title: "کاربر", dataIndex: "name" },
                    { title: "درخواست", dataIndex: "calls", render: (v) => faNum(v) },
                    { title: "توکن", dataIndex: "tokens", render: (v) => faNum(v) },
                  ]}
                />
              </Card>
            </Col>
            <Col xs={24} xl={12}>
              <Card size="small" title="بر حسب مدل">
                <Table
                  size="small"
                  rowKey={(r: any) => r.provider + r.model}
                  pagination={false}
                  dataSource={usage.data.byModel}
                  columns={[
                    { title: "سرویس", dataIndex: "provider" },
                    { title: "مدل", dataIndex: "model", render: (v) => <span className="ltr">{v}</span> },
                    { title: "درخواست", dataIndex: "calls", render: (v) => faNum(v) },
                    { title: "توکن", render: (_, r: any) => faNum(r.tokensIn + r.tokensOut) },
                    { title: "زمان تا نخستین توکن", dataIndex: "avgFirstTokenMs", render: (v) => (v ? msText(v) : "—") },
                  ]}
                />
              </Card>
            </Col>
            <Col xs={24} xl={12}>
              <Card size="small" title="انتظار در صف بر حسب اولویت">
                <Table
                  size="small"
                  rowKey="priority"
                  pagination={false}
                  dataSource={usage.data.byPriority}
                  columns={[
                    { title: "اولویت", dataIndex: "priority", render: (v) => PRIORITY_LABELS[v as AiPriority] ?? v },
                    { title: "درخواست", dataIndex: "calls", render: (v) => faNum(v) },
                    { title: "میانگین", dataIndex: "avgQueueMs", render: (v) => msText(v) },
                    { title: "۹۵٪", dataIndex: "p95QueueMs", render: (v) => msText(v) },
                  ]}
                />
                <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8, marginBottom: 0 }}>
                  {usage.data.byStatus.map((s) => `${STATUS_LABELS[s.status] ?? s.status}: ${faNum(s.calls)}`).join(" · ")}
                </Typography.Paragraph>
              </Card>
            </Col>
          </Row>
        </>
      )}
    </Space>
  );
}
