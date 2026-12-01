// Home widget «کارهای من»: kartable counts and the first open tasks.
import { useNavigate } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Badge, Card, Empty, List, Space, Tag } from "antd";
import { api, type Paged } from "@/app/api";
import { faNum } from "@/lib/persian";
import { useKartableLive, type KartableCounts, type TaskListItem } from "./api";
import { StartMenu } from "./KartablePage";
import { CaseNumber, DateText, SlaTag } from "./shared";

export function MyTasksWidget() {
  const nav = useNavigate();
  useKartableLive();
  const q = useQuery({
    queryKey: ["kartable", "home"],
    queryFn: () => api.get<{ counts: KartableCounts; tasks: Paged<TaskListItem> }>("/kartable/home"),
    refetchInterval: 60_000,
  });
  const c = q.data?.counts.counts;
  return (
    <Card
      size="small"
      title={<a onClick={() => nav("/kartable")} style={{ color: "inherit" }}>کارهای من</a>}
      extra={<StartMenu size="small" />}
      loading={q.isLoading}
    >
      {c && (
        <Space wrap style={{ marginBottom: 8 }}>
          <a onClick={() => nav("/kartable")}><Tag color="blue">جاری {faNum(c.current)}</Tag></a>
          {c.overdue > 0 && <a onClick={() => nav("/kartable?overdue=1")}><Tag color="red">گذشته از مهلت {faNum(c.overdue)}</Tag></a>}
          {c.group > 0 && <a onClick={() => nav("/kartable?folder=group")}><Tag color="purple">صف گروهی {faNum(c.group)}</Tag></a>}
          {c.cc > 0 && <a onClick={() => nav("/kartable?folder=cc")}><Tag>رونوشت {faNum(c.cc)}</Tag></a>}
        </Space>
      )}
      <List
        size="small"
        dataSource={q.data?.tasks.items ?? []}
        locale={{ emptyText: <Empty description="کار بازی ندارید" image={Empty.PRESENTED_IMAGE_SIMPLE} /> }}
        renderItem={(t) => (
          <List.Item style={{ cursor: "pointer" }} onClick={() => nav(`/tasks/${t.id}`)}>
            <List.Item.Meta
              title={<>{!t.claimedAt && <Badge status="processing" style={{ marginInlineEnd: 6 }} />}{t.name}</>}
              description={<>{t.processName} · <CaseNumber value={t.number} />{t.title && t.title !== t.processName ? ` · ${t.title}` : ""}</>}
            />
            {t.dueAt ? <SlaTag status={t.slaStatus} dueAt={t.dueAt} /> : <DateText value={t.createdAt} withTime={false} />}
          </List.Item>
        )}
      />
    </Card>
  );
}
