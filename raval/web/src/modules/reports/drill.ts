// Drilling into a report («جزئیات»). A click on a chart's mark, a table's row or a pivot's line picks the group it stands for
// (pointOf, rowPoint, pivotPoint); drillDown turns it into the spec of that group's details — its values as conditions (a time
// bucket as the period it is), grouped by the next level: a finer time bucket (سال ← فصل ← ماه ← روز، هفته ← روز), the units
// under an org unit, the next field of the report's drill path («مسیر جزئیات»), else the report's next grouping. drillRows is
// the spec of the group's rows themselves — those its measures count —: the server says which list shows them
// (/reports/drill-through: the form's records or the cases list, the same rows in that list's RQL and under that list's own row
// security), else they are the report's own list (toList). Pure: the views and their tests share it.
import { fromTehran, parseInstant, toGregorian, toJalaali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import type { DatasetInfo, DimensionSpec, DrillTarget, FieldInfo, Period, QueryResult, QuerySpec, ResultColumn, Row, TimeRange } from "./api";
import { BUCKET_NAMES, cellLabel, dims as dimsOf, measures as measuresOf } from "./format";
import { isFormula } from "./formula";
import { defaultColumns, isList, MAX_COLUMNS, toList } from "./list";
import type { PivotLine, PivotModel } from "./charts/pivot";

/** «سایر»: the groups a chart folds together past its eighth slot (charts/options.ts) — no one value. */
const OTHER = "سایر";
const MAX_SLOTS = 8;
/** A flow's (sankey's) target that is a source's label too carries this invisible mark (charts/options.ts). */
const ZWNJ = "‌";
/** Buckets that are periods (an hour, a weekday or a month of every year is none). */
const PERIODS = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"];
/** The bucket a click on a bucket opens. */
export const FINER: Record<string, string> = { jalali_year: "jalali_quarter", jalali_quarter: "jalali_month", jalali_month: "day", week: "day" };
/** The most fields a drill path has (the server's QueryCompiler.MaxDrill). */
export const MAX_DRILL = 8;

/**
 * A grouping's value a click picked: its grouping (the spec's dimension `index`, the result's column d{index}), field and bucket,
 * the values its mark stands for (more than one where groups of one label are drawn as one) and their label.
 */
export interface DrillCell {
  index: number;
  field: string;
  bucket?: string | null;
  values: unknown[];
  label: string;
}

/** The group a click picked: a value of each grouping it fixes (none: the whole, a tile), and the period of the result it was
 * picked from (a time bucket at the period's edges is the part of it inside). */
export interface DrillPoint {
  cells: DrillCell[];
  period?: Period | null;
}

/** What ECharts says of a clicked mark. */
export interface ChartClick {
  componentType?: string;
  seriesIndex?: number;
  seriesName?: string;
  dataIndex?: number;
  name?: string;
  value?: unknown;
  data?: any;
  dataType?: string;
  treePathInfo?: { name: string }[];
}

const keyOf = (v: unknown) => (v === null || v === undefined ? "\u0000" : typeof v === "object" ? JSON.stringify(v) : String(v));
const uniq = (xs: string[]) => Array.from(new Set(xs));

function distinct(values: unknown[]): unknown[] {
  const seen = new Map<string, unknown>();
  for (const v of values) if (!seen.has(keyOf(v))) seen.set(keyOf(v), v ?? null);
  return [...seen.values()];
}

/** A mask in a value's place (the server's rpt.mask and RecordSecurity.MaskAll): no real value starts with its dots. */
const isMask = (value: unknown) => typeof value === "string" && value.startsWith("••••");

/** A grouping's cell for the rows a mark stands for; none for «سایر», a masked grouping or value, or a bucket that is no period. */
function cellOf(column: ResultColumn | undefined, rows: Row[]): DrillCell | null {
  const own = rows.filter((r) => !r.isOther);
  if (!column || !own.length || column.masked || !column.field || !/^d\d+$/.test(column.key)) return null;
  // a column withheld on some rows (a form's case columns): its values drill, its mask is no value
  if (column.withheld && own.some((r) => isMask(r[column.key]))) return null;
  if (column.bucket && !PERIODS.includes(column.bucket)) return null;
  return {
    index: Number(column.key.slice(1)), field: column.field, bucket: column.bucket ?? null,
    values: distinct(own.map((r) => r[column.key])), label: cellLabel(own[0], column.key),
  };
}

const labelled = (rows: Row[], column: ResultColumn, label: string) => rows.filter((r) => cellLabel(r, column.key) === label);

function point(result: QueryResult, cells: (DrillCell | null)[]): DrillPoint | null {
  const kept = cells.filter((c): c is DrillCell => !!c);
  return kept.length ? { cells: kept, period: result.period ?? null } : null;
}

/** The whole of a result (a tile, a gauge): no grouping fixed. */
export const wholePoint = (result: QueryResult): DrillPoint => ({ cells: [], period: result.period ?? null });

/** The group a chart's mark stands for, as the chart drew it (charts/options.ts); null for «سایر», a masked grouping, a list. */
export function pointOf(result: QueryResult, type: string, click: ChartClick): DrillPoint | null {
  if (click.componentType !== undefined && click.componentType !== "series") return null;
  if (!measuresOf(result.columns).length) return null;
  if (type === "gauge") return wholePoint(result);
  const [d0, d1] = dimsOf(result.columns);
  if (!d0) return null;
  const rows = result.rows;
  const name = String(click.name ?? "");
  switch (type) {
    case "bar":
    case "hbar":
    case "line":
    case "area":
    case "stacked": {
      // one grouping: a mark per row (each measure's and the previous period's alike)
      if (!d1) {
        const r = rows[click.dataIndex ?? -1];
        return point(result, [cellOf(d0, r ? [r] : [])]);
      }
      // the first along the axis, the second as series — past its seventh value folded into «سایر»
      const category = uniq(rows.map((r) => cellLabel(r, d0.key)))[click.dataIndex ?? -1];
      const outer = category === undefined ? [] : labelled(rows, d0, category);
      const first = cellOf(d0, outer);
      if (!first) return null;
      const folded = uniq(rows.map((r) => cellLabel(r, d1.key))).length > MAX_SLOTS && click.seriesIndex === MAX_SLOTS - 1;
      const series = click.seriesName;
      const inner = folded || series === undefined ? [] : labelled(outer, d1, series).length ? labelled(outer, d1, series) : labelled(rows, d1, series);
      return point(result, [first, cellOf(d1, inner)]);
    }
    case "pie":
    case "donut": {
      // past the eighth slot the largest seven, then «سایر»
      if (rows.length > MAX_SLOTS) return click.dataIndex === MAX_SLOTS - 1 ? null : point(result, [cellOf(d0, labelled(rows, d0, name))]);
      const r = rows[click.dataIndex ?? -1];
      return point(result, [cellOf(d0, r ? [r] : [])]);
    }
    case "funnel":
    case "radar":
    case "scatter":
    case "bubble":
      // a mark named by the first grouping's label (a radar of two groupings: a line per first value)
      return point(result, [cellOf(d0, labelled(rows, d0, name))]);
    case "treemap": {
      const path = (click.treePathInfo ?? []).slice(1).map((x) => x.name);
      if (!path.length) return null;
      if (!d1) return point(result, [cellOf(d0, labelled(rows, d0, path[0]))]);
      if (path[0] === OTHER && uniq(rows.map((r) => cellLabel(r, d0.key))).length > MAX_SLOTS) return null;
      const outer = labelled(rows, d0, path[0]);
      const first = cellOf(d0, outer);
      return first && point(result, [first, path[1] === undefined ? null : cellOf(d1, labelled(outer, d1, path[1]))]);
    }
    case "heatmap": {
      if (!d1 || !Array.isArray(click.value)) return null;
      const x = uniq(rows.map((r) => cellLabel(r, d0.key)))[Number(click.value[0])];
      const y = uniq(rows.map((r) => cellLabel(r, d1.key)))[Number(click.value[1])];
      if (x === undefined || y === undefined) return null;
      const outer = labelled(rows, d0, x);
      const first = cellOf(d0, outer);
      return first && point(result, [first, cellOf(d1, labelled(outer, d1, y))]);
    }
    case "sankey": {
      if (!d1) return null;
      const sources = uniq(rows.map((r) => cellLabel(r, d0.key)));
      const target = (label: string) => (label.endsWith(ZWNJ) && sources.includes(label.slice(0, -1)) ? label.slice(0, -1) : label);
      if (click.dataType === "edge") {
        const outer = labelled(rows, d0, String(click.data?.source ?? ""));
        const first = cellOf(d0, outer);
        return first && point(result, [first, cellOf(d1, labelled(outer, d1, target(String(click.data?.target ?? ""))))]);
      }
      // a node: a value of the first grouping (on the right) or of the second
      if (sources.includes(name)) return point(result, [cellOf(d0, labelled(rows, d0, name))]);
      return point(result, [cellOf(d1, labelled(rows, d1, target(name)))]);
    }
    case "calendar": {
      const key = Array.isArray(click.data) ? click.data[3] : undefined;
      if (typeof key !== "string") return null;
      const day = rows.filter((r) => String(r[d0.key]) === key);
      if (day.length) return point(result, [cellOf(d0, day)]);
      // a day without rows is that day still
      return d0.field && !d0.masked && d0.bucket === "day"
        ? { cells: [{ index: Number(d0.key.slice(1)), field: d0.field, bucket: "day", values: [key], label: faDigits(key.replace(/-/g, "/")) }], period: result.period ?? null }
        : null;
    }
    default:
      return null;
  }
}

/** A table row's group: its value of each grouping (none for «سایر» or a list's row). */
export function rowPoint(result: QueryResult, row: Row): DrillPoint | null {
  if (row.isOther || !measuresOf(result.columns).length) return null;
  return point(result, dimsOf(result.columns).map((d) => cellOf(d, [row])));
}

/** A pivot's line — its groupings down (an outer line's: the outer one) — and, of a cell under a value across, that value; no
 * line: a total of «جمع کل» (under a value across: that value; the grand total: the whole). */
export function pivotPoint(result: QueryResult, model: PivotModel, line: PivotLine | null, column?: string): DrillPoint | null {
  const across = column === undefined ? undefined : model.columns.find((c) => c.key === column)?.row;
  if (column !== undefined && !across) return null;
  if (!line) return across ? point(result, [cellOf(model.across, [across])]) : wholePoint(result);
  const row = line.row;
  if (!row) return null;
  const down = line.group ? model.down.slice(0, 1) : model.down;
  return point(result, [...down.map((d) => cellOf(d, [row])), across ? cellOf(model.across, [across]) : null]);
}

// ------------------------------------------------------------------------------------------------ levels

const fieldOf = (ds: DatasetInfo, key: string) => ds.fields.find((f) => f.key === key);
/** The field the report's period is of. */
const timeFieldOf = (spec: QuerySpec, ds: DatasetInfo) => spec.timeRange?.field ?? ds.defaultTime ?? null;

/** Where a drill goes: a grouping by a field (a time field's by a bucket), or by the units under an org unit. */
export interface DrillTo {
  field: string;
  bucket?: string | null;
  under?: string | null;
}

/** A drilled report: its spec, the group it is of («مهر ۱۴۰۵ · تهران»), what its details are grouped by («روز») and that
 * grouping's key (`drillKey`). */
export interface DrillLevel {
  spec: QuerySpec;
  label: string;
  by: string;
  key: string;
}

/** A drill's grouping as a key: one per field, bucket and unit opened. */
export const drillKey = (to: DrillTo) => `${to.field}|${to.bucket ?? ""}|${to.under ?? ""}`;

/** The fields a group's details may be grouped by: groupable, not masked, not one value a row. */
export function drillFields(ds: DatasetInfo): FieldInfo[] {
  return ds.fields.filter((f) => !f.masked && !f.highCardinality && !f.key.startsWith("_") && (f.dimension || f.buckets.length > 0));
}

/** A field as a drill's grouping: a time field by month (else its first bucket). */
const toField = (f: FieldInfo): DrillTo => ({ field: f.key, bucket: f.buckets.length ? (f.buckets.includes("jalali_month") ? "jalali_month" : f.buckets[0]) : null });

/** The one unit a cell of an org-unit grouping stands for. */
function unitOf(c: DrillCell, f: FieldInfo | undefined): string | null {
  return f?.type === "unit" && !c.bucket && c.values.length === 1 && typeof c.values[0] === "string" ? c.values[0] : null;
}

/** Whether a cell is the unit its grouping is opened under (`under`): the group of the rows at that unit itself, not under it —
 * its own rows, a value equal to it with no units under them to open (the server groups them by the unit itself). */
function ownRows(spec: QuerySpec, c: DrillCell, f: FieldInfo | undefined): boolean {
  const under = spec.dimensions[c.index]?.under;
  return !!under && unitOf(c, f) === under;
}

/** The unit a cell opens: one of a unit grouping, not the unit's own rows (which open no units under them). */
const opens = (spec: QuerySpec, c: DrillCell, f: FieldInfo | undefined) => (ownRows(spec, c, f) ? null : unitOf(c, f));

/** What a point stands for in words: its values («مهر ۱۴۰۵ · تهران»), «همه» for the whole. */
export const pointLabel = (p: DrillPoint) => p.cells.map((c) => c.label).join(" · ") || "همه";

/**
 * The level a click opens by default (null: none). Of the last grouping it fixes that has one: the finer bucket of a time
 * grouping; the units under a unit of a grouping opened under another; the field after it on the report's drill path; the units
 * under an org unit (not under the rows of the unit opened itself: those are its own). Else the report's next grouping the click
 * left; else, when none of its groupings is on the drill path, the path's first field it left (a path past its end opens
 * nothing). A click on the whole: the drill path's first field.
 */
export function nextLevel(spec: QuerySpec, ds: DatasetInfo, p: DrillPoint): DrillTo | null {
  const path = (spec.drill ?? []).map((k) => fieldOf(ds, k)).filter((f): f is FieldInfo => !!f && !f.masked);
  if (!p.cells.length) return path.length ? toField(path[0]) : null;
  const fixed = new Set(p.cells.map((c) => c.field));
  for (let i = p.cells.length - 1; i >= 0; i--) {
    const c = p.cells[i];
    const f = fieldOf(ds, c.field);
    if (!f || f.masked) continue;
    const finer = c.bucket ? FINER[c.bucket] : undefined;
    if (finer && f.buckets.includes(finer)) return { field: f.key, bucket: finer };
    const unit = opens(spec, c, f);
    if (unit && spec.dimensions[c.index]?.under) return { field: f.key, under: unit };
    const at = path.findIndex((x) => x.key === f.key);
    const after = at < 0 ? undefined : path.slice(at + 1).find((x) => !fixed.has(x.key));
    if (after) return toField(after);
    if (unit) return { field: f.key, under: unit };
  }
  const last = Math.max(...p.cells.map((c) => c.index));
  const rest = spec.dimensions.find((_, i) => i > last && !p.cells.some((c) => c.index === i));
  if (rest) return { field: rest.field, bucket: rest.bucket ?? null, under: rest.under ?? null };
  if (p.cells.some((c) => path.some((x) => x.key === c.field))) return null;
  const first = path.find((x) => !fixed.has(x.key));
  return first ? toField(first) : null;
}

function byLabel(f: FieldInfo, to: DrillTo, p: DrillPoint): string {
  if (to.under) {
    const unit = p.cells.find((c) => c.field === to.field && unitOf(c, f) === to.under);
    return `زیرواحدهای ${unit?.label ?? f.label}`;
  }
  const bucket = to.bucket ? BUCKET_NAMES[to.bucket] ?? to.bucket : null;
  // a time grouping made finer is by its bucket alone («روز»)
  if (bucket && p.cells.some((c) => c.field === f.key && c.bucket)) return bucket;
  return bucket ? `${f.label} (${bucket})` : f.label;
}

/**
 * The spec of a group's details grouped by `to` (by default the next level), or null when it has none or `to` cannot keep to the
 * group (a unit of a grouping opened under another is its tree, which only that grouping says). The groupings the click fixed give
 * way to `to` (all of them, for the whole), the others stay. A condition on measures goes — it chose the groups the click was
 * among —; the measures' sort, limit and «سایر» stay, but not along time.
 */
export function drillDown(spec: QuerySpec, ds: DatasetInfo, p: DrillPoint, to: DrillTo | null = nextLevel(spec, ds, p)): DrillLevel | null {
  if (!to || isList(spec)) return null;
  const f = fieldOf(ds, to.field);
  if (!f || f.masked || (to.under && f.type !== "unit")) return null;
  // the rows of the unit a grouping is opened under (its own group) have no units under them: opening it again is the same level
  if (to.under && p.cells.some((c) => c.field === to.field && ownRows(spec, c, f) && unitOf(c, f) === to.under)) return null;
  // a unit opened is the new grouping's own tree (`under`), no condition
  const narrowed = narrow(spec, ds, p, (c) => !!to.under && c.field === to.field && opens(spec, c, f) === to.under);
  if (!narrowed) return null;
  const next: DimensionSpec = { field: to.field, ...(to.bucket ? { bucket: to.bucket } : {}), ...(to.under ? { under: to.under } : {}) };
  const same = (d: DimensionSpec) => d.field === next.field && (d.bucket ?? null) === (next.bucket ?? null) && (d.under ?? null) === (next.under ?? null);
  const fixed = new Set(p.cells.map((c) => c.index));
  const anchor = p.cells.length ? Math.max(...fixed) : -1;
  const dimensions: DimensionSpec[] = anchor < 0 ? [next] : [];
  if (anchor >= 0)
    spec.dimensions.forEach((d, i) => {
      if (i === anchor) dimensions.push(next);
      else if (!fixed.has(i) && !same(d)) dimensions.push(d);
    });
  const alongTime = !!next.bucket;
  const { having: _having, ...rest } = narrowed;
  return {
    spec: {
      ...rest,
      dimensions,
      sort: alongTime ? [] : (spec.sort ?? []).filter((s) => /^m\d+$/.test(s.by) || s.by === "count"),
      limit: alongTime ? null : spec.limit ?? null,
      others: alongTime ? false : spec.others,
      chart: null,
    },
    label: pointLabel(p),
    by: byLabel(f, to, p),
    key: drillKey(to),
  };
}

/** A level the person may choose: its words and its spec. */
export interface DrillChoice {
  key: string;
  label: string;
  level: DrillLevel;
}

/** Every level a point opens: the default first, then the units under a unit it fixes, then each other groupable field. */
export function drillChoices(spec: QuerySpec, ds: DatasetInfo, p: DrillPoint): DrillChoice[] {
  const out: DrillChoice[] = [];
  const add = (to: DrillTo | null) => {
    if (!to) return;
    const key = drillKey(to);
    if (out.some((c) => c.key === key)) return;
    const level = drillDown(spec, ds, p, to);
    if (level) out.push({ key, label: level.by, level });
  };
  add(nextLevel(spec, ds, p));
  for (const c of p.cells) {
    const unit = opens(spec, c, fieldOf(ds, c.field));
    if (unit) add({ field: c.field, under: unit });
  }
  for (const f of drillFields(ds)) if (!p.cells.some((c) => c.field === f.key)) add(toField(f));
  return out;
}

/** The spec of a group's rows — the report's with the group's values as conditions; a unit of a grouping opened under another
 * as that grouping opened under it (its tree), the unit opened itself (its own rows) as a value equal to it, which no longer
 * keeps to a tree; the rows its measures count among its conditions (`countedRows`) — whose list the server's drill-through
 * finds (`drillTargetUrl`). */
export function drillRows(spec: QuerySpec, ds: DatasetInfo, p: DrillPoint): QuerySpec | null {
  const dimensions = spec.dimensions.map((d) => ({ ...d }));
  const narrowed = narrow(spec, ds, p, (c) => {
    const f = fieldOf(ds, c.field);
    if (ownRows(spec, c, f)) {
      // a condition (narrow) a records or cases list can read
      const { under: _under, ...plain } = dimensions[c.index];
      dimensions[c.index] = plain;
      return false;
    }
    const unit = spec.dimensions[c.index]?.under ? unitOf(c, f) : null;
    if (unit) dimensions[c.index] = { ...dimensions[c.index], under: unit };
    return !!unit;
  });
  return narrowed && countedRows({ ...narrowed, dimensions });
}

/** A condition as a key equal for equal conditions, whatever the order of their keys (the server's JsonNode.DeepEquals). */
const conditionKey = (c: unknown) =>
  JSON.stringify(c, (_, v) => (v && typeof v === "object" && !Array.isArray(v) ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) : v));

