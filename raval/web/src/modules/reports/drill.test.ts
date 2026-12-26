// Drilling into a report («جزئیات»): a click on a chart's mark, a table's row, a pivot's line or a tile picks its group, and the
// group becomes the spec of its details — its values as conditions (a time bucket as its period), grouped by the next level: a
// finer bucket, the units under a unit, the report's drill path, its next grouping —, or of its rows for the records or cases list.
// Run: npx vitest run src/modules/reports/drill.test.ts
import { describe, expect, it } from "vitest";
import type { DatasetInfo, FieldInfo, QueryResult, QuerySpec, ResultColumn, Row } from "./api";
import { pivotModel } from "./charts/pivot";
import {
  bucketDays, drillChoices, drillDown, drillList, drillRows, drillTargetUrl, measureRows, nextLevel, pivotPoint, pointLabel, pointOf, rowPoint,
  sameRows, wholePoint, type DrillPoint,
} from "./drill";

const DATE_BUCKETS = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year", "hour", "weekday", "month_of_year"];
const field = (key: string, label: string, type: string, extra: Partial<FieldInfo> = {}): FieldInfo => ({
  key, label, type, dimension: type !== "number" && type !== "date", measure: type === "number", filterable: true, aggs: [],
  buckets: type === "date" ? DATE_BUCKETS : [], sensitive: false, masked: false, highCardinality: false, ...extra,
});

// loan requests: registered and decided dates, branch, type, decision, unit, tags, amount, a masked national id and a number
const ds: DatasetInfo = {
  key: "form:loan", label: "درخواست وام", noun: "درخواست", group: "form", defaultTime: "$createdAt", unitField: "$unit", canExport: true,
  fields: [
    field("$createdAt", "تاریخ ثبت", "date"),
    field("decidedAt", "تاریخ تصمیم", "date"),
    field("branch", "شعبه", "select"),
    field("loanType", "نوع وام", "select"),
    field("decision", "نتیجه", "select"),
    field("$unit", "واحد", "unit"),
    field("tags", "برچسب‌ها", "multi"),
    field("amount", "مبلغ", "number"),
    field("nid", "کد ملی", "text", { masked: true, sensitive: true }),
    field("$number", "شماره", "text", { highCardinality: true }),
  ],
};

const dim = (i: number, f: string, label: string, extra: Partial<ResultColumn> = {}): ResultColumn =>
  ({ key: `d${i}`, label, role: "dimension", type: "select", field: f, masked: false, ...extra });
const count: ResultColumn = { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false };
const result = (columns: ResultColumn[], rows: Row[], period?: QueryResult["period"]): QueryResult =>
  ({ dataset: ds.key, datasetLabel: ds.label, noun: ds.noun, columns, rows, truncated: false, cached: false, elapsedMs: 1, warnings: [], period });
const spec = (s: Partial<QuerySpec>): QuerySpec => ({ dataset: ds.key, dimensions: [], measures: [{ agg: "count" }], sort: [], ...s });

// 1405 in Tehran: from its first day's midnight to the next year's
const year1405 = { from: "2026-03-20T20:30:00Z", to: "2027-03-20T20:30:00Z", label: "۱۴۰۵" };
const month = dim(0, "$createdAt", "ماه ثبت", { type: "bucket", bucket: "jalali_month" });
const months = result([month, count], [
  { d0: "1405-06", d0Label: "شهریور ۱۴۰۵", m0: 4 },
  { d0: "1405-07", d0Label: "مهر ۱۴۰۵", m0: 12 },
], year1405);

