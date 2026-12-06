// Lists («فهرست ردیف‌ها»): the same rows as figures, their columns and order, and where a page of them is.
// Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { DatasetInfo, FieldInfo, QueryResult, QuerySpec } from "./api";
import { defaultColumns, isList, listPaging, moveColumn, pageOf, toAggregate, toList, withColumns } from "./list";

const field = (key: string, type: string, more: Partial<FieldInfo> = {}): FieldInfo => ({
  key, label: key, type, dimension: true, measure: false, filterable: true, aggs: ["count"], buckets: [], sensitive: false, masked: false,
  highCardinality: false, ...more,
});

const loans: DatasetInfo = {
  key: "form:loan", label: "درخواست وام", noun: "درخواست وام", group: "form", canExport: true, defaultTime: "createdAt",
  fields: [
    field("_number", "text", { highCardinality: true }),
    field("amount", "number", { dimension: false, measure: true, aggs: ["count", "sum"] }),
    field("customer", "text", { highCardinality: true }),
    field("tags", "multi"),
    field("branch", "select"),
    field("createdAt", "date", { buckets: ["jalali_month"] }),
  ],
};

const result = (more: Partial<QueryResult>): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست", columns: [], rows: [], totals: {},
  truncated: false, cached: false, elapsedMs: 1, warnings: [], ...more,
});

describe("a list of rows", () => {
  it("is a spec without measures", () => {
    expect(isList({ measures: [] })).toBe(true);
    expect(isList({ measures: [{ agg: "count" }] })).toBe(false);
  });

  it("starts with the dataset's own columns, else its first fields that tell rows apart and its date", () => {
    expect(defaultColumns({ ...loans, listFields: ["_number", "branch", "gone", "amount"] })).toEqual(["_number", "branch", "amount"]);
    expect(defaultColumns(loans)).toEqual(["customer", "tags", "branch", "createdAt"]);
  });

  it("keeps the dataset, filters, period and RQL of the figures it replaces, their groupings by a field its columns", () => {
    const figures: QuerySpec = {
      dataset: "form:loan", measures: [{ agg: "sum", field: "amount" }],
      dimensions: [{ field: "createdAt", bucket: "jalali_month" }, { field: "branch" }],
      filters: [{ field: "amount", op: "gt", value: 5 }], timeRange: { preset: "this_year" }, rql: "مبلغ > 5",
      sort: [{ by: "m0", dir: "desc" }], limit: 10, compare: "previous_period", others: true, chart: "bar",
    };
    expect(toList(figures, loans)).toEqual({
      dataset: "form:loan", measures: [], dimensions: [{ field: "branch" }],
      filters: [{ field: "amount", op: "gt", value: 5 }], timeRange: { preset: "this_year" }, rql: "مبلغ > 5",
      sort: [], limit: 10, compare: null, others: false, chart: null,
    });
    // figures of every row (no grouping by a field): the dataset's own columns
    expect(toList({ dataset: "form:loan", measures: [{ agg: "count" }], dimensions: [] }, { ...loans, listFields: ["_number", "amount"] }).dimensions)
      .toEqual([{ field: "_number" }, { field: "amount" }]);
  });

  it("becomes figures again: rows counted by the first column that groups them", () => {
    const list: QuerySpec = {
      dataset: "form:loan", measures: [], dimensions: [{ field: "customer" }, { field: "tags" }, { field: "createdAt" }, { field: "branch" }],
      sort: [{ by: "customer", dir: "asc" }], limit: 30, rql: "مبلغ > 5",
    };
    // a field of many values and a list field group nothing; a date is grouped by month
    expect(toAggregate(list, loans)).toEqual({
      dataset: "form:loan", measures: [{ agg: "count" }], dimensions: [{ field: "createdAt", bucket: "jalali_month" }],
      sort: [], limit: null, chart: null, rql: "مبلغ > 5",
    });
    expect(toAggregate({ ...list, dimensions: [{ field: "customer" }] }, loans).dimensions).toEqual([]);
  });

  it("keeps its sorts to the columns it still has, and moves a column one place at a time", () => {
    const list: QuerySpec = { dataset: "form:loan", measures: [], dimensions: [{ field: "branch" }, { field: "amount" }],
      sort: [{ by: "amount", dir: "desc" }, { by: "branch", dir: "asc" }] };
    expect(withColumns(list, ["branch", "customer"])).toEqual({ ...list, dimensions: [{ field: "branch" }, { field: "customer" }],
      sort: [{ by: "branch", dir: "asc" }] });
    expect(moveColumn(["a", "b", "c"], 0, 1)).toEqual(["b", "a", "c"]);
    expect(moveColumn(["a", "b", "c"], 2, -1)).toEqual(["a", "c", "b"]);
    expect(moveColumn(["a", "b", "c"], 0, -1)).toEqual(["a", "b", "c"]);
    expect(moveColumn(["a", "b", "c"], 2, 1)).toEqual(["a", "b", "c"]);
  });

  it("is a page for the table's pager only when the server read a page", () => {
    expect(listPaging(result({ total: 120, offset: 50, pageSize: 50 }))).toEqual({ current: 2, pageSize: 50, total: 120 });
    expect(listPaging(result({ total: 120, pageSize: 50 }))).toEqual({ current: 1, pageSize: 50, total: 120 });
    // a whole list (an export, a schedule) and figures are no page
    expect(listPaging(result({ total: 120 }))).toBeNull();
    expect(listPaging(result({}))).toBeNull();
    expect(pageOf(3, 50)).toEqual({ offset: 100, pageSize: 50 });
    expect(pageOf(0, 50)).toEqual({ offset: 0, pageSize: 50 });
  });
});