/**
 * The rows a spec's measures count beyond its filters, as a condition (the server's DrillService.MeasureRows): a measure's own
 * (`filter`) — the one every measure shares, else any of theirs (a row one of them counts) —, or null when a measure counts every
 * row (one without a condition; a formula works out its measures').
 */
export function measureRows(spec: QuerySpec): any {
  const own = new Map<string, any>();
  for (const m of spec.measures) {
    if (isFormula(m)) continue;
    if (emptyCondition(m.filter)) return null;
    own.set(conditionKey(m.filter), m.filter);
  }
  const conditions = [...own.values()];
  return conditions.length === 0 ? null : conditions.length === 1 ? conditions[0] : { any: conditions };
}

/** Whether each of a spec's measures counts the same rows (none has a condition of its own, or all the same one): its group's
 * rows are those of each figure, not only rows one of them counts (`rowsLabel`). */
export function sameRows(spec: QuerySpec): boolean {
  return new Set(spec.measures.filter((m) => !isFormula(m)).map((m) => (emptyCondition(m.filter) ? "" : conditionKey(m.filter)))).size <= 1;
}

/** What a group's rows are called: «ردیف‌ها», or where its measures count different rows, the rows any of them counts. */
export const rowsLabel = (spec: QuerySpec) => (sameRows(spec) ? "ردیف‌ها" : "ردیف‌های همهٔ سنجه‌ها");