describe("a click on a time bucket", () => {
  it("opens the month's days, the month as the report's period", () => {
    const s = spec({ dimensions: [{ field: "$createdAt", bucket: "jalali_month" }], timeRange: { jalaliYear: 1405 }, sort: [{ by: "m0", dir: "desc" }], limit: 5, others: true,
      having: { field: "m0", op: "gt", value: 1 } });
    const p = pointOf(months, "bar", { componentType: "series", seriesIndex: 0, dataIndex: 1, name: "مهر ۱۴۰۵" })!;
    expect(p.cells).toEqual([{ index: 0, field: "$createdAt", bucket: "jalali_month", values: ["1405-07"], label: "مهر ۱۴۰۵" }]);
    const level = drillDown(s, ds, p)!;
    expect(level).toMatchObject({ label: "مهر ۱۴۰۵", by: "روز", key: "$createdAt|day|" });
    // along time: in time order, every day — the condition on measures chose months, not days
    expect(level.spec).toEqual({
      dataset: ds.key, measures: [{ agg: "count" }], dimensions: [{ field: "$createdAt", bucket: "day" }],
      timeRange: { jalaliYear: 1405, jalaliMonth: 7 }, filters: null, sort: [], limit: null, others: false, chart: null,
    });
  });

  it("is only the part of the month inside the report's period at its edges", () => {
    // «۹۰ روز اخیر» began on 8 Mehr: Mehr is its first days
    const recent = { ...months, period: { from: "2026-09-30T10:00:00Z", to: "2026-12-29T10:00:00Z", label: "۹۰ روز اخیر" } };
    const p = rowPoint(recent, recent.rows[1])!;
    const level = drillDown(spec({ dimensions: [{ field: "$createdAt", bucket: "jalali_month" }], timeRange: { preset: "last_90_days" } }), ds, p)!;
    expect(level.spec.timeRange).toEqual({ preset: "custom", from: "2026-09-30T10:00:00Z", to: "2026-10-22T20:30:00Z" });
  });

  it("goes year to quarter to month, and a week to its days; the time field of the period stays", () => {
    const tr = { field: "decidedAt", preset: "all" };
    const years = result([dim(0, "decidedAt", "سال", { type: "bucket", bucket: "jalali_year" }), count], [{ d0: "1405", d0Label: "۱۴۰۵", m0: 9 }]);
    const y = drillDown(spec({ dimensions: [{ field: "decidedAt", bucket: "jalali_year" }], timeRange: tr }), ds, rowPoint(years, years.rows[0])!)!;
    expect(y.spec.dimensions).toEqual([{ field: "decidedAt", bucket: "jalali_quarter" }]);
    expect(y.spec.timeRange).toEqual({ field: "decidedAt", jalaliYear: 1405 });
    expect(y.by).toBe("فصل");

    const quarters = result([dim(0, "decidedAt", "فصل", { type: "bucket", bucket: "jalali_quarter" }), count], [{ d0: "1405-Q3", d0Label: "پاییز ۱۴۰۵", m0: 9 }]);
    const q = drillDown(y.spec, ds, rowPoint(quarters, quarters.rows[0])!)!;
    expect(q.spec.dimensions).toEqual([{ field: "decidedAt", bucket: "jalali_month" }]);
    expect(q.spec.timeRange).toEqual({ field: "decidedAt", jalaliYear: 1405, jalaliQuarter: 3 });

    // a week is keyed by its Saturday (4 Mehr 1405); its seven days, the last included
    const weeks = result([dim(0, "decidedAt", "هفته", { type: "bucket", bucket: "week" }), count], [{ d0: "1405-07-04", d0Label: "هفتهٔ ۴ مهر", m0: 3 }]);
    const w = drillDown(spec({ dimensions: [{ field: "decidedAt", bucket: "week" }], timeRange: tr }), ds, rowPoint(weeks, weeks.rows[0])!)!;
    expect(w.spec.dimensions).toEqual([{ field: "decidedAt", bucket: "day" }]);
    expect(w.spec.timeRange).toEqual({ field: "decidedAt", preset: "custom", from: "1405-07-04", to: "1405-07-10" });
    expect(bucketDays("jalali_month", "1405-12")).toEqual({ from: "1405-12-01", to: "1406-01-01", last: "1405-12-29", year: 1405, month: 12 });
  });

  it("of a date other than the period's is a condition on its days", () => {
    const decided = result([dim(0, "decidedAt", "ماه تصمیم", { type: "bucket", bucket: "jalali_month" }), count], [{ d0: "1405-07", d0Label: "مهر ۱۴۰۵", m0: 2 }]);
    const s = spec({ dimensions: [{ field: "decidedAt", bucket: "jalali_month" }], timeRange: { jalaliYear: 1405 }, filters: { field: "amount", op: "gt", value: 100 } });
    const level = drillDown(s, ds, rowPoint(decided, decided.rows[0])!)!;
    expect(level.spec.timeRange).toEqual({ jalaliYear: 1405 });
    expect(level.spec.filters).toEqual({ all: [
      { field: "amount", op: "gt", value: 100 },
      { field: "decidedAt", op: "gte", value: "1405-07-01" }, { field: "decidedAt", op: "lt", value: "1405-08-01" },
    ] });
  });

  it("is none for a bucket that is no period (an hour of every day)", () => {
    const hours = result([dim(0, "$createdAt", "ساعت", { type: "bucket", bucket: "hour" }), count], [{ d0: 9, d0Label: "۹", m0: 2 }]);
    expect(rowPoint(hours, hours.rows[0])).toBeNull();
  });
});

