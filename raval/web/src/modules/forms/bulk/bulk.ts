// Bulk changes to records (server: Modules/Forms/BulkEndpoints.cs, Services/BulkOps.cs; docs/spec/WORK.md §F): what the
// person chose on the records page or the board, the requests, and the operation's progress and report as the page
// shows them. The server applies the change to each record through the path of a single change and decides again.
import { api } from "@/app/api";
import { faNum } from "@/lib/persian";
import { downloadPost } from "@/modules/reports/api";
import type { BaseQuery } from "../views/types";

/** upgrade: move to the current version of the form (../upgrade), with a mapping of fields and values for the new ones */
export type BulkAction = "set" | "comment" | "watch" | "unwatch" | "delete" | "upgrade";
export type BulkStatus = "queued" | "running" | "done" | "cancelled" | "failed";
export type BulkItemStatus = "done" | "unchanged" | "failed" | "skipped" | "pending";

/** Records one operation reaches at most (the server refuses a larger selection: BulkOps.MaxRecords). */
export const MAX_RECORDS = 5000;

/** A query of the records page (the board adds one column, and one lane, of its field). */
export interface BulkQuery extends BaseQuery {
  group?: { field: string; lane?: string | null; values?: (string | null)[]; lanes?: (string | null)[] };
}

/** What the person chose: records one by one, with the version they saw, or every record a query of the page matches. */
export type BulkSelection =
  | { kind: "ids"; records: { id: string; version: number }[] }
  | { kind: "query"; query: BulkQuery; count: number };

export interface BulkOp {
  id: string;
  formId: string;
  action: BulkAction;
  status: BulkStatus;
  /** why it stopped (failed), in Persian */
  error?: string | null;
  total: number;
  processed: number;
  succeeded: number;
  unchanged: number;
  failed: number;
  skipped: number;
  cancelRequested: boolean;
  selection: "ids" | "query";
  /** set: the fields and the values given, as the person reads them (upgrade: the version, «$formVersion», then the fields
   *  the mapping and the values fill) */
  changes: { key: string; label: string; value: string }[];
  comment?: string | null;
  createdAt: string;
  startedAt?: string | null;
  finishedAt?: string | null;
}

export interface BulkItem {
  seq: number;
  recordId: string;
  status: BulkItemStatus;
  /** why it failed or was not done, in Persian */
  message?: string | null;
  version?: number | null;
  at?: string | null;
  /** whether the person can read the record now: only then its number and title */
  readable: boolean;
  number?: string | null;
  title?: string | null;
  /** in the recycle bin */
  deleted: boolean;
}

export interface BulkItems {
  items: BulkItem[];
  total: number;
  page: number;
  pageSize: number;
}

export const STATUS_TEXT: Record<BulkStatus, string> = {
  queued: "در صف", running: "در حال انجام", done: "پایان یافت", cancelled: "لغو شد", failed: "متوقف شد",
};
export const STATUS_COLOR: Record<BulkStatus, string> = { queued: "default", running: "processing", done: "success", cancelled: "warning", failed: "error" };
export const ITEM_TEXT: Record<BulkItemStatus, string> = {
  done: "انجام شد", unchanged: "بدون تغییر", failed: "ناموفق", skipped: "انجام نشد", pending: "در انتظار",
};
export const ITEM_COLOR: Record<BulkItemStatus, string> = { done: "success", unchanged: "default", failed: "error", skipped: "warning", pending: "processing" };

export const selectionSize = (s: BulkSelection) => (s.kind === "ids" ? s.records.length : s.count);

/** What an action takes besides the records: set the fields, comment the text, upgrade the mapping and the values. */
export interface BulkExtra {
  set?: Record<string, unknown>;
  comment?: string;
  mapping?: { from: string; to: string }[];
  values?: Record<string, unknown>;
}

/** The body of POST /records/bulk. */
export function bulkBody(selection: BulkSelection, action: BulkAction, extra: BulkExtra = {}) {
  return {
    action,
    ...(selection.kind === "ids" ? { records: selection.records } : { query: selection.query }),
    ...(extra.set ? { set: extra.set } : {}),
    ...(extra.comment !== undefined ? { comment: extra.comment } : {}),
    ...(extra.mapping?.length ? { mapping: extra.mapping } : {}),
    ...(extra.values && Object.keys(extra.values).length ? { values: extra.values } : {}),
  };
}

