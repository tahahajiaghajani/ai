// A pivot of a result with two or three groupings: the last across, the others down (an outer grouping's values as lines that
// fold their inner ones), every measure under each value across, and the server's subtotals (`result.pivot`) — never added up
// here from the rows listed, which a cut result, an average or a median would get wrong. Pure: the table and its tests share it.
import type { QueryResult, ResultColumn, Row } from "../api";
import { cellLabel, dims as dimsOf, measures as measuresOf } from "../format";

export interface PivotLine {
  key: string;
  label: string;
  /** per value across: the result's row (a cell) or, on an outer grouping's line, its subtotal */
  cells: Record<string, Row | undefined>;
  /** over every value across */
  total?: Row;
  /** an outer grouping's value: its inner lines under it */
  group?: boolean;
  children?: PivotLine[];
  /** a row of the result with the line's values (a click on the line drills into them) */
  row?: Row;
}

export interface PivotModel {
  down: ResultColumn[];
  across: ResultColumn;
  measures: ResultColumn[];
  /** the values across, as the rows list them (a time bucket's in time order), each with a row of it */
  columns: { key: string; label: string; row?: Row }[];
  lines: PivotLine[];
  /** per value across over every line */
  columnTotals: Record<string, Row | undefined>;
  grandTotal?: Row;
  /** the server sent its subtotals (without them only the grand total is known) */
  exact: boolean;
  /** the server had more subtotals than it computes */
  tooMany: boolean;
}

/** A value as a key: null apart from the text "null", an object by its JSON. */
const keyOf = (v: unknown) => (v === null || v === undefined ? "\u0000" : typeof v === "object" ? JSON.stringify(v) : String(v));

/** The rows' distinct values of a grouping, in the order they come. */
function distinct(rows: Row[], key: string): Row[] {
  const seen = new Set<string>();
  return rows.filter((r) => {
    const k = keyOf(r[key]);
    if (seen.has(k)) return false;
    seen.add(k);
    return true;
  });
}

/** The pivot of a result with two or three groupings and a measure; null otherwise. */
export function pivotModel(result: QueryResult): PivotModel | null {
  const ds = dimsOf(result.columns);
  const measures = measuresOf(result.columns);
  if (ds.length < 2 || ds.length > 3 || !measures.length) return null;
  const across = ds[ds.length - 1];
  const down = ds.slice(0, -1);
  const rows = result.rows.filter((r) => !r.isOther);

  const columns = distinct(rows, across.key).map((r) => ({ key: keyOf(r[across.key]), label: cellLabel(r, across.key), value: r[across.key], row: r }));
  if (across.bucket)
    columns.sort((a, b) => (typeof a.value === "number" && typeof b.value === "number" ? a.value - b.value : a.key < b.key ? -1 : a.key > b.key ? 1 : 0));

  // the server's subtotals by the groupings they are by and their values
  const totals = new Map<string, Row>();
  for (const t of result.pivot?.totals ?? []) totals.set(t.by.join(",") + "|" + t.by.map((k) => keyOf(t[k])).join("\u001f"), t);
  const total = (by: string[], values: string[]) => totals.get(by.join(",") + "|" + values.join("\u001f"));
  const cell = new Map<string, Row>();
  for (const r of rows) cell.set([...down.map((d) => keyOf(r[d.key])), keyOf(r[across.key])].join("\u001f"), r);
  const cellsOf = (path: string[]) => Object.fromEntries(columns.map((c) => [c.key, cell.get([...path, c.key].join("\u001f"))]));

  const [outer, inner] = down;
  const lines: PivotLine[] = distinct(rows, outer.key).map((o) => {
    const ok = keyOf(o[outer.key]);
    if (!inner) return { key: ok, label: cellLabel(o, outer.key), cells: cellsOf([ok]), total: total([outer.key], [ok]), row: o };
    const children = distinct(rows.filter((r) => keyOf(r[outer.key]) === ok), inner.key).map((x) => {
      const ik = keyOf(x[inner.key]);
      return { key: `${ok}\u001f${ik}`, label: cellLabel(x, inner.key), cells: cellsOf([ok, ik]), total: total([outer.key, inner.key], [ok, ik]), row: x };
    });
    return {
      key: ok, label: cellLabel(o, outer.key), group: true, children, row: o,
      cells: Object.fromEntries(columns.map((c) => [c.key, total([outer.key, across.key], [ok, c.key])])),
      total: total([outer.key], [ok]),
    };
  });
  return {
    down, across, measures, lines,
    columns: columns.map(({ key, label, row }) => ({ key, label, row })),
    columnTotals: Object.fromEntries(columns.map((c) => [c.key, total([across.key], [c.key])])),
    grandTotal: result.totals ?? undefined,
    exact: !!result.pivot?.complete,
    tooMany: result.pivot?.complete === false,
  };
}