describe("a click on a group", () => {
  const two = result([dim(0, "branch", "شعبه"), dim(1, "loanType", "نوع وام"), count], [
    { d0: "thr", d0Label: "تهران", d1: "home", d1Label: "مسکن", m0: 5 },
    { d0: "thr", d0Label: "تهران", d1: "car", d1Label: "خودرو", m0: 3 },
    { d0: "isf", d0Label: "اصفهان", d1: "home", d1Label: "مسکن", m0: 2 },
  ]);

  it("of a bar's series fixes both groupings and goes along the drill path", () => {
    const s = spec({ dimensions: [{ field: "branch" }, { field: "loanType" }], drill: ["decision"], filters: { field: "amount", op: "gt", value: 100 },
      sort: [{ by: "m0", dir: "desc" }, { by: "d0", dir: "asc" }], limit: 10 });
    const p = pointOf(two, "stacked", { componentType: "series", dataIndex: 0, seriesIndex: 1, seriesName: "خودرو" })!;
    expect(p.cells.map((c) => [c.field, c.values])).toEqual([["branch", ["thr"]], ["loanType", ["car"]]]);
    expect(pointLabel(p)).toBe("تهران · خودرو");
    const level = drillDown(s, ds, p)!;
    expect(level.by).toBe("نتیجه");
    // the measures' order and limit stay, an order by a grouping that went does not
    expect(level.spec).toMatchObject({
      dimensions: [{ field: "decision" }], sort: [{ by: "m0", dir: "desc" }], limit: 10,
      filters: { all: [{ field: "amount", op: "gt", value: 100 }, { field: "branch", op: "eq", value: "thr" }, { field: "loanType", op: "eq", value: "car" }] },
    });
  });

  it("takes the report's next grouping, or opens the drill path's field after its own", () => {
    const one = result([dim(0, "branch", "شعبه"), count], [{ d0: "thr", d0Label: "تهران", m0: 8 }]);
    // the grouping the click left
    expect(nextLevel(spec({ dimensions: [{ field: "branch" }, { field: "loanType" }] }), ds, rowPoint(one, one.rows[0])!)).toEqual({ field: "loanType", bucket: null, under: null });
    // along the path: branch, then type, then the decision, then nothing
    const s = spec({ dimensions: [{ field: "branch" }], drill: ["branch", "loanType", "decision"] });
    const first = drillDown(s, ds, rowPoint(one, one.rows[0])!)!;
    expect(first.spec.dimensions).toEqual([{ field: "loanType" }]);
    const types = result([dim(0, "loanType", "نوع وام"), count], [{ d0: "home", d0Label: "مسکن", m0: 5 }]);
    const second = drillDown(first.spec, ds, rowPoint(types, types.rows[0])!)!;
    expect(second.spec.dimensions).toEqual([{ field: "decision" }]);
    expect(second.spec.filters).toEqual({ all: [{ field: "branch", op: "eq", value: "thr" }, { field: "loanType", op: "eq", value: "home" }] });
    const decisions = result([dim(0, "decision", "نتیجه"), count], [{ d0: "ok", d0Label: "تأیید", m0: 4 }]);
    expect(drillDown(second.spec, ds, rowPoint(decisions, decisions.rows[0])!)).toBeNull();
    // a report whose groupings are not on the path starts it
    expect(drillDown(spec({ dimensions: [{ field: "branch" }], drill: ["loanType"] }), ds, rowPoint(one, one.rows[0])!)!.spec.dimensions).toEqual([{ field: "loanType" }]);
  });

  it("with no next level offers the fields to group by, each a spec of the group", () => {
    const one = result([dim(0, "branch", "شعبه"), count], [{ d0: "thr", d0Label: "تهران", m0: 8 }]);
    const s = spec({ dimensions: [{ field: "branch" }] });
    const p = rowPoint(one, one.rows[0])!;
    expect(drillDown(s, ds, p)).toBeNull();
    const choices = drillChoices(s, ds, p);
    // groupable, not masked, not one value a row, not the clicked one
    expect(choices.map((c) => c.label)).toEqual(["تاریخ ثبت (ماه)", "تاریخ تصمیم (ماه)", "نوع وام", "نتیجه", "واحد", "برچسب‌ها"]);
    expect(choices[0].level.spec).toMatchObject({ dimensions: [{ field: "$createdAt", bucket: "jalali_month" }], filters: { field: "branch", op: "eq", value: "thr" } });
  });

  it("says a list field's value, an empty one and values of one label as conditions", () => {
    const tags = result([dim(0, "tags", "برچسب", { type: "multi" }), count], [{ d0: "vip", d0Label: "ویژه", m0: 2 }, { d0: null, d0Label: "(خالی)", m0: 1 }]);
    const s = spec({ dimensions: [{ field: "tags" }] });
    expect(drillChoices(s, ds, rowPoint(tags, tags.rows[0])!)[0].level.spec.filters).toEqual({ field: "tags", op: "contains", value: "vip" });
    expect(drillChoices(s, ds, rowPoint(tags, tags.rows[1])!)[0].level.spec.filters).toEqual({ field: "tags", op: "empty" });
    // a funnel's stage of two values with one label: either
    const same = result([dim(0, "branch", "شعبه"), count], [{ d0: "a", d0Label: "مرکزی", m0: 1 }, { d0: "b", d0Label: "مرکزی", m0: 1 }]);
    const p = pointOf(same, "funnel", { componentType: "series", name: "مرکزی", dataIndex: 0 })!;
    expect(drillChoices(spec({ dimensions: [{ field: "branch" }] }), ds, p)[0].level.spec.filters).toEqual({ field: "branch", op: "in", value: ["a", "b"] });
  });

  it("is none on «سایر», a masked grouping or a list", () => {
    const folded = result([dim(0, "branch", "شعبه"), count], [{ d0: "thr", d0Label: "تهران", m0: 8 }, { isOther: true, d0Label: "سایر", m0: 3 }]);
    expect(rowPoint(folded, folded.rows[1])).toBeNull();
    const masked = result([dim(0, "nid", "کد ملی", { masked: true }), count], [{ d0: "***", d0Label: "***", m0: 1 }]);
    expect(rowPoint(masked, masked.rows[0])).toBeNull();
    expect(pointOf(masked, "bar", { componentType: "series", dataIndex: 0 })).toBeNull();
    const list = result([dim(0, "branch", "شعبه")], [{ d0: "thr", d0Label: "تهران" }]);
    expect(rowPoint(list, list.rows[0])).toBeNull();
    expect(pointOf(list, "bar", { componentType: "series", dataIndex: 0 })).toBeNull();
    // a click off the marks (a legend, an axis)
    expect(pointOf(two, "bar", { componentType: "legend", name: "مسکن" })).toBeNull();
  });

  it("of a column withheld on some rows (a form's case columns) is its values', never its mask's", () => {
    const withCases: DatasetInfo = { ...ds, fields: [...ds.fields, field("caseStatus", "وضعیت پرونده", "select")] };
    const status = dim(0, "caseStatus", "وضعیت پرونده", { withheld: true });
    const cases = result([status, count], [
      { d0: "active", d0Label: "در جریان", m0: 2 },
      { d0: "••••••", d0Label: "••••••", m0: 3 }, // the cases this reader may not see
      { d0: null, d0Label: "(خالی)", m0: 1 }, // records without a case
    ]);
    const s = spec({ dimensions: [{ field: "caseStatus" }] });
    const p = rowPoint(cases, cases.rows[0])!;
    expect(drillChoices(s, withCases, p)[0].level.spec.filters).toEqual({ field: "caseStatus", op: "eq", value: "active" });
    expect(rowPoint(cases, cases.rows[1])).toBeNull();
    expect(pointOf(cases, "pie", { componentType: "series", dataIndex: 1, name: "••••••" })).toBeNull();
    expect(drillChoices(s, withCases, rowPoint(cases, cases.rows[2])!)[0].level.spec.filters).toEqual({ field: "caseStatus", op: "empty" });
  });

  it("past a chart's seventh series or slice is «سایر»: the category only, or nothing", () => {
    const many = result([dim(0, "branch", "شعبه"), dim(1, "loanType", "نوع وام"), count],
      Array.from({ length: 9 }, (_, i) => ({ d0: "thr", d0Label: "تهران", d1: `t${i}`, d1Label: `نوع ${i}`, m0: 9 - i })));
    const p = pointOf(many, "bar", { componentType: "series", dataIndex: 0, seriesIndex: 7, seriesName: "سایر" })!;
    expect(p.cells.map((c) => c.field)).toEqual(["branch"]);
    const slices = result([dim(0, "loanType", "نوع وام"), count], many.rows.map((r) => ({ d0: r.d1, d0Label: r.d1Label, m0: r.m0 })));
    expect(pointOf(slices, "pie", { componentType: "series", dataIndex: 7, name: "سایر" })).toBeNull();
    // the largest first: a slice by its name
    expect(pointOf(slices, "pie", { componentType: "series", dataIndex: 2, name: "نوع 2" })!.cells[0].values).toEqual(["t2"]);
  });

  it("reads a treemap's path, a heatmap's cell and a flow's edge or node", () => {
    const tree = pointOf(two, "treemap", { componentType: "series", treePathInfo: [{ name: "" }, { name: "تهران" }, { name: "خودرو" }] })!;
    expect(tree.cells.map((c) => c.values[0])).toEqual(["thr", "car"]);
    const heat = pointOf(two, "heatmap", { componentType: "series", value: [1, 0, 2] })!;
    expect(heat.cells.map((c) => c.values[0])).toEqual(["isf", "home"]);
    const edge = pointOf(two, "sankey", { componentType: "series", dataType: "edge", data: { source: "تهران", target: "مسکن" } })!;
    expect(edge.cells.map((c) => c.values[0])).toEqual(["thr", "home"]);
    // a target named as a source carries an invisible mark: that node is the second grouping's
    const loop = result([dim(0, "branch", "از"), dim(1, "loanType", "به"), count], [{ d0: "a", d0Label: "الف", d1: "a", d1Label: "الف", m0: 1 }]);
    expect(pointOf(loop, "sankey", { componentType: "series", dataType: "node", name: "الف" })!.cells[0]).toMatchObject({ field: "branch" });
    expect(pointOf(loop, "sankey", { componentType: "series", dataType: "node", name: "الف‌" })!.cells[0]).toMatchObject({ field: "loanType" });
    expect(pointOf(loop, "sankey", { componentType: "series", dataType: "edge", data: { source: "الف", target: "الف‌" } })!.cells.map((c) => c.field)).toEqual(["branch", "loanType"]);
  });
});