/** A spec whose filters say its rows: the rows its measures count (`measureRows`) ANDed to them, no measure keeping a condition
 * of its own — a list has no measures to keep them, and the records or cases list reads conditions alone. */
function countedRows(spec: QuerySpec): QuerySpec {
  const counted = measureRows(spec);
  const measures = spec.measures.map((m) => {
    if (m.filter === undefined) return m;
    const { filter: _filter, ...plain } = m;
    return plain;
  });
  return { ...spec, measures, filters: counted ? and(spec.filters, [counted]) : spec.filters };
}

/** The rows of a drill as the report's own list (no records or cases list shows them): the rows its measures count among its
 * conditions, the dataset's own columns, then the groupings by a field it lacks — a unit opened under another keeps to its tree,
 * a column never dropped —, every row (a page at a time; the report's limit was of its groups). */
export function drillList(spec: QuerySpec, ds: DatasetInfo): QuerySpec {
  const list = toList(countedRows(spec), ds);
  const columns: DimensionSpec[] = defaultColumns(ds).map((field) => ({ field }));
  for (const d of list.dimensions) {
    const at = columns.findIndex((c) => c.field === d.field);
    if (at < 0) columns.push(d);
    else if (d.under) columns[at] = { ...columns[at], under: d.under };
  }
  // past the most a list has, the last columns go — never one that keeps to a tree
  while (columns.length > MAX_COLUMNS) {
    const i = columns.map((c) => !c.under).lastIndexOf(true);
    if (i < 0) break;
    columns.splice(i, 1);
  }
  return { ...list, dimensions: columns, limit: null };
}

