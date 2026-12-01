import { useEffect, useRef } from "react";
import { useParams } from "react-router";
import { Alert, Button, Space, Spin, Table } from "antd";
import { PrinterOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { exprScope, fieldMode } from "@/components/forms/FormRenderer";
import { formatValue } from "@/components/forms/format";
import { isContainer, STATUS_LABELS, type Component, type FieldComponent } from "@/components/forms/schema";
import { tryEval } from "@/lib/expr";
import { formatJalali } from "@/lib/jalali";
import type { RecordView } from "./api";

/** Print view of a record ("text mode"): letterhead, number, Jalali dates and every visible field; printing is audited. */
export function PrintPage() {
  const { id, rid } = useParams();
  const { me } = useAuth();
  const view = useQuery({ queryKey: ["record", rid], queryFn: () => api.get<RecordView>(`/forms/${id}/records/${rid}`) });
  const printed = useRef(false);
  useEffect(() => {
    if (!view.data || printed.current) return;
    printed.current = true;
    api.post(`/forms/${id}/records/${rid}/printed`).catch(() => undefined).finally(() => setTimeout(() => window.print(), 300));
  }, [view.data, id, rid]);
  if (view.isLoading) return <div className="page"><Spin /></div>;
  if (view.error) return <div className="page"><Alert type="error" title={errorMessage(view.error)} /></div>;
  const v = view.data!;
  const r = v.record;
  const scope = exprScope(v.schema, r.data);
  return (
    <div className="page print-page" style={{ maxWidth: 900, margin: "0 auto", background: "#fff" }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-start", borderBottom: "2px solid #1f4e8c", paddingBottom: 8, marginBottom: 16 }}>
        <div>
          <div style={{ fontWeight: 700, fontSize: 18 }}>{me.org.name}</div>
          <div style={{ fontSize: 16 }}>{v.form.title}</div>
        </div>
        <div style={{ textAlign: "left", fontSize: 13 }}>
          {r.number && <div>شماره: <span className="ltr">{r.number}</span></div>}
          <div>تاریخ: {formatJalali(r.submittedAt ?? r.createdAt, true)}</div>
          <div>وضعیت: {STATUS_LABELS[r.status]}</div>
        </div>
      </div>
      {r.title && <h3 style={{ marginTop: 0 }}>{r.title}</h3>}
      <PrintNodes list={v.schema.components} data={r.data} scope={scope} view={v} />
      <div style={{ marginTop: 24, fontSize: 12, color: "#666", borderTop: "1px solid #ddd", paddingTop: 8 }}>
        ثبت‌کننده: {r.createdByName ?? "—"} · چاپ: {me.user.displayName} · {formatJalali(new Date(), true)}
      </div>
      <Space className="no-print" style={{ marginTop: 16 }}>
        <Button type="primary" icon={<PrinterOutlined />} onClick={() => window.print()}>چاپ</Button>
        <Button onClick={() => window.close()}>بستن</Button>
      </Space>
    </div>
  );
}

const cell: React.CSSProperties = { border: "1px solid #d9d9d9", padding: "6px 10px", verticalAlign: "top" };

function PrintNodes({ list, data, scope, view }: { list: Component[]; data: Record<string, any>; scope: Record<string, any>; view: RecordView }) {
  const rows: React.ReactNode[] = [];
  let pending: FieldComponent[] = [];
  const flush = () => {
    if (pending.length === 0) return;
    const fields = pending;
    pending = [];
    rows.push(
      <table key={"t" + rows.length} style={{ width: "100%", borderCollapse: "collapse", marginBottom: 12 }}>
        <tbody>
          {fields.map((f) => (
            <tr key={f.key}>
              <th style={{ ...cell, width: "30%", background: "#fafafa", fontWeight: 600, textAlign: "start" }}>{f.label}</th>
              <td style={cell}>
                {f.type === "grid" ? <GridPrint f={f} rows={Array.isArray(data[f.key]) ? data[f.key] : []} />
                  : f.type === "signature" || f.type === "image" ? (data[f.key]?.id ? <img src={api.fileUrl(data[f.key].id)} alt={f.label} style={{ maxHeight: 120 }} /> : "")
                  : <span className={["nationalCode", "sheba", "card", "mobile", "postalCode", "legalId"].includes(f.type) ? "ltr" : undefined} style={{ whiteSpace: "pre-wrap" }}>{formatValue(f, data[f.key])}</span>}
              </td>
            </tr>
          ))}
        </tbody>
      </table>,
    );
  };
  for (const c of list) {
    if (isContainer(c)) {
      if (c.visibleIf && c.visibleIf.trim() && !tryEval(c.visibleIf, scope, true)) continue;
      flush();
      const children: Component[] = c.type === "section" ? c.components ?? [] : c.type === "columns" ? (c.columns ?? []).flatMap((col) => col.components ?? []) : (c.tabs ?? []).flatMap((t) => t.components ?? []);
      rows.push(
        <div key={c.key} style={{ marginBottom: 8 }}>
          {c.type === "section" && c.label && <h4 style={{ margin: "8px 0" }}>{c.label}</h4>}
          <PrintNodes list={children} data={data} scope={scope} view={view} />
        </div>,
      );
      continue;
    }
    const f = c as FieldComponent;
    if (f.type === "divider") { flush(); rows.push(<hr key={f.key} />); continue; }
    if (f.type === "html") continue;
    if (!fieldMode(f, scope, view.fieldAccess, true).visible) continue;
    pending.push(f);
  }
  flush();
  return <>{rows}</>;
}

function GridPrint({ f, rows }: { f: FieldComponent; rows: any[] }) {
  const cols = (f.components ?? []).filter((c) => c.type !== "hidden");
  return (
    <Table size="small" pagination={false} rowKey="__row" dataSource={rows.map((r, i) => ({ ...(r ?? {}), __row: i }))}
      columns={cols.map((c) => ({ key: c.key, title: c.label, render: (_: unknown, row: any) => formatValue(c, row?.[c.key]) }))} />
  );
}