describe("a pivot and a tile", () => {
  const deep = result([dim(0, "branch", "شعبه"), dim(1, "loanType", "نوع وام"), dim(2, "decision", "نتیجه"), count], [
    { d0: "thr", d0Label: "تهران", d1: "home", d1Label: "مسکن", d2: "ok", d2Label: "تأیید", m0: 12 },
    { d0: "thr", d0Label: "تهران", d1: "car", d1Label: "خودرو", d2: "no", d2Label: "رد", m0: 3 },
  ]);

  it("a pivot's outer line is its outer group; a cell adds its value across; «جمع کل» its value across or the whole", () => {
    const model = pivotModel(deep)!;
    const tehran = model.lines[0];
    expect(tehran.group).toBe(true);
    expect(pivotPoint(deep, model, tehran)!.cells.map((c) => [c.field, c.values[0]])).toEqual([["branch", "thr"]]);
    const car = tehran.children![1];
    const rejected = model.columns.find((c) => c.label === "رد")!.key;
    expect(pivotPoint(deep, model, car, rejected)!.cells.map((c) => [c.field, c.values[0]])).toEqual([["branch", "thr"], ["loanType", "car"], ["decision", "no"]]);
    expect(pivotPoint(deep, model, null, rejected)!.cells.map((c) => c.field)).toEqual(["decision"]);
    expect(pivotPoint(deep, model, null)!.cells).toEqual([]);
  });

  it("a tile is the whole: the drill path's first field", () => {
    const tiles = result([count], [{ m0: 15 }], year1405);
    const p = wholePoint(tiles);
    expect(drillDown(spec({ timeRange: { jalaliYear: 1405 } }), ds, p)).toBeNull();
    const level = drillDown(spec({ timeRange: { jalaliYear: 1405 }, drill: ["$createdAt", "branch"] }), ds, p)!;
    expect(level).toMatchObject({ label: "همه", by: "تاریخ ثبت (ماه)" });
    expect(level.spec).toMatchObject({ dimensions: [{ field: "$createdAt", bucket: "jalali_month" }], timeRange: { jalaliYear: 1405 }, filters: null });
  });
});

