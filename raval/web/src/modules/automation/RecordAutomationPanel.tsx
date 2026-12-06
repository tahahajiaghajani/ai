import { useEffect, useState, type CSSProperties, type ReactNode } from "react";
import { Button, Card, Empty, List, Space, Typography, message } from "antd";
import { ThunderboltOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { automationApi } from "./api";
import { triggerLabel } from "./model";
import { ActionLogView, RunStatusTag } from "./parts";

/**
 * For the record page: the manual buttons of rules the person may press (edit permission) and the automation runs
 * that were about the record or touched it (created it, changed it). Everything is trimmed by the server; the panel
 * shows nothing when there is nothing to show.
 *
 * The record page shows it through the module's `recordPanels` (index.tsx).
 */
export function RecordAutomationPanel({ recordId, title = "اتوماسیون", hideWhenEmpty = true, style }: {
  recordId: string;
  title?: ReactNode;
  hideWhenEmpty?: boolean;
  style?: CSSProperties;
}) {
  const qc = useQueryClient();
  const [waitingFor, setWaitingFor] = useState<string>();
  const [pressing, setPressing] = useState<string>();
  const buttons = useQuery({ queryKey: ["automation-manual", recordId], queryFn: () => automationApi.manual(recordId) });
  const runs = useQuery({
    queryKey: ["automation-record-runs", recordId],
    queryFn: () => automationApi.recordRuns(recordId),
    refetchInterval: waitingFor ? 1500 : false,
  });

  // a pressed button: follow its run until it has finished, then refresh the record's own data
  useEffect(() => {
    if (!waitingFor) return;
    const run = runs.data?.find((r) => r.id === waitingFor);
    if (run && run.status !== "queued" && run.status !== "running") {
      setWaitingFor(undefined);
      if (run.status === "ok") message.success("قاعده اجرا شد.");
      else if (run.status === "failed") message.error(run.error ?? "اجرای قاعده با خطا روبه‌رو شد.");
      else message.warning(run.error ?? "قاعده اجرا نشد.");
      // the record page's own queries (record, history, comments) of this record
      qc.invalidateQueries({ predicate: (q) => typeof q.queryKey[0] === "string" && (q.queryKey[0] as string).startsWith("record") && q.queryKey[1] === recordId });
    }
  }, [runs.data, waitingFor, qc, recordId]);

  useEffect(() => {
    if (!waitingFor) return;
    const t = setTimeout(() => setWaitingFor(undefined), 30_000);
    return () => clearTimeout(t);
  }, [waitingFor]);

  const press = async (ruleId: string) => {
    setPressing(ruleId);
    try {
      const r = await automationApi.trigger(ruleId, recordId);
      setWaitingFor(r.runId);
      message.info(r.queued ? "قاعده در صف اجرا قرار گرفت." : "قاعده اجرا نشد؛ گزارش آن را ببینید.");
      await runs.refetch();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setPressing(undefined);
    }
  };

  const list = runs.data ?? [];
  const manual = buttons.data ?? [];
  if (hideWhenEmpty && !runs.isLoading && !buttons.isLoading && list.length === 0 && manual.length === 0) return null;

  return (
    <Card size="small" style={style} title={<Space><ThunderboltOutlined />{title}</Space>}>
      {manual.length > 0 && (
        <Space wrap style={{ marginBottom: 12 }}>
          {manual.map((b) => (
            <Button key={b.id} loading={pressing === b.id} disabled={!!waitingFor} title={b.description ?? b.name}
              onClick={() => press(b.id)}>{b.label}</Button>
          ))}
        </Space>
      )}
      {list.length === 0 ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="قاعده‌ای روی این رکورد اجرا نشده است" /> : (
        <List
          size="small"
          dataSource={list}
          renderItem={(r) => (
            <List.Item style={{ display: "block" }}>
              <Space wrap>
                <span className="muted" style={{ fontSize: 12 }}>{formatJalali(r.createdAt, true)}</span>
                <strong>{r.ruleName}</strong>
                <span className="muted">{triggerLabel(r.trigger)}{r.actorName ? ` · ${r.actorName}` : ""}</span>
                <RunStatusTag status={r.status} skipCode={r.skipCode} />
              </Space>
              {r.error && <div><Typography.Text type={r.status === "failed" ? "danger" : "secondary"}>{r.error}</Typography.Text></div>}
              {r.actions?.length > 0 && r.status !== "skipped" && <ActionLogView actions={r.actions} />}
            </List.Item>
          )}
        />
      )}
    </Card>
  );
}