/** Where the rows of a drill are listed: the form's records or the cases with their RQL — every case the viewer may see, of
 * any status (the list's own default is their own open cases) —; null for the report's own list. */
export function drillTargetUrl(t: DrillTarget): string | null {
  const rql = t.rql ? `rql=${encodeURIComponent(t.rql)}` : "";
  if (t.target === "records" && t.path) return rql ? `${t.path}?${rql}` : t.path;
  if (t.target === "cases" && t.path) return `${t.path}?scope=all&status=all${rql ? `&${rql}` : ""}`;
  return null;
}

// ------------------------------------------------------------------------------------------------ conditions and periods

/**
 * The spec's rows of a point: its values as conditions ANDed to the filters — a time bucket of the report's time field as the
 * time range (the bucket's Jalali year, quarter, month or days; within the period the point was picked from where the bucket runs
 * past it), of another date field as a condition on its days. `own` takes a cell its caller says otherwise (a unit opened); a value
 * of a unit grouping opened under another is the unit's tree, which no condition says: null — but the unit opened itself is its
 * own rows, equal to it.
 */
function narrow(spec: QuerySpec, ds: DatasetInfo, p: DrillPoint, own: (c: DrillCell) => boolean): QuerySpec | null {
  const conditions: any[] = [];
  let timeRange = spec.timeRange ?? null;
  for (const c of p.cells) {
    const f = fieldOf(ds, c.field);
    if (!f || f.masked) return null;
    if (own(c)) continue;
    if (spec.dimensions[c.index]?.under && !ownRows(spec, c, f)) return null;
    if (c.bucket) {
      const days = c.values.length === 1 ? bucketDays(c.bucket, String(c.values[0])) : null;
      if (!days) return null;
      if (c.field === timeFieldOf(spec, ds)) timeRange = bucketRange(c.bucket, days, spec.timeRange, p.period);
      else conditions.push({ field: c.field, op: "gte", value: days.from }, { field: c.field, op: "lt", value: days.to });
    } else conditions.push(valueCondition(c, f));
  }
  return { ...spec, filters: and(spec.filters, conditions), timeRange };
}

