// «خطاها»: the incidents of the cases a person monitors, across cases — filters (process, step, kind, age, status) and
// retry or cancel of the selected ones, each with its result. Part of the cases section (/cases/incidents).
import { useState } from "react";
import { useNavigate, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Button, Col, Input, Modal, Row, Segmented, Select, Space, Table, Tag, Tooltip, message, theme } from "antd";
import { RedoOutlined, StopOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import type { IncidentBulkResult, IncidentItem, IncidentList } from "./api";
import { CaseNumber, DateText, TextPrompt } from "./shared";

/** The engine's kinds of failure. */
export const INCIDENT_KIND: Record<string, string> = {
  node: "خطای مرحله",
  service: "فراخوانی سرویس",
  connector: "اتصال به سامانه",
  expression: "عبارت",
  condition: "شرط مسیر",
  decision: "جدول تصمیم",
  script: "اسکریپت",
  form: "فرم",
  assignment: "تعیین انجام‌دهنده",
  call: "فرایند فراخوانی‌شده",
  message: "پیام",
};

const AGES = [
  { value: "", label: "هر زمان" },
  { value: "1", label: "بیش از یک ساعت پیش" },
  { value: "24", label: "بیش از یک روز پیش" },
  { value: "168", label: "بیش از یک هفته پیش" },
];

type BulkAction = "retry" | "cancel";
const BULK_LABEL: Record<BulkAction, string> = { retry: "تلاش دوباره", cancel: "لغو پرونده‌ها" };
/** As many incidents as one bulk action takes (IncidentEndpoints.BulkLimit on the server). */
export const INCIDENT_BULK_LIMIT = 100;

export function IncidentsPage() {
  const { token } = theme.useToken();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const [q, setQ] = useState(params.get("q") ?? "");
  const [selected, setSelected] = useState<IncidentItem[]>([]);
  const [cancelOpen, setCancelOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [results, setResults] = useState<{ action: BulkAction; result: IncidentBulkResult; items: IncidentItem[] } | null>(null);
  const status = params.get("status") ?? "open";
  const filters = {
    processId: params.get("process") ?? undefined,
    nodeId: params.get("node") ?? undefined,
    kind: params.get("kind") ?? undefined,
    olderThanHours: params.get("age") ?? undefined,
    status,
    q: params.get("q") ?? undefined,
    page: Number(params.get("page") ?? 1),
    pageSize: 30,
  };
  const set = (k: string, v?: string | null) => {
    const next = new URLSearchParams(params);
    if (v) next.set(k, v); else next.delete(k);
    if (k === "process") next.delete("node");
    if (k !== "page") next.delete("page");
    setSelected([]);
    setParams(next, { replace: true });
  };
  const list = useQuery({
    queryKey: ["incidents", filters],
    queryFn: () => api.get<IncidentList>("/incidents", filters as any),
    placeholderData: (prev) => prev,
  });
  const facets = list.data?.facets;

  const bulk = async (action: BulkAction, reason?: string) => {
    const items = selected;
    setBusy(true);
    try {
      const result = await api.post<IncidentBulkResult>(`/incidents/${action}`, { ids: items.map((x) => x.id), reason });
      setResults({ action, result, items });
      // what was refused stays selected, to be looked at or tried again
      const failed = new Set(result.results.filter((r) => !r.ok).map((r) => r.incidentId));
      setSelected(items.filter((x) => failed.has(x.id)));
      qc.invalidateQueries({ queryKey: ["incidents"] });
      qc.invalidateQueries({ queryKey: ["instances"] });
    } catch (e) {
      message.error(errorMessage(e));
      throw e;
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="page">
      <PageHeader title="خطاها" subtitle={list.data ? `${faNum(list.data.total)} خطا` : undefined} actions={<Button onClick={() => nav("/cases")}>پرونده‌ها</Button>} />
      <Row gutter={[8, 8]} style={{ marginBottom: 12 }}>
        <Col>
          <Segmented value={status} onChange={(v) => set("status", v === "open" ? null : String(v))}
            options={[{ value: "open", label: "باز" }, { value: "resolved", label: "رفع‌شده" }, { value: "all", label: "همه" }]} />
        </Col>
        <Col flex="220px">
          <Input.Search allowClear placeholder="شمارهٔ پرونده، عنوان یا متن خطا" value={q} onChange={(e) => setQ(e.target.value)} onSearch={(v) => set("q", v.trim())} />
        </Col>
        <Col flex="220px">
          <Select aria-label="فرایند" allowClear showSearch optionFilterProp="label" style={{ width: "100%" }} placeholder="فرایند" value={filters.processId}
            onChange={(v) => set("process", v)} options={(facets?.processes ?? []).map((p) => ({ value: p.id, label: `${p.name} (${faNum(p.count)})` }))} />
        </Col>
        {filters.processId && (
          <Col flex="200px">
            <Select aria-label="مرحله" allowClear style={{ width: "100%" }} placeholder="مرحله" value={filters.nodeId} onChange={(v) => set("node", v)}
              options={(facets?.nodes ?? []).map((n) => ({ value: n.nodeId, label: `${n.nodeName ?? n.nodeId} (${faNum(n.count)})` }))} />
          </Col>
        )}
        <Col flex="190px">
          <Select aria-label="نوع خطا" allowClear style={{ width: "100%" }} placeholder="نوع خطا" value={filters.kind} onChange={(v) => set("kind", v)}
            options={(facets?.kinds ?? []).map((k) => ({ value: k.kind, label: `${INCIDENT_KIND[k.kind] ?? k.kind} (${faNum(k.count)})` }))} />
        </Col>
        <Col flex="190px">
          <Select aria-label="زمان خطا" style={{ width: "100%" }} value={filters.olderThanHours ?? ""} onChange={(v) => set("age", v)} options={AGES} />
        </Col>
      </Row>
      {selected.length > 0 && (
        <Space className="raval-bulk-bar" wrap>
          <span>{faNum(selected.length)} خطا انتخاب شده</span>
          {selected.length > INCIDENT_BULK_LIMIT && <span style={{ color: token.colorError }}>در هر بار حداکثر {faNum(INCIDENT_BULK_LIMIT)} خطا</span>}
          <Button size="small" icon={<RedoOutlined />} loading={busy} disabled={selected.length > INCIDENT_BULK_LIMIT} onClick={() => bulk("retry").catch(() => {})}>
            {BULK_LABEL.retry}
          </Button>
          <Button size="small" danger icon={<StopOutlined />} disabled={busy || selected.length > INCIDENT_BULK_LIMIT} onClick={() => setCancelOpen(true)}>
            {BULK_LABEL.cancel}
          </Button>
          <Button size="small" type="text" onClick={() => setSelected([])}>لغو انتخاب</Button>
        </Space>
      )}
      <Table<IncidentItem>
        size="small"
        rowKey="id"
        loading={list.isFetching}
        dataSource={list.data?.items ?? []}
        scroll={{ x: true }}
        rowSelection={{
          selectedRowKeys: selected.map((x) => x.id), preserveSelectedRowKeys: true,
          getCheckboxProps: (x) => ({ disabled: !x.canManage || !!x.resolvedAt }),
          // a case an open step of which is about the person: its managers are others until the step is done
          renderCell: (_checked, x, _i, node) => x.subject && !x.resolvedAt
            ? <Tooltip title={list.data?.managedByOthers}><span>{node}</span></Tooltip>
            : node,
          onChange: (_keys, rows) => setSelected((rows as (IncidentItem | undefined)[]).filter((x): x is IncidentItem => !!x)),
        }}
        locale={{ emptyText: status === "open" ? "خطای بازی نیست" : "خطایی نیست" }}
        pagination={{
          current: filters.page, pageSize: 30, total: list.data?.total ?? 0, showSizeChanger: false, hideOnSinglePage: true,
          showTotal: (t) => `${faNum(t)} خطا`, onChange: (p) => set("page", String(p)),
        }}
        columns={[
          { title: "پرونده", key: "n", render: (x) => <a onClick={() => nav(`/instances/${x.instanceId}`)}><CaseNumber value={x.number} /></a> },
          { title: "فرایند", key: "p", render: (x) => x.processName },
          { title: "مرحله", key: "s", render: (x) => x.nodeName ?? x.nodeId ?? "—" },
          { title: "نوع", key: "k", render: (x) => <Tag>{INCIDENT_KIND[x.kind] ?? x.kind}</Tag> },
          { title: "خطا", key: "e", render: (x) => <span style={{ whiteSpace: "pre-wrap" }}>{x.error}</span> },
          { title: "تلاش", key: "a", render: (x) => faNum(x.attempts) },
          { title: "زمان", key: "t", render: (x) => <DateText value={x.createdAt} /> },
          {
            title: "وضعیت", key: "st", render: (x) => x.resolvedAt
              ? <span className="muted">رفع شد{x.resolvedByName ? ` (${x.resolvedByName})` : ""}</span>
              : <Tag color="error">باز</Tag>,
          },
        ]}
      />
      <TextPrompt open={cancelOpen} title={`لغو پرونده‌ها · ${faNum(selected.length)} خطا`} label="دلیل لغو (در سوابق پرونده‌ها می‌ماند)" required okText="لغو پرونده‌ها"
        extra={<div className="muted" style={{ marginBottom: 8 }}>پروندهٔ هر خطای انتخاب‌شده لغو می‌شود و کارهای باز آن بسته می‌شود.</div>}
        onCancel={() => setCancelOpen(false)}
        onOk={async (reason) => { await bulk("cancel", reason); setCancelOpen(false); }} />
      <Modal title={results ? `نتیجهٔ ${BULK_LABEL[results.action]}` : ""} open={!!results} onCancel={() => setResults(null)}
        footer={<Button onClick={() => setResults(null)}>بستن</Button>} width={680} destroyOnHidden>
        {results && (
          <>
            <div style={{ marginBottom: 8 }}>
              <Tag color="success">{faNum(results.result.done)} انجام شد</Tag>
              {results.result.failed > 0 && <Tag color="error">{faNum(results.result.failed)} انجام نشد</Tag>}
            </div>
            <Table size="small" pagination={false} rowKey="incidentId"
              dataSource={results.result.results.map((r) => ({ ...r, item: results.items.find((x) => x.id === r.incidentId) }))}
              columns={[
                { title: "خطا", key: "i", render: (r) => <><CaseNumber value={r.item?.number} /> · {r.item?.nodeName ?? r.item?.nodeId ?? "—"}</> },
                { title: "نتیجه", key: "r", render: (r) => r.ok ? <Tag color="success">انجام شد</Tag> : <><Tag color="error">انجام نشد</Tag><span>{r.error}</span></> },
              ]} />
          </>
        )}
      </Modal>
    </div>
  );
}