describe("org units", () => {
  const units = result([dim(0, "$unit", "واحد", { type: "unit" }), count], [{ d0: "u1", d0Label: "سرپرستی تهران", m0: 7 }]);

  it("a unit opens the units under it, each its own tree; a unit of those opens its own", () => {
    const s = spec({ dimensions: [{ field: "$unit" }] });
    const first = drillDown(s, ds, rowPoint(units, units.rows[0])!)!;
    expect(first).toMatchObject({ by: "زیرواحدهای سرپرستی تهران", spec: { dimensions: [{ field: "$unit", under: "u1" }], filters: null } });
    const under = result([dim(0, "$unit", "واحد", { type: "unit" }), count], [{ d0: "u2", d0Label: "شعبهٔ ونک", m0: 4 }]);
    const p = rowPoint(under, under.rows[0])!;
    const second = drillDown(first.spec, ds, p)!;
    expect(second.spec.dimensions).toEqual([{ field: "$unit", under: "u2" }]);
    // a unit of a tree is its tree, which no condition says: it opens the units under it, and its rows keep to its tree
    expect(drillChoices(first.spec, ds, p).map((c) => c.label)).toEqual(["زیرواحدهای شعبهٔ ونک"]);
    const rows = drillRows(first.spec, ds, p)!;
    expect(rows.dimensions).toEqual([{ field: "$unit", under: "u2" }]);
    expect(rows.filters ?? null).toBeNull();
    // as a list: the dataset's columns, the unit's keeping to the tree, every row
    const list = drillList({ ...rows, limit: 10 }, ds);
    expect(list.measures).toEqual([]);
    expect(list.limit).toBeNull();
    expect(list.dimensions.find((d) => d.field === "$unit")).toEqual({ field: "$unit", under: "u2" });
  });

  // the report opened under u1: the units under it (each its tree) and u1 itself — the rows at u1, not under it
  const amount = { field: "amount", op: "gt", value: 100 };
  const s = spec({ dimensions: [{ field: "$unit", under: "u1" }], filters: amount });
  const opened = result([dim(0, "$unit", "واحد", { type: "unit" }), count], [
    { d0: "u1", d0Label: "سرپرستی تهران", m0: 2 },
    { d0: "u2", d0Label: "شعبهٔ ونک", m0: 5 },
  ]);
  const own = rowPoint(opened, opened.rows[0])!;
  const atU1 = { all: [amount, { field: "$unit", op: "eq", value: "u1" }] };

  const of = (q: QuerySpec | undefined | null) => q && { dimensions: q.dimensions, filters: q.filters };

  it("the unit opened itself is its own rows: no units under them to open, the fields to group them by instead", () => {
    expect(nextLevel(s, ds, own)).toBeNull();
    expect(drillDown(s, ds, own)).toBeNull();
    expect(drillDown(s, ds, own, { field: "$unit", under: "u1" })).toBeNull();
    const choices = drillChoices(s, ds, own);
    expect(choices.map((c) => c.label)).toEqual(["تاریخ ثبت (ماه)", "تاریخ تصمیم (ماه)", "شعبه", "نوع وام", "نتیجه", "برچسب‌ها"]);
    expect(of(choices.find((c) => c.key === "branch||")!.level.spec)).toEqual({ dimensions: [{ field: "branch" }], filters: atU1 });
    // along the drill path, or the report's next grouping, as any group
    expect(of(drillDown({ ...s, drill: ["$unit", "loanType"] }, ds, own)?.spec)).toEqual({ dimensions: [{ field: "loanType" }], filters: atU1 });
    const byDecision = { ...s, dimensions: [{ field: "$unit", under: "u1" }, { field: "decision" }] };
    expect(of(drillDown(byDecision, ds, own)?.spec)).toEqual({ dimensions: [{ field: "decision" }], filters: atU1 });
    // a unit under it still opens its own tree
    expect(of(drillDown(s, ds, rowPoint(opened, opened.rows[1])!)?.spec)).toEqual({ dimensions: [{ field: "$unit", under: "u2" }], filters: amount });
  });

  it("the rows of the unit's own group are the rows at the unit, which a module's list reads; a unit under it keeps to its tree", () => {
    const rows = drillRows(s, ds, own)!;
    expect(of(rows)).toEqual({ dimensions: [{ field: "$unit" }], filters: atU1 });
    expect(drillList(rows, ds).dimensions.find((d) => d.field === "$unit")).toEqual({ field: "$unit" });
    expect(of(drillRows(s, ds, rowPoint(opened, opened.rows[1])!))).toEqual({ dimensions: [{ field: "$unit", under: "u2" }], filters: amount });
  });
});