/** A cell's values as a condition: equal to it (to one of them), a list field holding it, or empty. */
function valueCondition(c: DrillCell, f: FieldInfo): any {
  const present = c.values.filter((v) => v !== null && v !== undefined);
  const parts: any[] = [];
  if (present.length < c.values.length) parts.push({ field: c.field, op: "empty" });
  if (f.type === "multi") parts.push(...present.map((v) => ({ field: c.field, op: "contains", value: v })));
  else if (present.length === 1) parts.push({ field: c.field, op: "eq", value: present[0] });
  else if (present.length > 1) parts.push({ field: c.field, op: "in", value: present });
  return parts.length === 1 ? parts[0] : { any: parts };
}

const emptyCondition = (c: any) =>
  c === null || c === undefined || (typeof c === "object" && (Object.keys(c).length === 0 || (Object.keys(c).length === 1 && (c.all?.length === 0 || c.any?.length === 0))));

/** The filters with conditions ANDed to them. */
function and(filters: any, conditions: any[]): any {
  if (!conditions.length) return filters ?? null;
  if (emptyCondition(filters)) return conditions.length === 1 ? conditions[0] : { all: conditions };
  if (Array.isArray(filters?.all) && Object.keys(filters).length === 1) return { all: [...filters.all, ...conditions] };
  return { all: [filters, ...conditions] };
}

