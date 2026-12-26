// «پرونده‌ها»: the monitoring list — the cases a person may see (participant, monitor rights, row filters), filterable
// (also to the cases with an unresolved incident); «خطاها» (/cases/incidents) lists the incidents themselves.
import { useState } from "react";
import { useNavigate, useSearchParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Badge, Button, Checkbox, Col, Input, Row, Segmented, Select, Table, Tag, Tooltip } from "antd";
import { WarningOutlined } from "@ant-design/icons";
import { api, type Paged } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { faNum } from "@/lib/persian";
import { processApi, useKartableLive } from "./api";
import { CaseNumber, DateText, INSTANCE_STATUS, SLA, SlaTag, StatusTag } from "./shared";
import { StartMenu } from "./KartablePage";
import { CasesBoard } from "./CasesBoard";

export interface InstanceListItem {
  id: string;
  number?: string;
  title?: string;
  status: string;
  slaStatus: string;
  startedAt: string;
  endedAt?: string;
  dueAt?: string;
  businessKey?: string;
  endReason?: string;
  processId: string;
  processName: string;
  version: number;
  initiatorName?: string;
  incidents: number;
  currentSteps?: string;
  /** the open steps one by one (the board's columns) */
  currentStepNames?: string[];
}

/**
 * The status filter of the address: cases in progress until the person picks statuses; «all» once they clear it.
 * Clearing must be written down: an absent parameter means «never chosen» and would bring the default back.
 */
const ALL = "all";
export const statusFilter = (param: string | null, embedded?: boolean): string | undefined =>
  param === ALL ? undefined : param ?? (embedded ? undefined : "active,suspended");

const nextDay = (d: string | null) => {
  if (!d) return undefined;
  const x = new Date(`${d}T00:00:00Z`);
  x.setUTCDate(x.getUTCDate() + 1);
  return x.toISOString().slice(0, 10);
};

