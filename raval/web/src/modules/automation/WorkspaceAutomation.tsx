import { useState } from "react";
import { Alert, Badge, Button, Empty, Popconfirm, Space, Switch, Table, Tabs, Tag, Tooltip, Typography, message, theme } from "antd";
import { DeleteOutlined, EditOutlined, HistoryOutlined, PlusOutlined, WarningOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import type { Workspace } from "@/app/modules";
import { errorMessage } from "@/app/api";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { automationApi, type RuleSummary } from "./api";
import { actionLabel } from "./model";
import { RunLog } from "./RunLog";
import { RunStatusTag } from "./parts";

/** A badge count in Persian digits (antd writes a number's digits in Latin), «۹۹۹+» above the limit; zero is shown too. */
export const countText = (n: number, max: number): string => (n > max ? `${faNum(max)}+` : faNum(n));

/** Workspace tab «اتوماسیون»: the rules (switch on/off, last run, failures) and the run log. */
export function WorkspaceAutomation({ ws }: { ws: Workspace }) {
  const [tab, setTab] = useState("rules");
  const [logRule, setLogRule] = useState<string>();
  const rules = useQuery({ queryKey: ["automation-rules", ws.id], queryFn: () => automationApi.rules(ws.id) });
  const showLog = (ruleId: string) => { setLogRule(ruleId); setTab("runs"); };
  return (
    <Tabs size="small" activeKey={tab} onChange={setTab} destroyOnHidden items={[
      { key: "rules", label: "قاعده‌ها", children: <RuleList ws={ws} rules={rules.data ?? []} loading={rules.isLoading} error={rules.error} onLog={showLog} /> },
      { key: "runs", label: "گزارش اجرا", children: <RunLog key={logRule ?? "all"} workspaceId={ws.id} rules={rules.data ?? []} ruleId={logRule} /> },
    ]} />
  );
}

function RuleList({ ws, rules, loading, error, onLog }: { ws: Workspace; rules: RuleSummary[]; loading: boolean; error: unknown; onLog: (id: string) => void }) {
  const { token } = theme.useToken();
  const nav = useNavigate();
  const qc = useQueryClient();
  const designer = ws.permissions.includes("manage_lists");
  const [busy, setBusy] = useState<string>();
  const refresh = () => qc.invalidateQueries({ queryKey: ["automation-rules", ws.id] });

  const toggle = async (r: RuleSummary, enabled: boolean) => {
    setBusy(r.id);
    try {
      await automationApi.setEnabled(r.id, enabled);
      await refresh();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(undefined);
    }
  };

  const remove = async (r: RuleSummary) => {
    try {
      await automationApi.remove(r.id);
      message.success("قاعده حذف شد.");
      await refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <>
      <Space style={{ marginBottom: 12 }}>
        {designer && (
          <Button type="primary" icon={<PlusOutlined />} onClick={() => nav(`/automation/rules/new?workspaceId=${ws.id}`)}>قاعدهٔ تازه</Button>
        )}
      </Space>
      {!!error && <Alert type="error" showIcon message={errorMessage(error)} style={{ marginBottom: 12 }} />}
      <Table<RuleSummary>
        size="small"
        rowKey="id"
        loading={loading}
        dataSource={rules}
        pagination={false}
        locale={{ emptyText: <Empty description="قاعده‌ای در این فضا نیست" /> }}
        columns={[
          {
            title: "قاعده",
            render: (_, r) => (
              <Space direction="vertical" size={0}>
                <Space size={4} wrap>
                  <a onClick={() => nav(`/automation/rules/${r.id}`)}>{r.name}</a>
                  {r.workflowTransition && (
                    <Tooltip title="اقدام‌های پس از گذاری از گردش کار فرم؛ در طراح فرم تغییر می‌کند."><Tag color="purple">گردش کار</Tag></Tooltip>
                  )}
                </Space>
                <span className="muted" style={{ fontSize: 12 }}>{r.formTitle ?? "همهٔ فرم‌ها"}{r.description ? ` — ${r.description}` : ""}</span>
              </Space>
            ),
          },
          {
            title: "محرک",
            width: 190,
            render: (_, r) => (
              <Space direction="vertical" size={0}>
                <span>{r.triggerLabel}</span>
                {r.schedule && <span className="muted" style={{ fontSize: 12 }}>{r.schedule}</span>}
                {r.nextRunAt && r.enabled && <span className="muted" style={{ fontSize: 12 }}>نوبت بعد: {formatJalali(r.nextRunAt, true)}</span>}
              </Space>
            ),
          },
          {
            title: "اقدام‌ها",
            render: (_, r) => <Space size={[4, 4]} wrap>{r.actions.map((a, i) => <Tag key={i}>{actionLabel(a)}</Tag>)}</Space>,
          },
          {
            title: "آخرین اجرا",
            width: 210,
            render: (_, r) => r.stats?.lastStatus ? (
              <Space direction="vertical" size={0}>
                <RunStatusTag status={r.stats.lastStatus} />
                <span className="muted" style={{ fontSize: 12 }}>{relativeTime(r.stats.lastAt!)}</span>
              </Space>
            ) : <span className="muted">—</span>,
          },
          {
            title: "خطا (۷ روز)",
            width: 100,
            render: (_, r) => (
              <Space>
                {r.stats ? <Badge count={countText(r.stats.failures ?? 0, 999)} color={(r.stats.failures ?? 0) > 0 ? "red" : "green"} /> : <span className="muted">—</span>}
                {r.lastError && <Tooltip title={`${r.lastError} (${formatJalali(r.lastErrorAt ?? r.updatedAt, true)})`}><WarningOutlined style={{ color: token.colorWarningTextActive }} /></Tooltip>}
              </Space>
            ),
          },
          {
            title: "فعال",
            width: 70,
            render: (_, r) => <Switch size="small" checked={r.enabled} disabled={!r.permissions.manage || !!r.workflowTransition} loading={busy === r.id} onChange={(v) => toggle(r, v)} />,
          },
          {
            title: "",
            width: 120,
            render: (_, r) => (
              <Space size={0}>
                <Tooltip title={r.permissions.manage && !r.workflowTransition ? "ویرایش" : "مشاهده"}><Button type="text" size="small" icon={<EditOutlined />} onClick={() => nav(`/automation/rules/${r.id}`)} /></Tooltip>
                {r.permissions.viewRuns && <Tooltip title="گزارش اجرا"><Button type="text" size="small" icon={<HistoryOutlined />} onClick={() => onLog(r.id)} /></Tooltip>}
                {r.permissions.manage && !r.workflowTransition && (
                  <Popconfirm title="این قاعده حذف شود؟" okText="حذف" cancelText="انصراف" onConfirm={() => remove(r)}>
                    <Button type="text" size="small" danger icon={<DeleteOutlined />} />
                  </Popconfirm>
                )}
              </Space>
            ),
          },
        ]}
      />
      {rules.length > 0 && (
        <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8 }}>
          {faNum(rules.filter((r) => r.enabled).length)} قاعدهٔ فعال از {faNum(rules.length)}. هر قاعده با دسترسی نویسنده‌اش اجرا می‌شود و روی رکوردی که او نمی‌بیند کاری نمی‌کند.
        </Typography.Paragraph>
      )}
    </>
  );
}