/** The Jalali days of a bucket's key — its first, the day after its last and its last (yyyy-mm-dd) — and its year, quarter and
 * month. */
export interface BucketDays {
  from: string;
  to: string;
  last: string;
  year: number;
  quarter?: number;
  month?: number;
}

const pad = (n: number) => String(n).padStart(2, "0");
const jday = (y: number, m: number, d: number) => `${y}-${pad(m)}-${pad(d)}`;

/** The Jalali day n days after another. */
function addDays(key: string, n: number): string {
  const [y, m, d] = key.split("-").map(Number);
  const g = toGregorian(y, m, d);
  const t = new Date(Date.UTC(g.gy, g.gm - 1, g.gd + n));
  const j = toJalaali(t.getUTCFullYear(), t.getUTCMonth() + 1, t.getUTCDate());
  return jday(j.jy, j.jm, j.jd);
}

const span = (from: string, to: string, at: { year: number; quarter?: number; month?: number }): BucketDays => ({ from, to, last: addDays(to, -1), ...at });

/** The days of a bucket's key ("1405", "1405-Q3", "1405-07", "1405-07-15", a week's Saturday); null for no such key. */
export function bucketDays(bucket: string, key: string): BucketDays | null {
  let m: RegExpExecArray | null;
  switch (bucket) {
    case "jalali_year":
      if (!(m = /^(\d{4})$/.exec(key))) return null;
      return span(jday(+m[1], 1, 1), jday(+m[1] + 1, 1, 1), { year: +m[1] });
    case "jalali_quarter": {
      if (!(m = /^(\d{4})-Q([1-4])$/.exec(key))) return null;
      const y = +m[1], q = +m[2], first = (q - 1) * 3 + 1;
      return span(jday(y, first, 1), q === 4 ? jday(y + 1, 1, 1) : jday(y, first + 3, 1), { year: y, quarter: q });
    }
    case "jalali_month": {
      if (!(m = /^(\d{4})-(\d{2})$/.exec(key)) || +m[2] < 1 || +m[2] > 12) return null;
      const y = +m[1], mo = +m[2];
      return span(jday(y, mo, 1), mo === 12 ? jday(y + 1, 1, 1) : jday(y, mo + 1, 1), { year: y, month: mo });
    }
    case "day":
    case "week":
      if (!(m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(key))) return null;
      return span(key, addDays(key, bucket === "day" ? 1 : 7), { year: +m[1] });
    default:
      return null;
  }
}

