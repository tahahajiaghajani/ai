import { useState } from "react";
import { Alert, Button, Select, Space, Table, Typography } from "antd";
import { ReloadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { errorMessage } from "@/app/api";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { automationApi, type RuleSummary, type RunItem } from "./api";
import { RUN_STATUS, durationLabel, triggerLabel } from "./model";
import { ActionLogView, RunStatusTag } from "./parts";

/** The day after a Jalali-picked "yyyy-mm-dd" (the «to» filter includes its whole day). */
const nextDay = (d: string) => {
  const x = new Date(d + "T00:00:00");
  x.setDate(x.getDate() + 1);
  return `${x.getFullYear()}-${String(x.getMonth() + 1).padStart(2, "0")}-${String(x.getDate()).padStart(2, "0")}`;
};

/** «گزارش اجرا»: runs of the workspace's rules about records the person may read, with filters. */
export function RunLog({ workspaceId, rules, ruleId: initialRule }: { workspaceId: string; rules: RuleSummary[]; ruleId?: string }) {
  const [ruleId, setRuleId] = useState<string | undefined>(initialRule);
  const [status, setStatus] = useState<string>();
  const [from, setFrom] = useState<string | null>(null);
  const [to, setTo] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const pageSize = 30;
  const runs = useQuery({
    queryKey: ["automation-runs", workspaceId, ruleId, status, from, to, page],
    // days picked in the browser (Tehran) are sent as instants: from the start of «from» to the end of «to»
    queryFn: () => automationApi.runs({
      workspaceId, ruleId, status, page, pageSize,
      from: from ? new Date(from + "T00:00:00").toISOString() : undefined,
      to: to ? new Date(nextDay(to) + "T00:00:00").toISOString() : undefined,
    }),
  });
  const reset = () => setPage(1);
  return (
    <Space direction="vertical" style={{ width: "100%" }}>
      <Space wrap>
        <Select allowClear style={{ minWidth: 220 }} placeholder="همهٔ قاعده‌ها" value={ruleId} onChange={(v) => { setRuleId(v); reset(); }}
          options={rules.filter((r) => r.permissions.viewRuns).map((r) => ({ value: r.id, label: r.name }))} />
        <Select allowClear style={{ width: 150 }} placeholder="همهٔ نتیجه‌ها" value={status} onChange={(v) => { setStatus(v); reset(); }}
          options={(["ok", "failed", "skipped", "queued", "running"] as const).map((s) => ({ value: s, label: RUN_STATUS[s].label }))} />
        <div style={{ width: 150 }}><JalaliDateInput value={from} onChange={(v) => { setFrom(v); reset(); }} placeholder="از تاریخ" /></div>
        <div style={{ width: 150 }}><JalaliDateInput value={to} onChange={(v) => { setTo(v); reset(); }} placeholder="تا تاریخ" /></div>
        <Button icon={<ReloadOutlined />} onClick={() => runs.refetch()}>تازه‌سازی</Button>
      </Space>
      {runs.error && <Alert type="error" showIcon message={errorMessage(runs.error)} />}
      <Table<RunItem>
        size="small"
        rowKey="id"
        loading={runs.isLoading}
        dataSource={runs.data?.items ?? []}
        pagination={{ current: page, pageSize, total: runs.data?.total ?? 0, onChange: setPage, showTotal: (t) => `${faNum(t)} اجرا`, showSizeChanger: false }}
        expandable={{
          expandedRowRender: (r) => (
            <Space direction="vertical" style={{ width: "100%" }}>
              {r.error && <Alert type={r.status === "failed" ? "error" : "warning"} showIcon message={r.error} />}
              <ActionLogView actions={r.actions ?? []} />
              <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                عمق زنجیره: {faNum(r.depth)}{r.durationMs !== null && r.durationMs !== undefined ? ` · مدت: ${durationLabel(r.durationMs)}` : ""}
              </Typography.Text>
            </Space>
          ),
        }}
        columns={[
          { title: "زمان", width: 150, render: (_, r) => formatJalali(r.createdAt, true) },
          { title: "قاعده", render: (_, r) => r.ruleName },
          {
            title: "رکورد",
            render: (_, r) => r.recordDeleted ? <span className="muted">{r.recordNumber ?? "—"} (حذف‌شده)</span>
              : <Link to={`/forms/${r.formId}/records/${r.recordId}`}>{[r.recordNumber, r.recordTitle].filter(Boolean).join(" — ") || "رکورد"}</Link>,
          },
          { title: "محرک", width: 120, render: (_, r) => r.triggerLabel ?? triggerLabel(r.trigger) },
          { title: "انجام‌دهنده", width: 140, render: (_, r) => r.actorName ?? <span className="muted">—</span> },
          { title: "نتیجه", width: 230, render: (_, r) => <RunStatusTag status={r.status} skipCode={r.skipCode} /> },
        ]}
      />
    </Space>
  );
}
