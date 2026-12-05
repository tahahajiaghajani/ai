import { useState } from "react";
import { Button, Empty, List, Popover, Space, Tag, Tooltip, Typography, message } from "antd";
import { EyeFilled, EyeOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import { collabApi, collabKeys, WATCH_REASON_LABELS, type WatcherInfo, type WatchReason } from "./api";

const reasonText = (reasons: WatchReason[]) => reasons.map((r) => WATCH_REASON_LABELS[r] ?? r).join("، ");

/**
 * «دنبال کردن» for the record page header: watch / unwatch (watchers hear of updates, status changes and comments, at most
 * one notification per record every two minutes) and who else watches — people who can read the record, with the reasons
 * the server lets this person know.
 */
export function WatchButton({ formId, recordId }: { formId: string; recordId: string }) {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: collabKeys.watchers(recordId), queryFn: () => collabApi.watchers(formId, recordId) });
  const [busy, setBusy] = useState(false);
  const w = q.data;
  if (!w) return null;

  const toggle = async () => {
    setBusy(true);
    try {
      if (w.watching) await collabApi.unwatch(formId, recordId);
      else await collabApi.watch(formId, recordId);
      message.success(w.watching ? "دیگر اعلان‌های این رکورد را نمی‌گیرید." : "تغییرها و نظرهای این رکورد را اعلان می‌گیرید.");
      await qc.invalidateQueries({ queryKey: collabKeys.watchers(recordId) });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const tip = w.watching
    ? `این رکورد را دنبال می‌کنید${w.reasons.length ? ` (${reasonText(w.reasons)})` : ""}؛ برای نگرفتن اعلان‌هایش بزنید.`
    : "با دنبال کردن، تغییرها و نظرهای این رکورد را اعلان می‌گیرید.";
  return (
    <Space.Compact>
      <Tooltip title={tip}>
        <Button icon={w.watching ? <EyeFilled /> : <EyeOutlined />} loading={busy} disabled={!w.canWatch} onClick={toggle}>
          {w.watching ? "دنبال می‌کنید" : "دنبال کردن"}
        </Button>
      </Tooltip>
      <Popover trigger="click" placement="bottomLeft" title="دنبال‌کنندگان" content={<WatcherList watchers={w.watchers} more={!!w.more} />}>
        <Tooltip title="دنبال‌کنندگان">
          <Button aria-label="دنبال‌کنندگان">{faNum(w.count)}{w.more ? "+" : ""}</Button>
        </Tooltip>
      </Popover>
    </Space.Compact>
  );
}

function WatcherList({ watchers, more }: { watchers: WatcherInfo[]; more: boolean }) {
  if (watchers.length === 0) return <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="کسی این رکورد را دنبال نمی‌کند" />;
  return (
    <List
      size="small"
      style={{ maxHeight: 320, overflow: "auto", minWidth: 260 }}
      footer={more ? <Typography.Text type="secondary">و دنبال‌کنندگان دیگر</Typography.Text> : undefined}
      dataSource={watchers}
      renderItem={(x) => (
        <List.Item>
          <Space wrap size={4}>
            <UserOutlined />
            <span>{x.name}</span>
            {x.me && <Typography.Text type="secondary">(شما)</Typography.Text>}
            {x.reasons.map((r) => <Tag key={r} style={{ marginInlineEnd: 0 }}>{WATCH_REASON_LABELS[r] ?? r}</Tag>)}
          </Space>
        </List.Item>
      )}
    />
  );
}