export function CasesPage({ processId: fixedProcess, embedded }: { processId?: string; embedded?: boolean }) {
  const nav = useNavigate();
  const [params, setParams] = useSearchParams();
  useKartableLive();
  const [q, setQ] = useState(params.get("q") ?? "");
  const scope = embedded ? "all" : params.get("scope") ?? "mine";
  // «بورد»: open cases by their current step, and the finished ones (CasesBoard; read-only)
  const board = params.get("layout") === "board";
  // ?rql=: a report's drill into its cases — the group's cases said in RQL on the cases report's fields, within what this list
  // shows anyway (a tag drops it)
  const rql = params.get("rql") ?? undefined;
  const filters = {
    processId: fixedProcess ?? params.get("process") ?? undefined,
    status: statusFilter(params.get("status"), embedded),
    sla: params.get("sla") ?? undefined,
    q: params.get("q") ?? undefined,
    from: params.get("from") ?? undefined,
    to: nextDay(params.get("to")), // the chosen day is included
    rql,
    mine: scope === "mine" ? true : undefined,
    incidents: params.get("incidents") === "1" ? true : undefined,
    page: Number(params.get("page") ?? 1),
    pageSize: 30,
  };
  const set = (k: string, v?: string | null) => {
    const next = new URLSearchParams(params);
    if (v) next.set(k, v); else next.delete(k);
    if (k !== "page") next.delete("page");
    setParams(next, { replace: true });
  };
  const processes = useQuery({ queryKey: ["processes", "all"], queryFn: () => processApi.list(), enabled: !fixedProcess, staleTime: 60_000 });
  const list = useQuery({
    queryKey: ["instances", filters],
    queryFn: () => api.get<Paged<InstanceListItem>>("/instances", filters as any),
    placeholderData: (prev) => prev,
    enabled: !board,
  });

  const body = (
    <>
      <Row gutter={[8, 8]} style={{ marginBottom: 12 }}>
        <Col>
          <Segmented value={board ? "board" : "list"} onChange={(v) => set("layout", v === "board" ? "board" : null)}
            options={[{ value: "list", label: "فهرست" }, { value: "board", label: "بورد" }]} />
        </Col>
        {!embedded && (
          <Col>
            <Segmented value={scope} onChange={(v) => set("scope", String(v))}
              options={[{ value: "mine", label: "پرونده‌های من" }, { value: "all", label: "همهٔ پرونده‌های قابل مشاهده" }]} />
          </Col>
        )}
        <Col flex="220px">
          <Input.Search allowClear placeholder="شماره، عنوان یا شناسه" value={q} onChange={(e) => setQ(e.target.value)} onSearch={(v) => set("q", v.trim())} />
        </Col>
        {!fixedProcess && (
          <Col flex="220px">
            <Select allowClear showSearch optionFilterProp="label" style={{ width: "100%" }} placeholder="فرایند" value={filters.processId}
              onChange={(v) => set("process", v)} options={(processes.data ?? []).map((p) => ({ value: p.id, label: p.name }))} />
          </Col>
        )}
        {!board && <Col flex="260px">
          <Select mode="multiple" allowClear style={{ width: "100%" }} placeholder="وضعیت" value={filters.status?.split(",").filter(Boolean)}
            onChange={(v: string[]) => set("status", v.length ? v.join(",") : ALL)} options={Object.entries(INSTANCE_STATUS).map(([value, s]) => ({ value, label: s.label }))} />
        </Col>}
        <Col flex="160px">
          <Select allowClear style={{ width: "100%" }} placeholder="مهلت" value={filters.sla} onChange={(v) => set("sla", v)}
            options={Object.entries(SLA).map(([value, s]) => ({ value, label: s.label }))} />
        </Col>
        {/* a date the person chose goes into the address and the list: not each whole date typed on the way */}
        <Col flex="150px"><JalaliDateInput placeholder="آغاز از" value={filters.from} onCommit={(v) => set("from", v)} /></Col>
        <Col flex="150px"><JalaliDateInput placeholder="تا" value={params.get("to")} onCommit={(v) => set("to", v)} /></Col>
        {!board && (
          <Col style={{ display: "flex", alignItems: "center" }}>
            <Checkbox checked={!!filters.incidents} onChange={(e) => set("incidents", e.target.checked ? "1" : null)}>فقط دارای خطا</Checkbox>
          </Col>
        )}
        {rql && (
          <Col>
            <Tooltip title={<span className="ltr">{rql}</span>}>
              <Tag color="blue" closable onClose={() => set("rql", null)} style={{ marginTop: 4 }}>شرط گزارش</Tag>
            </Tooltip>
          </Col>
        )}
      </Row>
      {board && <CasesBoard filters={{ processId: filters.processId, sla: filters.sla, q: filters.q, from: filters.from, to: filters.to, rql, mine: filters.mine }} showProcess={!fixedProcess} />}
      {!board && <Table<InstanceListItem>
        size="small"
        rowKey="id"
        loading={list.isFetching}
        dataSource={list.data?.items ?? []}
        scroll={{ x: true }}
        onRow={(r) => ({ onClick: () => nav(`/instances/${r.id}`), style: { cursor: "pointer" } })}
        pagination={{
          current: filters.page, pageSize: 30, total: list.data?.total ?? 0, showSizeChanger: false,
          showTotal: (t) => `${faNum(t)} پرونده`, onChange: (p) => set("page", String(p)),
        }}
        columns={[
          { title: "شماره", key: "n", render: (r) => <CaseNumber value={r.number} /> },
          { title: "عنوان", key: "t", render: (r) => <>{r.title ?? r.processName}{r.incidents > 0 && <Badge count={faNum(r.incidents)} size="small" style={{ marginInlineStart: 6 }} title="خطای حل‌نشده" />}</> },
          ...(fixedProcess ? [] : [{ title: "فرایند", key: "p", render: (r: InstanceListItem) => r.processName }]),
          { title: "وضعیت", key: "s", render: (r) => <StatusTag status={r.status} /> },
          { title: "مرحلهٔ جاری", key: "c", render: (r) => r.currentSteps ? <Tag color="blue">{r.currentSteps}</Tag> : r.endReason ? <span className="muted">{r.endReason}</span> : "—" },
          { title: "آغازگر", key: "i", render: (r) => r.initiatorName ?? "—" },
          { title: "آغاز", key: "st", render: (r) => <DateText value={r.startedAt} /> },
          { title: "مهلت", key: "d", render: (r) => r.status === "active" ? <SlaTag status={r.slaStatus} dueAt={r.dueAt} /> : <DateText value={r.endedAt} /> },
        ]}
      />}
    </>
  );
  if (embedded) return body;
  return (
    <div className="page">
      <PageHeader title="پرونده‌ها" actions={<><Button icon={<WarningOutlined />} onClick={() => nav("/cases/incidents")}>خطاها</Button><StartMenu /></>} />
      {body}
    </div>
  );
}
