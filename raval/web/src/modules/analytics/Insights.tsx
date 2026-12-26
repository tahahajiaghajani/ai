import { Button, Card, Empty, List, Space, Tag, Tooltip, Typography, message, theme } from "antd";
import { BulbOutlined, CloseOutlined, ExclamationCircleOutlined, InfoCircleOutlined, WarningOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router";
import { errorMessage } from "@/app/api";
import { relativeTime } from "@/lib/jalali";
import { STATUS } from "@/modules/reports/charts/options";
import { WARNING_INK } from "./charts";
import { analyticsApi, type Insight } from "./api";

const KINDS: Record<string, string> = {
  anomaly: "ناهنجاری", bottleneck: "گلوگاه", rework: "دوباره‌کاری", sla_risk: "ریسک موعد", forecast: "پیش‌بینی", workload: "بار کاری", recommendation: "پیشنهاد",
};

export const NO_INSIGHTS = "بینش تازه‌ای نیست؛ بینش‌ها هر روز از داده‌های فرایندها ساخته می‌شوند.";

/** Severity is never colour alone: icon + word. */
export function SeverityTag({ severity }: { severity: Insight["severity"] }) {
  if (severity === "critical") return <Tag icon={<ExclamationCircleOutlined />} color={STATUS.critical}>بحرانی</Tag>;
  if (severity === "warning") return <Tag icon={<WarningOutlined />} color={STATUS.warning} style={{ color: WARNING_INK }}>هشدار</Tag>;
  return <Tag icon={<InfoCircleOutlined />}>آگاهی</Tag>;
}

export function InsightsList({ processId, limit = 20, compact }: { processId?: string; limit?: number; compact?: boolean }) {
  const { token } = theme.useToken();
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["insights", processId ?? "all", limit], queryFn: () => analyticsApi.insights(limit, processId) });
  const dismiss = async (id: string) => {
    try {
      await analyticsApi.dismiss(id);
      qc.invalidateQueries({ queryKey: ["insights"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <List
      loading={q.isLoading}
      size={compact ? "small" : "default"}
      dataSource={q.data ?? []}
      // small, as the home page's other widgets: what insights are and when they come, not only that there are none
      locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={NO_INSIGHTS} /> }}
      renderItem={(i) => (
        <List.Item
          actions={compact ? undefined : [
            <Tooltip key="d" title="کنار گذاشتن (برای همه)"><Button size="small" type="text" icon={<CloseOutlined />} onClick={() => dismiss(i.id)} /></Tooltip>,
          ]}
        >
          <List.Item.Meta
            avatar={i.kind === "recommendation" ? <BulbOutlined style={{ fontSize: 18, color: token.purple }} /> : undefined}
            title={<Space size={4} wrap><SeverityTag severity={i.severity} /><Tag>{KINDS[i.kind] ?? i.kind}</Tag><span>{i.title}</span></Space>}
            description={
              <>
                {i.body && <div>{i.body}</div>}
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  {relativeTime(i.createdAt)}
                  {i.scope.processId && <> · <Link to={`/analytics/process?process=${i.scope.processId}`}>{i.scope.processName ?? "فرایند"}</Link></>}
                  {i.kind === "recommendation" && " · پیشنهاد هوش مصنوعی از روی همین اعداد"}
                </Typography.Text>
              </>
            }
          />
        </List.Item>
      )}
    />
  );
}

export function InsightsWidget() {
  return (
    <Card size="small" title="بینش‌های تازه" extra={<Link to="/analytics/process">تحلیل فرایند</Link>}>
      <InsightsList limit={6} compact />
    </Card>
  );
}