describe("rows", () => {
  it("are listed where the server says: the form's records or every case, with the RQL", () => {
    expect(drillTargetUrl({ target: "records", path: "/forms/f1/records", rql: "branch = \"thr\"" })).toBe("/forms/f1/records?rql=branch%20%3D%20%22thr%22");
    expect(drillTargetUrl({ target: "records", path: "/forms/f1/records", rql: null })).toBe("/forms/f1/records");
    expect(drillTargetUrl({ target: "cases", path: "/cases", rql: "status = \"active\"" })).toBe("/cases?scope=all&status=all&rql=status%20%3D%20%22active%22");
    expect(drillTargetUrl({ target: "list" })).toBeNull();
  });

  it("of a group are the report's with the group's values", () => {
    const one = result([dim(0, "branch", "شعبه"), count], [{ d0: "thr", d0Label: "تهران", m0: 8 }]);
    const s = spec({ dimensions: [{ field: "branch" }], timeRange: { jalaliYear: 1405 } });
    const rows = drillRows(s, ds, rowPoint(one, one.rows[0]) as DrillPoint)!;
    expect(rows).toMatchObject({ dimensions: [{ field: "branch" }], timeRange: { jalaliYear: 1405 }, filters: { field: "branch", op: "eq", value: "thr" } });
    // a list of them: the dataset's own columns and the grouping's
    expect(drillList(rows, ds).dimensions.map((d) => d.field)).toEqual(["branch", "loanType", "decision", "$unit", "tags", "$createdAt"]);
  });

  it("of a group of filtered measures are the rows they count: the condition they share, else any of theirs", () => {
    const approved = { field: "decision", op: "eq", value: "approved" };
    const rejected = { field: "decision", op: "eq", value: "rejected" };
    const thr = { field: "branch", op: "eq", value: "thr" };
    const one = result([dim(0, "branch", "شعبه"), count], [{ d0: "thr", d0Label: "تهران", m0: 12 }]);
    const by = (measures: QuerySpec["measures"]) => spec({ dimensions: [{ field: "branch" }], measures });
    const rowsOf = (measures: QuerySpec["measures"]) => drillRows(by(measures), ds, rowPoint(one, one.rows[0])!)!;
    // «تعداد وام‌های تأییدشده»: the approved loans of Tehran, said by the filters (no measure keeps a condition of its own)
    const single = rowsOf([{ agg: "count", filter: approved }]);
    expect(single.filters).toEqual({ all: [thr, approved] });
    expect(single.measures).toEqual([{ agg: "count" }]);
    expect(measureRows(by([{ agg: "count", filter: approved }]))).toEqual(approved);
    expect(sameRows(by([{ agg: "count", filter: approved }]))).toBe(true);
    // a condition every measure shares, its keys in any order
    const shared = [{ agg: "count", filter: approved }, { agg: "sum", field: "amount", filter: { value: "approved", op: "eq", field: "decision" } }];
    expect(rowsOf(shared).filters).toEqual({ all: [thr, approved] });
    expect(sameRows(by(shared))).toBe(true);
    // conditions that differ: the rows any of them counts, which no one figure is
    const differ = [{ agg: "count", filter: approved }, { agg: "count", filter: rejected }];
    expect(rowsOf(differ).filters).toEqual({ all: [thr, { any: [approved, rejected] }] });
    expect(sameRows(by(differ))).toBe(false);
    // a rate (approved of all): its count of every row counts them all; a formula counts its measures' rows
    const rate = [{ agg: "count", filter: approved }, { agg: "count" }, { agg: "formula", formula: "m0 / m1", format: "percent" }];
    expect(rowsOf(rate).filters).toEqual(thr);
    expect(measureRows(by(rate))).toBeNull();
    expect(sameRows(by(rate))).toBe(false);
    expect(sameRows(by([{ agg: "count" }, { agg: "sum", field: "amount" }]))).toBe(true);
    // a level's rows listed by the report itself: its measures' rows among the list's conditions
    const level = { ...by([{ agg: "count", filter: approved }]), dimensions: [{ field: "loanType" }], filters: thr };
    expect(drillList(level, ds)).toMatchObject({ measures: [], filters: { all: [thr, approved] } });
    expect(drillList(single, ds).filters).toEqual({ all: [thr, approved] });
    expect(drillList({ ...level, measures: differ }, ds).filters).toEqual({ all: [thr, { any: [approved, rejected] }] });
  });
});
