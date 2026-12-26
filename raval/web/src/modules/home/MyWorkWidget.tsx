// Home widget «کارهای من در فرم‌ها»: the first of the person's records in each tab of «کارهای من», with «به من بسپار».
import { useState } from "react";
import { Button, Card, Empty, List, Tabs, Typography } from "antd";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { AssignToMe, EMPTY_TEXT, myWorkApi, myWorkKeys, Reasons, RecordName, WORK_TABS, type WorkTab } from "./myWork";

const SIZE = 5;

export function MyWorkWidget() {
  const nav = useNavigate();
  const [tab, setTab] = useState<WorkTab>("all");
  const q = useQuery({
    queryKey: myWorkKeys.list(tab, 1, SIZE),
    queryFn: () => myWorkApi.list(tab, 1, SIZE),
    placeholderData: keepPreviousData,
    refetchInterval: 60_000,
  });
  const counts = q.data?.counts;
  const all = tab === "all" ? "/my-work" : `/my-work?tab=${tab}`;
  return (
    <Card
      size="small"
      title={<a onClick={() => nav("/my-work")} style={{ color: "inherit" }}>کارهای من در فرم‌ها</a>}
      extra={<Button type="link" size="small" onClick={() => nav(all)}>همه</Button>}
      loading={q.isLoading}
    >
      <Tabs
        size="small"
        activeKey={tab}
        onChange={(k) => setTab(k as WorkTab)}
        items={WORK_TABS.map((t) => ({ key: t.key, label: counts ? `${t.label} ${faNum(counts[t.key])}` : t.label }))}
      />
      <List
        size="small"
        dataSource={q.data?.items ?? []}
        locale={{ emptyText: <Empty description={EMPTY_TEXT[tab]} image={Empty.PRESENTED_IMAGE_SIMPLE} /> }}
        renderItem={(r) => (
          <List.Item style={{ cursor: "pointer" }} onClick={() => nav(r.link)} actions={r.assign ? [<AssignToMe key="assign" item={r} />] : undefined}>
            <List.Item.Meta
              title={<RecordName item={r} />}
              description={<>{r.formTitle} · <Typography.Text type="secondary">{formatJalali(r.updatedAt)}</Typography.Text> <Reasons reasons={r.reasons} /></>}
            />
          </List.Item>
        )}
        footer={q.data && q.data.total > q.data.items.length
          ? <a onClick={() => nav(all)}>{faNum(q.data.total - q.data.items.length)} مورد دیگر</a>
          : undefined}
      />
    </Card>
  );
}