export const startBulk = (formId: string, body: ReturnType<typeof bulkBody>) => api.post<BulkOp>(`/forms/${formId}/records/bulk`, body);
export const getBulk = (formId: string, bulkId: string) => api.get<BulkOp>(`/forms/${formId}/records/bulk/${bulkId}`);
export const myBulks = (formId: string) => api.get<BulkOp[]>(`/forms/${formId}/records/bulk`);
export const cancelBulk = (formId: string, bulkId: string) => api.post<BulkOp>(`/forms/${formId}/records/bulk/${bulkId}/cancel`);
export const bulkItems = (formId: string, bulkId: string, status: BulkItemStatus | "all", page: number, pageSize = 20) =>
  api.get<BulkItems>(`/forms/${formId}/records/bulk/${bulkId}/items`, { status: status === "all" ? undefined : status, page, pageSize });

/** The chosen records (within the page's query, so its view's columns and sort) or all it matches, as Excel or CSV. */
export function exportSelection(formId: string, selection: BulkSelection, query: BulkQuery, format: "xlsx" | "csv") {
  const body = selection.kind === "ids"
    ? { format, query, ids: selection.records.map((r) => r.id) }
    : { format, query: selection.query };
  return downloadPost(`/forms/${formId}/records/export`, body, `records.${format}`);
}

/** Whether the operation is still under way (its page follows it). */
export const isOpen = (op: Pick<BulkOp, "status">) => op.status === "queued" || op.status === "running";

export const percent = (op: Pick<BulkOp, "processed" | "total">) => (op.total > 0 ? Math.min(100, Math.floor((op.processed * 100) / op.total)) : 0);

/** «تغییر «وضعیت» به «تأییدشده»», «افزودن نظر», «حذف» … */
export function actionText(op: Pick<BulkOp, "action" | "changes">): string {
  switch (op.action) {
    case "set":
      return op.changes.length
        ? "تغییر " + op.changes.map((c) => `«${c.label}» به «${c.value}»`).join("، ")
        : "تغییر فیلدها";
    case "comment": return "افزودن نظر";
    case "watch": return "دنبال کردن";
    case "unwatch": return "دنبال نکردن";
    case "delete": return "حذف";
    case "upgrade": {
      const to = op.changes.find((c) => c.key === "$formVersion")?.value;
      return to ? `انتقال به نسخهٔ ${to} فرم` : "انتقال به نسخهٔ فعلی فرم";
    }
  }
}

/** «۴۸ رکورد انجام شد، ۲ ناموفق.» (the server's own summary: BulkOps.OutcomeText) */
export function outcomeText(op: Pick<BulkOp, "succeeded" | "unchanged" | "failed" | "skipped">): string {
  const parts = [`${faNum(op.succeeded)} رکورد انجام شد`];
  if (op.unchanged > 0) parts.push(`${faNum(op.unchanged)} بدون تغییر`);
  if (op.failed > 0) parts.push(`${faNum(op.failed)} ناموفق`);
  if (op.skipped > 0) parts.push(`${faNum(op.skipped)} انجام نشد`);
  return parts.join("، ") + ".";
}

/** The part of the report a finished operation opens with: what failed, else what was not done, else everything. */
export const firstFilter = (op: Pick<BulkOp, "failed" | "skipped">): BulkItemStatus | "all" =>
  op.failed > 0 ? "failed" : op.skipped > 0 ? "skipped" : "all";

// ------------------------------------------------------------------------------------------ the table's selection

/**
 * The rows chosen on the records table: id → the version the person saw. `keys` is what the table now holds as chosen
 * (AntD's rowSelection, other pages' rows included); a row chosen here takes its version from the page's records, one
 * chosen earlier keeps the version it was chosen with.
 */
export function pickRows(prev: ReadonlyMap<string, number>, keys: readonly (string | number | bigint)[], page: readonly { id: string; version: number }[]): Map<string, number> {
  const next = new Map<string, number>();
  for (const k of keys) {
    const id = String(k);
    const version = prev.get(id) ?? page.find((r) => r.id === id)?.version;
    if (version !== undefined) next.set(id, version);
  }
  return next;
}

/** The selection the bulk menu acts on: every record the query matches, or the rows chosen one by one (null: nothing). */
export function tableSelection(picked: ReadonlyMap<string, number>, all: boolean, query: BulkQuery, total: number): BulkSelection | null {
  if (all) return { kind: "query", query, count: total };
  if (picked.size === 0) return null;
  return { kind: "ids", records: [...picked].map(([id, version]) => ({ id, version })) };
}

/** «انتخاب همهٔ N رکورد»: offered once every row of the page is chosen and the query matches more than the page shows. */
export function offerAll(picked: ReadonlyMap<string, number>, all: boolean, page: readonly { id: string }[], total: number): boolean {
  return !all && page.length > 0 && total > page.length && page.every((r) => picked.has(r.id));
}
