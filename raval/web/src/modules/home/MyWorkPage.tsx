// «کارهای من»: the person's records across every form, a tab per reason with its count, latest first, paged by the server.
import { Empty, Table, Tabs, Tag, Typography } from "antd";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useNavigate, useSearchParams } from "react-router";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { AssignToMe, EMPTY_TEXT, isWorkTab, myWorkApi, myWorkKeys, Reasons, RecordName, WORK_TABS, type WorkItem, type WorkTab } from "./myWork";

const PAGE_SIZE = 20;

export function MyWorkPage() {
  const nav = useNavigate();
  const [params, setParams] = useSearchParams();
  const asked = params.get("tab");
  const tab: WorkTab = isWorkTab(asked) ? asked : "all";
  const page = Math.max(1, Number(params.get("page")) || 1);
  const q = useQuery({
    queryKey: myWorkKeys.list(tab, page, PAGE_SIZE),
    queryFn: () => myWorkApi.list(tab, page, PAGE_SIZE),
    placeholderData: keepPreviousData,
    refetchInterval: 60_000,
  });
  const go = (next: WorkTab, nextPage = 1) => {
    const p = new URLSearchParams();
    if (next !== "all") p.set("tab", next);
    if (nextPage > 1) p.set("page", String(nextPage));
    setParams(p);
  };
  const counts = q.data?.counts;

  const columns = [
    {
      title: "رکورد", key: "record", render: (r: WorkItem) => (
        <>
          <a onClick={() => nav(r.link)}><RecordName item={r} /></a>
          {r.title && r.number && <div><Typography.Text type="secondary" className="ltr">{r.number}</Typography.Text></div>}
        </>
      ),
    },
    {
      title: "فرم", key: "form", render: (r: WorkItem) => (
        <>{r.formTitle}{r.workspaceName && <div><Typography.Text type="secondary">{r.workspaceName}</Typography.Text></div>}</>
      ),
    },
    { title: "وضعیت", key: "status", render: (r: WorkItem) => <Tag>{r.statusLabel}</Tag> },
    { title: "چرا از آنِ من", key: "reasons", render: (r: WorkItem) => <Reasons reasons={r.reasons} /> },
    { title: "آخرین تغییر", key: "updated", render: (r: WorkItem) => formatJalali(r.updatedAt, true) },
    { title: "", key: "assign", render: (r: WorkItem) => <AssignToMe item={r} /> },
  ];

  return (
    <div className="page">
      <PageHeader title="کارهای من" />
      <Tabs
        activeKey={tab}
        onChange={(k) => go(k as WorkTab)}
        items={WORK_TABS.map((t) => ({ key: t.key, label: counts ? `${t.label} (${faNum(counts[t.key])})` : t.label }))}
      />
      <Table
        size="middle"
        rowKey="id"
        loading={q.isLoading}
        dataSource={q.data?.items ?? []}
        columns={columns}
        onRow={(r: WorkItem) => ({ onDoubleClick: () => nav(r.link) })}
        locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={EMPTY_TEXT[tab]} /> }}
        pagination={{
          current: page, pageSize: PAGE_SIZE, total: q.data?.total ?? 0, onChange: (p) => go(tab, p),
          showTotal: (t) => `${faNum(t)} مورد`, hideOnSinglePage: true, showSizeChanger: false,
        }}
      />
    </div>
  );
}