/** The instant (ms) a Jalali day starts in Tehran. */
function dayStart(key: string): number {
  const [y, m, d] = key.split("-").map(Number);
  const g = toGregorian(y, m, d);
  return fromTehran(Date.UTC(g.gy, g.gm - 1, g.gd));
}

const instant = (ms: number) => new Date(ms).toISOString().replace(/\.000Z$/, "Z");

/** A bucket as a time range: its Jalali year, quarter or month, a day's or a week's days (the last included) — or, where it runs
 * past the period it was picked from (the first month of «۹۰ روز اخیر»), its part inside, from instant to instant. */
function bucketRange(bucket: string, days: BucketDays, tr: TimeRange | null | undefined, period?: Period | null): TimeRange {
  const field = tr?.field ? { field: tr.field } : {};
  const start = dayStart(days.from), end = dayStart(days.to);
  const from = period ? parseInstant(period.from) : NaN, to = period ? parseInstant(period.to) : NaN;
  const cutStart = !Number.isNaN(from) && from > start, cutEnd = !Number.isNaN(to) && to < end;
  if (cutStart || cutEnd) return { ...field, preset: "custom", from: instant(cutStart ? from : start), to: instant(cutEnd ? to : end) };
  switch (bucket) {
    case "jalali_year":
      return { ...field, jalaliYear: days.year };
    case "jalali_quarter":
      return { ...field, jalaliYear: days.year, jalaliQuarter: days.quarter };
    case "jalali_month":
      return { ...field, jalaliYear: days.year, jalaliMonth: days.month };
    default:
      return { ...field, preset: "custom", from: days.from, to: days.last };
  }
}
