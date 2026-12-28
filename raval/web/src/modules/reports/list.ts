// Lists («فهرست»): a report spec without measures reads the rows themselves — its dimensions are the columns of every row —
// under the same access as any report, a page at a time on screen (server: QuerySpec.IsList, ListPage).
import type { DatasetInfo, QueryResult, QuerySpec } from "./api";

/** The most columns a list has (the server's QueryCompiler.MaxColumns). */
export const MAX_COLUMNS = 20;

/** Rows of a list's page on screen (the server's ListPage.DefaultSize). */
export const PAGE_SIZE = 50;

/** A list: no measures. */
export const isList = (spec: Pick<QuerySpec, "measures">) => spec.measures.length === 0;

/** The columns a list of the dataset starts with: its own (the server's choice), else its first fields that tell rows apart
 * and its date. */
export function defaultColumns(ds: DatasetInfo): string[] {
  const has = (k: string) => ds.fields.some((f) => f.key === k);
  const own = (ds.listFields ?? []).filter(has);
  if (own.length) return own;
  const keys = ds.fields.filter((f) => f.dimension && f.type !== "date" && !f.key.startsWith("_")).slice(0, 5).map((f) => f.key);
  if (ds.defaultTime && has(ds.defaultTime) && !keys.includes(ds.defaultTime)) keys.push(ds.defaultTime);
  return keys;
}

/** The same rows as a list: the spec's dataset, filters, period and RQL; its groupings by a field as the columns (else the
 * dataset's own) — an org unit opened under one keeps to its tree, each row with its own unit —; nothing of figures (comparison,
 * «سایر», chart, a condition on measures). */
export function toList(spec: QuerySpec, ds: DatasetInfo | undefined): QuerySpec {
  const own = spec.dimensions.filter((d) => !d.bucket).map((d) => (d.under ? { field: d.field, under: d.under } : { field: d.field }));
  const columns = own.length ? own : ds ? defaultColumns(ds).map((field) => ({ field })) : [];
  // a condition on measures goes with them
  const { having: _having, ...rest } = spec;
  return { ...rest, measures: [], dimensions: columns, sort: [], compare: null, others: false, chart: null };
}

/** The same rows counted: by the first column that groups (none when no column does). */
export function toAggregate(spec: QuerySpec, ds: DatasetInfo | undefined): QuerySpec {
  const by = spec.dimensions
    .map((d) => ds?.fields.find((f) => f.key === d.field))
    .find((f) => !!f && f.dimension && !f.highCardinality && f.type !== "multi");
  return {
    ...spec, measures: [{ agg: "count" }], sort: [], limit: null, chart: null,
    dimensions: by ? [{ field: by.key, bucket: by.buckets.length ? "jalali_month" : null }] : [],
  };
}

/** A list's columns changed (reordered, replaced, removed): its sorts keep to the columns it still has. */
export function withColumns(spec: QuerySpec, fields: string[]): QuerySpec {
  return { ...spec, dimensions: fields.map((field) => ({ field })), sort: (spec.sort ?? []).filter((s) => fields.includes(s.by)) };
}

/** Moves a column one place (-1 before, +1 after). */
export function moveColumn(fields: string[], i: number, by: -1 | 1): string[] {
  const j = i + by;
  if (j < 0 || j >= fields.length) return fields;
  const next = [...fields];
  [next[i], next[j]] = [next[j], next[i]];
  return next;
}

/** Where a page of a list is, for a table's pager (null for a result that is no page of a list). */
export function listPaging(result: QueryResult): { current: number; pageSize: number; total: number } | null {
  if (result.total == null || result.pageSize == null || result.pageSize <= 0) return null;
  return { current: Math.floor((result.offset ?? 0) / result.pageSize) + 1, pageSize: result.pageSize, total: result.total };
}

/** The page a pager asks for (1-based) as the rows it reads. */
export const pageOf = (page: number, pageSize: number) => ({ offset: Math.max(0, (page - 1) * pageSize), pageSize });
