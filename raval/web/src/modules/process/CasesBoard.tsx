// The board of cases (read-only, docs/spec/WORK.md §A): a column per open step — the current user tasks of the open
// cases — plus «پایان‌یافته». Cases move by completing their tasks in the kartable, never by dragging. The cards are the
// cases the person may see: the cases list's own rule (GET /instances), with the page's filters.
import type { KeyboardEvent } from "react";
import { useNavigate } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Alert, Badge, Empty, Spin, Tag, Typography, theme } from "antd";
import { api, errorMessage, type Paged } from "@/app/api";
import { faNum } from "@/lib/persian";
import type { InstanceListItem } from "./CasesPage";
import { CaseNumber, DateText, SlaTag, StatusTag } from "./shared";

export const OPEN_LIMIT = 300;
export const DONE_LIMIT = 50;
export const NO_STEP = "در جریان، بدون کار باز";
export const FINISHED = "پایان‌یافته";

export interface CaseColumn {
  key: string;
  label: string;
  cases: InstanceListItem[];
  finished: boolean;
}

/**
 * The columns: the open steps by name (a case with parallel open tasks is in each of their columns), the open cases with
 * no user task open (a timer, a service task, a message), then the finished cases.
 */
export function caseColumns(open: InstanceListItem[], finished: InstanceListItem[]): CaseColumn[] {
  const steps = new Map<string, InstanceListItem[]>();
  const waiting: InstanceListItem[] = [];
  for (const c of open) {
    const names = c.currentStepNames ?? (c.currentSteps ? c.currentSteps.split("، ") : []);
    if (names.length === 0) waiting.push(c);
    for (const name of new Set(names)) steps.set(name, [...(steps.get(name) ?? []), c]);
  }
  const columns: CaseColumn[] = [...steps.entries()]
    .sort(([a], [b]) => a.localeCompare(b, "fa"))
    .map(([name, cases]) => ({ key: "step:" + name, label: name, cases, finished: false }));
  if (waiting.length) columns.push({ key: "waiting", label: NO_STEP, cases: waiting, finished: false });
  columns.push({ key: "finished", label: FINISHED, cases: finished, finished: true });
  return columns;
}

export interface BoardFilters {
  processId?: string;
  sla?: string;
  q?: string;
  from?: string;
  to?: string;
  /** a report's drill into its cases (CasesPage) */
  rql?: string;
  mine?: boolean;
}

export function CasesBoard({ filters, showProcess }: { filters: BoardFilters; showProcess?: boolean }) {
  const { token } = theme.useToken();
  const nav = useNavigate();
  const open = useQuery({
    queryKey: ["instances", "board", "open", filters],
    queryFn: () => api.get<Paged<InstanceListItem>>("/instances", { ...filters, status: "active,suspended", pageSize: OPEN_LIMIT } as any),
    placeholderData: (prev) => prev,
  });
  const done = useQuery({
    queryKey: ["instances", "board", "done", filters],
    queryFn: () => api.get<Paged<InstanceListItem>>("/instances", { ...filters, status: "completed", pageSize: DONE_LIMIT } as any),
    placeholderData: (prev) => prev,
  });
  const error = open.error ?? done.error;
  if (error) return <Alert type="error" showIcon title={errorMessage(error)} />;
  if (!open.data || !done.data) return <div style={{ padding: 40, textAlign: "center" }}><Spin /></div>;

  const columns = caseColumns(open.data.items, done.data.items);
  const go = (c: InstanceListItem) => nav(`/instances/${c.id}`);
  const card = (c: InstanceListItem, finished: boolean) => (
    <div key={c.id} role="link" tabIndex={0} className="raval-case-card"
      style={{ background: token.colorBgContainer, border: `1px solid ${token.colorBorderSecondary}`, borderRadius: 6, padding: "8px 10px", cursor: "pointer" }}
      onClick={() => go(c)} onKeyDown={(e: KeyboardEvent) => { if (e.key === "Enter") go(c); }}>
      <div style={{ display: "flex", justifyContent: "space-between", gap: 6 }}>
        <Typography.Text strong ellipsis style={{ maxWidth: 170 }}>{c.title ?? c.processName}</Typography.Text>
        <span className="muted"><CaseNumber value={c.number} fallback="" /></span>
      </div>
      {showProcess && <div className="muted" style={{ fontSize: 12 }}>{c.processName}</div>}
      <div style={{ fontSize: 12, marginTop: 2 }}>{c.initiatorName ?? ""}</div>
      <div style={{ display: "flex", flexWrap: "wrap", gap: 4, marginTop: 4, alignItems: "center" }}>
        {c.status !== "active" && c.status !== "completed" && <StatusTag status={c.status} />}
        {!finished && c.status === "active" && <SlaTag status={c.slaStatus} dueAt={c.dueAt} />}
        <span className="muted" style={{ fontSize: 12 }}><DateText value={finished ? c.endedAt : c.startedAt} /></span>
        {c.incidents > 0 && <Badge count={faNum(c.incidents)} size="small" title="خطای حل‌نشده" />}
      </div>
    </div>
  );

  return (
    <>
      {open.data.total > open.data.items.length && (
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={`${faNum(open.data.items.length)} پرونده از ${faNum(open.data.total)} پروندهٔ در جریان نشان داده شده است؛ با فیلترها محدودتر کنید.`} />
      )}
      <div style={{ overflowX: "auto", paddingBottom: 8 }}>
        <div style={{ display: "flex", gap: 8, alignItems: "flex-start" }}>
          {columns.map((col) => (
            <div key={col.key} className="raval-case-column" style={{ flex: "0 0 260px", background: token.colorFillTertiary, borderRadius: 8, padding: 6 }}>
              <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", padding: "4px 4px 8px" }}>
                <Typography.Text strong ellipsis style={{ maxWidth: 180 }}>{col.label}</Typography.Text>
                <Tag className="num" color={col.finished ? "success" : undefined}>
                  {col.finished && done.data!.total > col.cases.length ? `${faNum(col.cases.length)} از ${faNum(done.data!.total)}` : faNum(col.cases.length)}
                </Tag>
              </div>
              <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
                {col.cases.length === 0
                  ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={col.finished ? "پرونده‌ای پایان نیافته است." : "پرونده‌ای نیست."} />
                  : col.cases.map((c) => card(c, col.finished))}
              </div>
            </div>
          ))}
        </div>
      </div>
    </>
  );
}
