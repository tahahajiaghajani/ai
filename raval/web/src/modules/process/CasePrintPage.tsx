// «نسخهٔ چاپی پرونده»: the case file as a bank files it — letterhead, case number and Jalali dates, the step's form as the
// person may read it, the steps, the initials and signatures with the seal of the data they were given over, the history
// and the files. The server audits every opening of it as a printout.
import type { ReactNode } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Space, Spin } from "antd";
import { PrinterOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { exprScope, fieldMode, showsAny } from "@/components/forms/FormRenderer";
import { formatValue } from "@/components/forms/format";
import { isContainer, type Component, type FieldComponent, type FieldStates } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { CaseFile, TimelineEntry } from "./api";
import { ACTION_LABEL, CaseNumber, INSTANCE_STATUS, NODE_LABEL, SIGN_METHOD, SealText, TASK_KIND, TASK_STATUS, outcomeText } from "./shared";

const LTR_TYPES = ["nationalCode", "sheba", "card", "mobile", "postalCode", "legalId"];

export function CasePrintPage() {
  const { id } = useParams();
  const [params] = useSearchParams();
  const taskId = params.get("taskId") ?? undefined;
  const nav = useNavigate();
  const { me } = useAuth();
  // every opening is audited as a printout: read once, not again when the window regains focus
  const q = useQuery({
    queryKey: ["case-file", id, taskId],
    queryFn: () => api.get<CaseFile>(`/instances/${id}/print`, { taskId }),
    staleTime: Infinity, gcTime: 0, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false,
  });
  if (q.isLoading) return <div className="page"><Spin /></div>;
  if (q.error || !q.data) return <div className="page"><Alert type="error" title={errorMessage(q.error)} /></div>;
  const f = q.data;
  const i = f.instance;
  const people = (name?: string | null, forName?: string | null) => (name ? <>{name}{forName && <span className="muted"> (به جانشینی از {forName})</span>}</> : "—");

  return (
    <div className="page raval-print">
      <div className="raval-print-head">
        <div>
          <div style={{ fontWeight: 700, fontSize: 18 }}>{me.org.name}</div>
          <div style={{ fontSize: 16 }}>{i.process.name}</div>
          {i.title && i.title !== i.process.name && <div>{i.title}</div>}
        </div>
        <div style={{ fontSize: 13 }}>
          <div>شمارهٔ پرونده: <CaseNumber value={i.number} /></div>
          <div>آغاز: {formatJalali(i.startedAt, true)}</div>
          {i.endedAt && <div>پایان: {formatJalali(i.endedAt, true)}</div>}
          <div>وضعیت: {INSTANCE_STATUS[i.status]?.label ?? i.status}</div>
        </div>
      </div>
      <table className="raval-print-table">
        <tbody>
          <tr><th style={{ width: "25%" }}>آغازگر</th><td>{i.initiatorName ?? "—"}</td></tr>
          {i.businessKey && <tr><th>شناسهٔ کسب‌وکار</th><td><bdi dir="ltr">{i.businessKey}</bdi></td></tr>}
          {i.dueAt && <tr><th>مهلت پرونده</th><td>{formatJalali(i.dueAt, true)}</td></tr>}
          {i.endReason && <tr><th>علت پایان</th><td>{i.endReason}</td></tr>}
        </tbody>
      </table>

      {f.form && (
        <section>
          <h4>فرم — {f.form.taskName}</h4>
          {f.form.schema
            ? <PrintFields list={f.form.schema.components} data={f.form.data ?? {}} scope={exprScope(f.form.schema, f.form.data ?? {})} states={f.form.fieldStates ?? undefined} />
            : <KeyValues data={f.form.data ?? {}} />}
        </section>
      )}
      {!f.form && f.variables && Object.keys(f.variables).length > 0 && (
        <section>
          <h4>دادهٔ پرونده</h4>
          <KeyValues data={f.variables} />
        </section>
      )}

      <section>
        <h4>مرحله‌ها</h4>
        <table className="raval-print-table">
          <thead><tr><th>#</th><th>مرحله</th><th>انجام‌دهنده</th><th>رسیدن</th><th>انجام</th><th>نتیجه</th><th>توضیح</th></tr></thead>
          <tbody>
            {f.tasks.map((t, n) => (
              <tr key={t.id}>
                <td>{faNum(n + 1)}</td>
                <td>{t.name}{t.kind !== "user" && <span className="muted"> ({TASK_KIND[t.kind] ?? t.kind})</span>}</td>
                <td>{people(t.completedByName ?? t.assigneeName, t.onBehalfOfName)}</td>
                <td>{formatJalali(t.createdAt, true)}</td>
                <td>{t.completedAt ? formatJalali(t.completedAt, true) : TASK_STATUS[t.status]?.label ?? t.status}</td>
                <td>{outcomeText(t.outcome, t.outcomeLabel)}</td>
                <td style={{ whiteSpace: "pre-wrap" }}>{t.comment}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>

      <section>
        <h4>پاراف و امضا</h4>
        {f.signatures.length === 0 ? <div className="muted">پاراف یا امضایی ثبت نشده است.</div> : (
          <table className="raval-print-table raval-signatures">
            <thead><tr><th>مرحله</th><th>نوع</th><th>نام</th><th>زمان</th><th>تأیید هویت</th><th>اثر داده (HMAC-SHA-256)</th><th>یادداشت</th></tr></thead>
            <tbody>
              {f.signatures.map((s) => (
                <tr key={s.id}>
                  <td>{s.step ?? "—"}</td>
                  <td>{ACTION_LABEL[s.action] ?? s.action}{s.bulk && <span className="muted"> (گروهی)</span>}</td>
                  <td>{people(s.actorName, s.onBehalfOfName)}</td>
                  <td>{formatJalali(s.at, true)}</td>
                  <td>{s.method ? SIGN_METHOD[s.method] ?? s.method : "—"}</td>
                  <td><SealText seal={s.seal} full /></td>
                  <td style={{ whiteSpace: "pre-wrap" }}>{s.note}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <section>
        <h4>سوابق</h4>
        <table className="raval-print-table">
          <thead><tr><th style={{ width: "18%" }}>زمان</th><th>رویداد</th><th>انجام‌دهنده</th><th>هامش و توضیح</th></tr></thead>
          <tbody>
            {f.history.map((e) => (
              <tr key={e.type + e.key}>
                <td>{formatJalali(e.at, true)}</td>
                <td>{eventText(e)}</td>
                <td>{people(e.actorName, e.onBehalfOfName)}</td>
                <td style={{ whiteSpace: "pre-wrap" }}>{e.note}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>

      {f.attachments.length > 0 && (
        <section>
          <h4>پیوست‌ها</h4>
          <table className="raval-print-table">
            <thead><tr><th>نام</th><th>بارگذاری</th><th>زمان</th></tr></thead>
            <tbody>
              {f.attachments.map((a) => (
                <tr key={a.id}><td>{a.name}</td><td>{a.uploadedByName ?? "—"}</td><td>{formatJalali(a.createdAt, true)}</td></tr>
              ))}
            </tbody>
          </table>
        </section>
      )}

      <div className="raval-print-foot">چاپ: {f.printedBy ?? "—"} · {formatJalali(f.printedAt, true)}</div>
      <Space className="no-print" style={{ marginTop: 16 }}>
        <Button type="primary" icon={<PrinterOutlined />} onClick={() => window.print()}>چاپ</Button>
        <Button onClick={() => nav(-1)}>بازگشت</Button>
      </Space>
    </div>
  );
}

/** One line of the history: the step and its outcome, the kartable action and where it went, or a comment. */
export function eventText(e: TimelineEntry): ReactNode {
  if (e.type === "activity") {
    const kind = NODE_LABEL[e.nodeType ?? ""] ?? "مرحله";
    const outcome = e.outcome === "cancelled" ? "لغو شد" : outcomeText(e.outcome, e.outcomeLabel);
    return <>{e.nodeName ?? kind} <span className="muted">({kind})</span>{outcome && <> — {outcome}</>}{!e.endedAt && <> — در جریان</>}</>;
  }
  if (e.type === "comment") return <>نظر{e.taskName && <span className="muted"> — {e.taskName}</span>}</>;
  const label = ACTION_LABEL[e.action ?? ""] ?? e.action;
  const to = e.action === "return" && e.data?.step ? `«${e.data.step}»${e.data.targetName ? ` (${e.data.targetName})` : ""}` : e.targetName ?? e.data?.targetName;
  return <>{label}{to && <> به {to}</>}{e.taskName && <span className="muted"> — {e.taskName}</span>}</>;
}

const cellValue = (f: FieldComponent | undefined, v: unknown) => {
  if (f?.type === "signature" || f?.type === "image") {
    const blob = (v as any)?.id;
    return blob ? <img src={api.fileUrl(blob)} alt={f.label} style={{ maxHeight: 100 }} /> : "";
  }
  return <span className={f && LTR_TYPES.includes(f.type) ? "ltr" : undefined} style={{ whiteSpace: "pre-wrap" }}>{formatValue(f, v)}</span>;
};

/** The form's fields in its order (sections as headings), those this step or the person may not see left out. */
function PrintFields({ list, data, scope, states }: { list: Component[]; data: Record<string, any>; scope: Record<string, any>; states?: FieldStates }) {
  const rows: ReactNode[] = [];
  let pending: FieldComponent[] = [];
  const flush = () => {
    if (pending.length === 0) return;
    const fields = pending;
    pending = [];
    rows.push(
      <table key={"t" + rows.length} className="raval-print-table">
        <tbody>
          {fields.map((f) => (
            <tr key={f.key}>
              <th style={{ width: "30%" }}>{f.label}</th>
              <td>{f.type === "grid" ? <GridPrint f={f} rows={Array.isArray(data[f.key]) ? data[f.key] : []} /> : cellValue(f, data[f.key])}</td>
            </tr>
          ))}
        </tbody>
      </table>,
    );
  };
  // the server already left out what this step and the person may not read; a field the data no longer carries is not shown
  const shown = (f: FieldComponent) => f.type !== "divider" && f.type !== "html" && fieldMode(f, scope, states, true).visible && f.key in data;
  for (const c of list) {
    if (isContainer(c)) {
      if (!showsAny([c], scope, shown)) continue;
      flush();
      const children: Component[] = c.type === "section" ? c.components ?? [] : c.type === "columns" ? (c.columns ?? []).flatMap((col) => col.components ?? []) : (c.tabs ?? []).flatMap((t) => t.components ?? []);
      rows.push(
        <div key={c.key}>
          {c.type === "section" && c.label && <h5 style={{ margin: "8px 0 4px" }}>{c.label}</h5>}
          <PrintFields list={children} data={data} scope={scope} states={states} />
        </div>,
      );
      continue;
    }
    const f = c as FieldComponent;
    if (f.type === "divider" || f.type === "html") { flush(); continue; }
    if (shown(f)) pending.push(f);
  }
  flush();
  return <>{rows}</>;
}

function GridPrint({ f, rows }: { f: FieldComponent; rows: any[] }) {
  const cols = (f.components ?? []).filter((c) => c.type !== "hidden");
  if (rows.length === 0) return null;
  return (
    <table className="raval-print-table">
      <thead><tr>{cols.map((c) => <th key={c.key}>{c.label}</th>)}</tr></thead>
      <tbody>
        {rows.map((r, n) => <tr key={n}>{cols.map((c) => <td key={c.key}>{cellValue(c, r?.[c.key])}</td>)}</tr>)}
      </tbody>
    </table>
  );
}

/** Case data without a form to read it by: name and value. */
function KeyValues({ data }: { data: Record<string, any> }) {
  const entries = Object.entries(data).filter(([k]) => k !== "tasks" && k !== "outcome");
  if (entries.length === 0) return <div className="muted">داده‌ای نیست.</div>;
  return (
    <table className="raval-print-table">
      <tbody>
        {entries.map(([k, v]) => (
          <tr key={k}><th style={{ width: "30%" }}><bdi dir="ltr">{k}</bdi></th><td style={{ whiteSpace: "pre-wrap" }}>{v === null || v === undefined ? "" : typeof v === "object" ? JSON.stringify(v) : String(v)}</td></tr>
        ))}
      </tbody>
    </table>
  );
}
