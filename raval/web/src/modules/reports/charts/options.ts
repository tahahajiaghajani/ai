// ECharts options for report results. Right-to-left (category axes start at the right, value axes on the right,
// legends with the swatch after the text), Persian digits everywhere, the validated categorical palette in fixed
// order (never cycled: extra categories fold into «سایر»), a value axis per unit (a bar, line or area chart of one
// grouping draws two units on two axes, each measure as bars or a line; other charts show one unit at a time), thin
// marks with a surface gap, selective labels. A series or a category takes the colour the report's visual gives it
// (charts/colors.ts: a measure's by its column, a grouping's value by the value), as the server's PDF draws it.
import type { EChartsOption } from "echarts";
import { toGregorian, toJalaali, MONTHS } from "@/lib/jalali";
import { faDigits, faNum } from "@/lib/persian";
import type { QueryResult, ResultColumn, Row } from "../api";
import type { Goal, SeriesSetting } from "../api";
import { cellLabel, dims as dimsOf, fmt, fmtCompact, measures as measuresOf, num } from "../format";
import { gaugeBands, gaugeScale, goalStatus, type GoalStatus } from "./goals";
import { provinceGrouping } from "@/lib/provinces";
import { COLOR_TOKENS, colorsOf, HUES, textOn, valueKey } from "./colors";

export const FONT = "Vazirmatn, Tahoma, sans-serif";
/** Categorical slots (validated: adjacent CVD ΔE ≥ 11.8, normal-vision ≥ 20.5 on white): the palette's hues on a light
 * surface (charts/colors.ts). */
export const SERIES = COLOR_TOKENS.slice(0, HUES).map((t) => t.light);
/** Sequential blue, light → dark (heatmaps, calendar). */
export const SEQ = ["#cce3fd", "#9dc8f7", "#6aabf1", "#338ced", "#2370cd", "#1757ac", "#0e3d7e"];
/** Ordinal steps (funnel stages): the lightest still clears 2:1 on white. */
export const ORDINAL = ["#0e3d7e", "#0f4a96", "#1757ac", "#1b64be", "#2370cd", "#257de0", "#338ced", "#519ced", "#6aabf1", "#84b9f3"];
export const STATUS = { good: "#0aac23", warning: "#fbb315", serious: "#f18a59", critical: "#dc3c3d" };
/** Status colours behind text (table cells) and on a gauge's track: light enough for dark text. */
export const STATUS_SOFT: Record<GoalStatus, string> = { good: "#d4f2d9", warning: "#fdebb3", critical: "#f8cfcf" };
export const TEXT = "#1f2937";
export const TEXT2 = "#6b7280";
export const GRID = "#e9ecf1";
export const SURFACE = "#ffffff";
/** De-emphasis (previous period, «سایر»). */
export const MUTED = "#b8c0cc";
const OTHER = "سایر";
const MAX_SLOTS = 8;
/** Axis labels kept inside the chart by their measured boxes (ECharts 6 outer bounds). The older containLabel estimates
 * from sample labels and let the last rotated label of a right-to-left axis run off a narrow card («آذر ۱۴۰۵» read
 * «آذر ۴۰۵»). */
export const CONTAIN_LABELS = { outerBoundsMode: "same", outerBoundsContain: "axisLabel" } as const;

export interface ChartSettings {
  stacked?: boolean;
  /** the one measure column to draw */
  measure?: string;
  /** per measure column: target, red line, gauge scale, cell rules (the saved Visual's) */
  goals?: Record<string, Goal>;
  /** per measure column of a bar, line or area chart of one grouping: its mark and value axis (the saved Visual's) */
  series?: Record<string, SeriesSetting>;
  /** per measure column: the colour token of its series (the saved Visual's) */
  colors?: Record<string, string>;
  /** per value of a grouping (`valueKey`): the colour token of its series, part, stage or node (the saved Visual's) */
  categoryColors?: Record<string, string>;
  /** drawn on a dark surface: the tokens' and slots' dark steps */
  dark?: boolean;
}

const round = (v: number, d = 1) => Math.round(v * 10 ** d) / 10 ** d;
/** Data in a tooltip: ECharts shows a formatter's text as HTML, and labels are what people typed into forms. */
const esc = (v: unknown) => String(v ?? "").replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);
const pad = (n: number) => String(n).padStart(2, "0");
const CONTINUOUS = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"];

/** Key of the bucket containing now (Tehran time): the last bucket of a series that is still running. */
export function currentBucketKey(bucket?: string | null): string | null {
  if (!bucket || !CONTINUOUS.includes(bucket)) return null;
  const t = new Date(Date.now() + 210 * 60_000);
  const j = toJalaali(t.getUTCFullYear(), t.getUTCMonth() + 1, t.getUTCDate());
  switch (bucket) {
    case "day": return `${j.jy}-${pad(j.jm)}-${pad(j.jd)}`;
    case "jalali_month": return `${j.jy}-${pad(j.jm)}`;
    case "jalali_quarter": return `${j.jy}-Q${Math.floor((j.jm - 1) / 3) + 1}`;
    case "jalali_year": return String(j.jy);
    default: {
      const s = new Date(t.getTime() - ((t.getUTCDay() + 1) % 7) * 86_400_000);
      const w = toJalaali(s.getUTCFullYear(), s.getUTCMonth() + 1, s.getUTCDate());
      return `${w.jy}-${pad(w.jm)}-${pad(w.jd)}`;
    }
  }
}
const uniq = (xs: string[]) => Array.from(new Set(xs));
/** Whether a result has one measure (no date): the bars of its chart of one grouping, drawn alone (no previous period beside
 * them), wear their categories' colours — as the server's PDF decides (ReportPdf.Plot); a result of more measures is coloured
 * by its measures, whichever of them a chart draws. */
const oneMeasure = (result: QueryResult) => measuresOf(result.columns).filter((m) => m.type !== "date").length === 1;
/** Each label of a grouping and its value (the first row's): what a colour of the value is found by. */
function firstValues(rows: Row[], key: string): Map<string, unknown> {
  const out = new Map<string, unknown>();
  for (const r of rows) {
    const label = cellLabel(r, key);
    if (!out.has(label)) out.set(label, r[key]);
  }
  return out;
}

function base(): EChartsOption {
  return {
    color: SERIES,
    textStyle: { fontFamily: FONT, color: TEXT2 },
    animationDuration: 300,
    tooltip: {
      confine: true,
      borderColor: GRID,
      textStyle: { fontFamily: FONT, color: TEXT, fontSize: 12 },
      extraCssText: "direction: rtl; text-align: right; box-shadow: 0 4px 14px rgba(0,0,0,.08);",
    },
  };
}

const legend = (show: boolean): EChartsOption["legend"] =>
  show ? { type: "scroll", top: 0, right: 0, align: "right", itemWidth: 12, itemHeight: 8, itemGap: 14, textStyle: { color: TEXT2, fontFamily: FONT } } : { show: false };

/** Measures drawn together on one axis: the chosen one, or the first and those of its unit. */
export function chartMeasures(result: QueryResult, measure?: string): ResultColumn[] {
  const ms = measuresOf(result.columns).filter((m) => m.type !== "date");
  if (measure) {
    const m = ms.find((x) => x.key === measure);
    if (m) return [m];
  }
  if (ms.length === 0) return [];
  return ms.filter((m) => unitOf(m) === unitOf(ms[0]));
}

/** What an axis's labels read: a measure's format and unit. */
export const unitOf = (m: ResultColumn) => `${m.format ?? ""}\u001f${m.unit ?? ""}`;

export type Side = "right" | "left";
const SIDES: Side[] = ["right", "left"];
/** A measure as a bar, line or area chart draws it: its mark and its value axis. */
export interface PlannedSeries {
  measure: ResultColumn;
  type: "bar" | "line";
  axis: Side;
}

/** Whether the chart draws each measure as its own bars or line on up to two value axes: a bar, line or area chart of one
 * grouping, neither stacked nor showing a single measure. */
export function combines(result: QueryResult, type: string, s: ChartSettings = {}): boolean {
  return (type === "bar" || type === "line" || type === "area") && dimsOf(result.columns).length === 1 && !s.stacked && !s.measure;
}

/**
 * The measures a bar, line or area chart draws, each with its mark and value axis. A chart that does not combine them
 * draws the chosen measure, or the first and those of its unit, on the main axis. One that does draws them all on two
 * axes, each axis holding one unit (its labels read right for every measure on it): first the measures whose axis the
 * visual names (in column order, while that axis is free or holds their unit), then each of the others beside those of
 * its unit, else on a free axis, the main one (right) first; a measure the visual hides, or of a third unit, is not drawn
 * (were all hidden, none is). A measure's mark is the visual's, else the chart's own on the main axis and a line on the
 * second.
 */
export function seriesPlan(result: QueryResult, type: string, s: ChartSettings = {}): PlannedSeries[] {
  const mark: "bar" | "line" = type === "line" || type === "area" ? "line" : "bar";
  if (!combines(result, type, s)) return chartMeasures(result, s.measure).map((m) => ({ measure: m, type: mark, axis: "right" }));
  const all = measuresOf(result.columns).filter((m) => m.type !== "date");
  const shown = all.filter((m) => !s.series?.[m.key]?.hidden);
  const ms = shown.length ? shown : all;
  const held = new Map<Side, string>();
  const side = new Map<string, Side>();
  const put = (m: ResultColumn, at: Side) => {
    held.set(at, unitOf(m));
    side.set(m.key, at);
  };
  for (const m of ms) {
    const at = s.series?.[m.key]?.axis;
    if (at && SIDES.includes(at) && (held.get(at) ?? unitOf(m)) === unitOf(m)) put(m, at);
  }
  for (const m of ms) {
    if (side.has(m.key)) continue;
    const at = SIDES.find((x) => held.get(x) === unitOf(m)) ?? SIDES.find((x) => !held.has(x));
    if (at) put(m, at);
  }
  return ms.filter((m) => side.has(m.key)).map((m) => {
    const axis = side.get(m.key)!;
    const asked = s.series?.[m.key]?.type;
    return { measure: m, axis, type: asked === "bar" || asked === "line" ? asked : axis === "right" ? mark : "line" };
  });
}

/** The visual's series after one measure's change: every measure drawn keeps its mark and axis as drawn (moving one moves
 * no other), hidden ones stay hidden, and the change applies to that measure — given a mark or an axis, it is shown. */
export function changeSeries(result: QueryResult, type: string, s: ChartSettings, key: string, change: SeriesSetting): Record<string, SeriesSetting> {
  const next: Record<string, SeriesSetting> = {};
  for (const [k, v] of Object.entries(s.series ?? {})) if (v.hidden) next[k] = { hidden: true };
  for (const p of seriesPlan(result, type, s)) next[p.measure.key] = { type: p.type, axis: p.axis };
  const { hidden: _, ...was } = next[key] ?? {};
  next[key] = change.hidden ? { ...was, hidden: true } : { ...was, ...change };
  return next;
}

/** Whether a measure may go to that axis: it holds no other unit (a measure of another unit drawn on it). */
export function axisFree(plan: PlannedSeries[], side: Side, m: ResultColumn): boolean {
  return !plan.some((p) => p.axis === side && p.measure.key !== m.key && unitOf(p.measure) !== unitOf(m));
}

/** Groups beyond the eighth slot fold into «سایر» (largest first). */
function foldTop<T extends { name: string; value: number }>(items: T[], max = MAX_SLOTS): (T | { name: string; value: number; raw?: undefined })[] {
  if (items.length <= max) return items;
  const sorted = [...items].sort((a, b) => b.value - a.value);
  const keep = sorted.slice(0, max - 1);
  const rest = sorted.slice(max - 1).reduce((s, x) => s + x.value, 0);
  return [...keep, { name: OTHER, value: rest }];
}

/** The finest step the labels of an axis of that format tell apart (`fmt` rounds counts to whole numbers, durations and
 * sizes to tenths): finer ticks read «۰٫۲» of a count, or «۰ ساعت» seven times beside a line of cases that took seconds.
 * A duration or size axis also spans five steps at least, so values below a step lie flat at its foot. */
export const LABEL_STEP: Record<string, number> = { integer: 1, hours: 0.1, days: 0.1, seconds: 0.1, mb: 0.1 };

const valueAxis = (format: string | null | undefined, extra: Record<string, any> = {}) => {
  const step = format ? LABEL_STEP[format] : undefined;
  return {
    type: "value" as const,
    ...(step ? { minInterval: step } : {}),
    ...(step && format !== "integer" ? { max: (e: { max: number }) => Math.max(e.max, 5 * step) } : {}),
    splitLine: { lineStyle: { color: GRID } },
    axisLine: { show: false },
    axisTick: { show: false },
    axisLabel: { color: TEXT2, fontFamily: FONT, formatter: (v: number) => fmtCompact(v, format) },
    ...extra,
  };
};

const categoryAxis = (data: string[], extra: Record<string, any> = {}) => ({
  type: "category" as const,
  data,
  axisTick: { show: false },
  axisLine: { lineStyle: { color: GRID } },
  axisLabel: { color: TEXT2, fontFamily: FONT, hideOverlap: true },
  ...extra,
});

// ---------------------------------------------------------------------------------------------- bar / line
/** Bars and lines along the first grouping: a second grouping as series (one measure), else every measure the plan draws
 * (`seriesPlan`), against a second value axis on the left when they are of two units. */
function cartesian(result: QueryResult, type: string, s: ChartSettings): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const plan = seriesPlan(result, type, s);
  if (ds.length === 0 || plan.length === 0) return null;
  const ms = plan.map((p) => p.measure);
  const rows = result.rows;
  const colors = colorsOf(s);
  const horizontal = type === "hbar";
  const isLine = type === "line" || type === "area";
  const stacked = type === "stacked" || !!s.stacked;
  const fmtKey = ms[0].format;
  const unit = ms[0].unit;
  let categories: string[];
  // each with its mark, axis and measure (its own format in labels and the tooltip)
  let series: any[];
  const axisKeys = uniq(rows.map((r) => String(r[ds[0].key] ?? "")));
  const running = currentBucketKey(ds[0].bucket);
  const partialAt = running !== null && axisKeys[axisKeys.length - 1] === running ? axisKeys.length - 1 : -1;
  if (ds.length >= 2) {
    // first dimension on the axis, second as series (top seven + «سایر»)
    const m = ms[0];
    const d0 = ds[0];
    const d1 = ds[1];
    categories = uniq(rows.map((r) => cellLabel(r, d0.key)));
    const totals = new Map<string, number>();
    for (const r of rows) totals.set(cellLabel(r, d1.key), (totals.get(cellLabel(r, d1.key)) ?? 0) + (num(r[m.key]) ?? 0));
    const ordered = [...totals.entries()].sort((a, b) => b[1] - a[1]).map(([k]) => k);
    const shown = ordered.length > MAX_SLOTS ? ordered.slice(0, MAX_SLOTS - 1) : ordered;
    const group = (label: string) => (shown.includes(label) ? label : OTHER);
    const names = ordered.length > MAX_SLOTS ? [...shown, OTHER] : shown;
    const cell = new Map<string, number>();
    for (const r of rows) {
      const k = cellLabel(r, d0.key) + "\u001f" + group(cellLabel(r, d1.key));
      cell.set(k, (cell.get(k) ?? 0) + (num(r[m.key]) ?? 0));
    }
    // each series in its value's colour (the first value of its label), else its slot
    const raw = firstValues(rows, d1.key);
    series = names.map((name, i) => ({
      name,
      data: categories.map((c) => cell.get(c + "\u001f" + name) ?? (isLine ? null : 0)),
      itemStyle: name === OTHER ? { color: MUTED } : { color: colors.value(raw.get(name)) ?? colors.slot(i) },
      mark: plan[0].type, axis: plan[0].axis, measure: m,
    }));
  } else {
    const d0 = ds[0];
    categories = rows.map((r) => cellLabel(r, d0.key));
    series = plan.map((p, i) => ({
      name: p.measure.label,
      data: rows.map((r) => (r.isOther ? { value: num(r[p.measure.key]), itemStyle: { color: MUTED } } : num(r[p.measure.key]))),
      itemStyle: { color: colors.measure(p.measure.key) ?? colors.slot(i) },
      mark: p.type, axis: p.axis, measure: p.measure,
    }));
    const prevKey = ms[0].key + "Prev";
    if (result.comparePeriod && rows.some((r) => r[prevKey] !== undefined)) {
      series.push({
        name: `${ms[0].label} (${result.comparePeriod.label})`, data: rows.map((r) => num(r[prevKey])), itemStyle: { color: MUTED },
        mark: plan[0].type, axis: plan[0].axis, measure: ms[0],
      });
    }
    // the bars of a result of one measure, drawn alone: each in its category's colour, when the visual gives one
    if (series.length === 1 && series[0].mark === "bar" && oneMeasure(result)) {
      const only = series[0];
      only.data = rows.map((r, i) => {
        const own = r.isOther ? undefined : colors.value(r[d0.key]);
        return own ? { value: num(r[only.measure.key]), itemStyle: { color: own } } : only.data[i];
      });
    }
  }
  const sides = uniq(series.map((x) => x.axis)) as Side[];
  const dual = !horizontal && sides.length === 2;
  const bars = series.some((x) => x.mark === "bar");
  const single = series.length === 1;
  const fewBars = categories.length <= 15;
  // the running period (this month so far) is drawn lighter / hollow: it is not comparable yet
  if (partialAt >= 0)
    series = series.map((x) => ({
      ...x,
      data: x.data.map((d: any, i: number) => (i !== partialAt || d === null ? d : {
        ...(typeof d === "object" ? d : { value: d }),
        itemStyle: { ...(typeof d === "object" ? d.itemStyle : {}), opacity: 0.45 },
        symbol: "emptyCircle",
      })),
    }));
  series = series.map((x) => {
    const m: ResultColumn = x.measure;
    const common = {
      name: x.name,
      data: x.data,
      itemStyle: x.itemStyle,
      emphasis: { focus: "series" as const },
      yAxisIndex: dual && x.axis === "left" ? 1 : undefined,
      // every value in its own measure's format, whichever axis it is against
      tooltip: { valueFormatter: (v: any) => fmt(v, m.format, m.unit) },
    };
    if (x.mark === "line") {
      return {
        ...common,
        type: "line",
        symbol: "circle",
        symbolSize: 8,
        showSymbol: categories.length <= 40,
        connectNulls: false,
        stack: stacked ? "total" : undefined,
        lineStyle: { width: 2, color: x.itemStyle?.color, type: "solid" as const },
        itemStyle: { ...x.itemStyle, borderColor: SURFACE, borderWidth: 2 },
        areaStyle: type === "area" || stacked ? { opacity: 0.1 } : undefined,
        endLabel: single && categories.length > 1 ? { show: true, color: TEXT, fontFamily: FONT, formatter: (p: any) => fmtCompact(p.value, m.format) } : undefined,
      };
    }
    return {
      ...common,
      type: "bar",
      barMaxWidth: 24,
      barGap: "12%",
      stack: stacked ? "total" : undefined,
      itemStyle: stacked
        ? { ...x.itemStyle, borderColor: SURFACE, borderWidth: 1 }
        : { ...x.itemStyle, borderRadius: horizontal ? [4, 0, 0, 4] : [4, 4, 0, 0] },
      label: single && fewBars && !stacked
        ? { show: true, position: horizontal ? "left" : "top", color: TEXT2, fontFamily: FONT, fontSize: 11, formatter: (p: any) => fmtCompact(p.value, m.format) }
        : undefined,
    };
  });
  const longLabels = categories.reduce((a, c) => a + c.length, 0) / Math.max(1, categories.length) > 8;
  const cat = categoryAxis(categories, horizontal
    ? { inverse: true, position: "right" }
    // up to eight upright labels each get theirs (ECharts' own spacing left out every other one when the longest was wider
    // than its slot, though none touched); only labels that would run into each other are dropped
    : { inverse: true, axisLabel: { color: TEXT2, fontFamily: FONT, hideOverlap: true, rotate: !horizontal && categories.length > 8 && longLabels ? 35 : 0,
        ...(categories.length <= 8 ? { interval: 0 } : {}) } });
  // an axis of its side's unit; of two, the second's ticks at the first's lines (its own lines not drawn), and the legend
  // names the measures against it — names above the axes would run into each other on a narrow card
  const axisOf = (side: Side) =>
    valueAxis(plan.find((p) => p.axis === side)!.measure.format, { position: side, ...(dual && side === "left" ? { alignTicks: true, splitLine: { show: false } } : {}) });
  const val = horizontal ? valueAxis(fmtKey, { inverse: true }) : dual ? SIDES.map(axisOf) : axisOf(sides[0]);
  const second = new Set(series.filter((x) => x.yAxisIndex === 1).map((x) => x.name as string));
  return {
    ...base(),
    legend: series.length > 1 ? { ...(legend(true) as object), formatter: (name: string) => (second.has(name) ? `${name} (محور چپ)` : name) } : legend(false),
    grid: { left: 12, right: 12, top: series.length > 1 ? 40 : 24, bottom: 8, ...CONTAIN_LABELS },
    tooltip: {
      ...(base().tooltip as object),
      trigger: "axis",
      axisPointer: { type: bars ? "shadow" : "line", lineStyle: { color: MUTED } },
      valueFormatter: (v: any) => fmt(v, fmtKey, unit),
    },
    xAxis: horizontal ? val : cat,
    yAxis: horizontal ? cat : val,
    dataZoom: isLine && categories.length > 120 ? [{ type: "inside" }] : undefined,
    series,
  } as EChartsOption;
}

// ---------------------------------------------------------------------------------------------- part to whole
function pie(result: QueryResult, donut: boolean, s: ChartSettings): EChartsOption | null {
  const d0 = dimsOf(result.columns)[0];
  const m = chartMeasures(result, s.measure)[0];
  if (!d0 || !m) return null;
  const items = foldTop(result.rows.map((r) => ({ name: cellLabel(r, d0.key), value: Math.max(0, num(r[m.key]) ?? 0), raw: r[d0.key] })));
  const colors = colorsOf(s);
  return {
    ...base(),
    legend: { type: "scroll", bottom: 0, left: "center", align: "right", itemWidth: 12, itemHeight: 8, textStyle: { color: TEXT2, fontFamily: FONT } },
    tooltip: {
      ...(base().tooltip as object),
      trigger: "item",
      formatter: (p: any) => `${p.marker} ${esc(p.name)}: ${fmt(p.value, m.format, m.unit)} (${faNum(round(p.percent))}٪)`,
    },
    series: [{
      type: "pie",
      radius: donut ? ["40%", "62%"] : [0, "62%"],
      center: ["50%", "45%"],
      avoidLabelOverlap: true,
      itemStyle: { borderColor: SURFACE, borderWidth: 2, borderRadius: 4 },
      label: { color: TEXT2, fontFamily: FONT, formatter: (p: any) => `${p.name}\n${faNum(round(p.percent))}٪` },
      labelLine: { length: 8, length2: 8, lineStyle: { color: MUTED } },
      data: items.map((it, i) => ({
        name: it.name, value: it.value,
        itemStyle: { color: it.name === OTHER ? MUTED : colors.value(it.raw) ?? colors.slot(i) },
      })),
    }],
  } as EChartsOption;
}

/** A funnel draws every stage, each in its own colour: no more than this many (the server's ChartAdvisor.MaxFunnelStages). */
export const MAX_FUNNEL_STAGES = ORDINAL.length;

/** The rows of a funnel in its stages' order — the server's (a select's options, process steps by when they come in their
 * cases), else as listed —, or null when it cannot draw them all: fewer than two or more than ten, or the top groups of a
 * cut list. Never by size: a later step with more items (rework) must not jump ahead. */
export function funnelRows(result: QueryResult): Row[] | null {
  const d0 = dimsOf(result.columns)[0];
  const rows = result.rows.filter((r) => !r.isOther);
  if (!d0 || result.truncated || rows.length < 2 || rows.length > MAX_FUNNEL_STAGES) return null;
  const order = new Map((result.stages ?? []).map((v, i) => [v, i]));
  const rank = (r: Row) => order.get(String(r[d0.key])) ?? Number.MAX_SAFE_INTEGER;
  return rows.map((r, i) => ({ r, i })).sort((a, b) => rank(a.r) - rank(b.r) || a.i - b.i).map((x) => x.r);
}

/** Stages top to bottom in their order, each as wide as its value, with the conversion from the first stage (label) and
 * from the first and the previous one (tooltip). */
function funnel(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const d0 = dimsOf(result.columns)[0];
  const m = chartMeasures(result, s.measure)[0];
  const rows = funnelRows(result);
  if (!d0 || !m || !rows) return null;
  const items = rows.map((r) => ({ name: cellLabel(r, d0.key), value: Math.max(0, num(r[m.key]) ?? 0) }));
  // a stage in its value's colour, else the blues of its place; its text white or the ink, as reads on it
  const colors = colorsOf(s);
  const own = rows.map((r) => colors.value(r[d0.key]));
  const share = (i: number, of: number) => (items[of].value > 0 ? fmt(items[i].value / items[of].value, "percent") : "—");
  return {
    ...base(),
    tooltip: {
      ...(base().tooltip as object),
      trigger: "item",
      formatter: (p: any) => {
        const i: number = p.dataIndex;
        const head = `${esc(p.name)}: ${fmt(p.value, m.format, m.unit)}`;
        if (!i) return head;
        return `${head}<br/>نسبت به «${esc(items[0].name)}»: ${share(i, 0)}<br/>نسبت به «${esc(items[i - 1].name)}»: ${share(i, i - 1)}`;
      },
    },
    series: [{
      type: "funnel",
      left: "8%",
      right: "8%",
      top: 8,
      bottom: 8,
      sort: "none",
      // widths by value (ECharts' own scale ends at 100)
      min: 0,
      max: Math.max(1, ...items.map((it) => it.value)),
      gap: 2,
      minSize: "10%",
      label: {
        position: "inside",
        fontFamily: FONT,
        formatter: (p: any) => `${p.name}  ${fmtCompact(p.value, m.format)}${p.dataIndex ? `  (${share(p.dataIndex, 0)})` : ""}`,
      },
      itemStyle: { borderColor: SURFACE, borderWidth: 1 },
      data: items.map((it, i) => ({
        ...it,
        itemStyle: { color: own[i] ?? ORDINAL[i] },
        label: { color: own[i] ? textOn(own[i]!) : i < 7 ? "#ffffff" : TEXT },
      })),
    }],
  } as EChartsOption;
}

function treemap(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const m = chartMeasures(result, s.measure)[0];
  if (ds.length === 0 || !m) return null;
  const colors = colorsOf(s);
  // a block in its value's colour (its text white or the ink, as reads on it)
  const painted = (color: string | undefined) => (color ? { itemStyle: { color }, label: { color: textOn(color) }, upperLabel: { color: textOn(color) } } : null);
  let data: any[];
  if (ds.length === 1) {
    data = result.rows.map((r) => ({
      name: cellLabel(r, ds[0].key), value: Math.max(0, num(r[m.key]) ?? 0), itemStyle: { color: colors.slot(0) },
      ...painted(colors.value(r[ds[0].key])),
    }));
  } else {
    const parents = new Map<string, { name: string; value: number }[]>();
    const raw = firstValues(result.rows, ds[0].key);
    for (const r of result.rows) {
      const p = cellLabel(r, ds[0].key);
      if (!parents.has(p)) parents.set(p, []);
      parents.get(p)!.push({ name: cellLabel(r, ds[1].key), value: Math.max(0, num(r[m.key]) ?? 0) });
    }
    const groups = foldTop([...parents.entries()].map(([name, children]) => ({ name, value: children.reduce((a, c) => a + c.value, 0), children })));
    data = groups.map((g, i) => {
      const own = g.name === OTHER ? undefined : colors.value(raw.get(g.name));
      const ink = own ? { label: { color: textOn(own) } } : null;
      return {
        name: g.name,
        value: g.value,
        children: (g as any).children?.map((c: any) => ({ ...c, ...ink })),
        itemStyle: { color: g.name === OTHER ? MUTED : own ?? colors.slot(i) },
        ...(own ? { upperLabel: { color: textOn(own) } } : null),
      };
    });
  }
  return {
    ...base(),
    tooltip: { ...(base().tooltip as object), trigger: "item", formatter: (p: any) => `${esc(p.treePathInfo?.slice(1).map((x: any) => x.name).join(" / ") ?? p.name)}: ${fmt(p.value, m.format, m.unit)}` },
    series: [{
      type: "treemap",
      roam: false,
      nodeClick: false,
      breadcrumb: { show: false },
      left: 0,
      right: 0,
      top: 0,
      bottom: 0,
      label: { show: true, color: "#ffffff", fontFamily: FONT, formatter: (p: any) => `${p.name}\n${fmtCompact(p.value, m.format)}` },
      upperLabel: { show: ds.length > 1, height: 22, color: "#ffffff", fontFamily: FONT },
      itemStyle: { borderColor: SURFACE, borderWidth: 2, gapWidth: 2 },
      levels: [{ itemStyle: { borderColor: SURFACE, borderWidth: 2, gapWidth: 2 } }, { itemStyle: { borderColor: SURFACE, borderWidth: 1, gapWidth: 1 } }],
      data,
    }],
  } as EChartsOption;
}

// ---------------------------------------------------------------------------------------------- two dimensions
/** Room under a heatmap's x axis for its colour scale (a horizontal visual map at the foot) and the values its handles write. */
export const SCALE_ROOM = 80;

function heatmap(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const m = chartMeasures(result, s.measure)[0];
  if (ds.length < 2 || !m) return null;
  const xs = uniq(result.rows.map((r) => cellLabel(r, ds[0].key)));
  const ys = uniq(result.rows.map((r) => cellLabel(r, ds[1].key)));
  const data = result.rows.map((r) => [xs.indexOf(cellLabel(r, ds[0].key)), ys.indexOf(cellLabel(r, ds[1].key)), num(r[m.key]) ?? 0]);
  const values = data.map((d) => d[2] as number);
  return {
    ...base(),
    // the scale's handles write their values above it: a row of their own, or «۰» and «۱» read as more groups of the x axis
    grid: { left: 12, right: 12, top: 12, bottom: SCALE_ROOM, ...CONTAIN_LABELS },
    tooltip: { ...(base().tooltip as object), trigger: "item", formatter: (p: any) => `${esc(xs[p.value[0]])} · ${esc(ys[p.value[1]])}: ${fmt(p.value[2], m.format, m.unit)}` },
    xAxis: categoryAxis(xs, { inverse: true, splitArea: { show: false } }),
    yAxis: categoryAxis(ys, { position: "right", splitArea: { show: false } }),
    visualMap: {
      dimension: 2,
      min: Math.min(0, ...values),
      max: Math.max(1, ...values),
      calculable: true,
      orient: "horizontal",
      left: "center",
      bottom: 0,
      itemHeight: 120,
      text: ["بیشتر", "کمتر"],
      textStyle: { color: TEXT2, fontFamily: FONT },
      inRange: { color: SEQ },
      formatter: (v: any) => fmtCompact(v, m.format),
    },
    series: [{
      type: "heatmap",
      data,
      label: { show: data.length <= 80, fontFamily: FONT, fontSize: 11, formatter: (p: any) => fmtCompact(p.value[2], m.format) },
      itemStyle: { borderColor: SURFACE, borderWidth: 2 },
      emphasis: { itemStyle: { borderColor: TEXT, borderWidth: 1 } },
    }],
  } as EChartsOption;
}

function sankey(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const m = chartMeasures(result, s.measure)[0];
  if (ds.length < 2 || !m) return null;
  const sources = uniq(result.rows.map((r) => cellLabel(r, ds[0].key)));
  // a node in its value's colour, else its side's
  const colors = colorsOf(s);
  const fromRaw = firstValues(result.rows, ds[0].key);
  const toRaw = firstValues(result.rows, ds[1].key);
  // the same label on both sides would make a cycle: targets get an invisible mark
  const target = (label: string) => (sources.includes(label) ? label + "‌" : label);
  const targets = uniq(result.rows.map((r) => target(cellLabel(r, ds[1].key))));
  const links = result.rows
    .map((r) => ({ source: cellLabel(r, ds[0].key), target: target(cellLabel(r, ds[1].key)), value: Math.max(0, num(r[m.key]) ?? 0) }))
    .filter((l) => l.value > 0);
  return {
    ...base(),
    tooltip: { ...(base().tooltip as object), trigger: "item", formatter: (p: any) => (p.dataType === "edge" ? `${esc(p.data.source)} ← ${esc(p.data.target)}: ${fmt(p.data.value, m.format, m.unit)}` : esc(p.name)) },
    series: [{
      type: "sankey",
      left: 8,
      right: 110,
      top: 8,
      bottom: 8,
      nodeWidth: 12,
      nodeGap: 10,
      draggable: false,
      emphasis: { focus: "adjacency" },
      lineStyle: { color: "gradient", opacity: 0.3, curveness: 0.5 },
      label: { color: TEXT, fontFamily: FONT },
      data: [
        ...sources.map((n) => ({ name: n, itemStyle: { color: colors.value(fromRaw.get(n)) ?? colors.slot(0), borderWidth: 0 } })),
        ...targets.map((n) => ({ name: n, itemStyle: { color: colors.value(toRaw.get(n.replace(/‌$/, ""))) ?? colors.slot(1), borderWidth: 0 } })),
      ],
      links,
    }],
  } as EChartsOption;
}

function radar(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const ms = measuresOf(result.columns).filter((m) => m.type !== "date");
  if (ds.length === 0 || ms.length === 0) return null;
  let indicator: { name: string; max: number }[];
  let data: { name: string; value: number[] }[];
  // a group's polygon in its value's colour
  const colors = colorsOf(s);
  const raw = firstValues(result.rows, ds[0].key);
  const nice = (v: number) => (v <= 0 ? 1 : v * 1.1);
  if (ds.length === 1) {
    if (ms.length < 3) return null;
    const rows = result.rows.filter((r) => !r.isOther).slice(0, MAX_SLOTS);
    indicator = ms.map((m) => ({ name: m.label, max: nice(Math.max(...rows.map((r) => num(r[m.key]) ?? 0))) }));
    data = rows.map((r) => ({ name: cellLabel(r, ds[0].key), value: ms.map((m) => num(r[m.key]) ?? 0) }));
  } else {
    const m = ms[0];
    const axes = uniq(result.rows.map((r) => cellLabel(r, ds[1].key)));
    const groups = uniq(result.rows.map((r) => cellLabel(r, ds[0].key))).slice(0, MAX_SLOTS);
    const cell = new Map(result.rows.map((r) => [cellLabel(r, ds[0].key) + "\u001f" + cellLabel(r, ds[1].key), num(r[m.key]) ?? 0]));
    indicator = axes.map((a) => ({ name: a, max: nice(Math.max(...groups.map((g) => cell.get(g + "\u001f" + a) ?? 0))) }));
    data = groups.map((g) => ({ name: g, value: axes.map((a) => cell.get(g + "\u001f" + a) ?? 0) }));
  }
  return {
    ...base(),
    legend: { ...(legend(data.length > 1) as object), top: "bottom" },
    tooltip: { ...(base().tooltip as object), trigger: "item" },
    radar: { indicator, shape: "polygon", radius: "65%", splitArea: { show: false }, splitLine: { lineStyle: { color: GRID } }, axisLine: { lineStyle: { color: GRID } }, axisName: { color: TEXT2, fontFamily: FONT } },
    series: [{
      type: "radar",
      symbolSize: 6,
      lineStyle: { width: 2 },
      areaStyle: { opacity: 0.1 },
      data: data.map((d, i) => {
        const color = colors.value(raw.get(d.name)) ?? colors.slot(i);
        return { ...d, itemStyle: { color }, lineStyle: { color, width: 2 } };
      }),
    }],
  } as EChartsOption;
}

/** A bubble's diameter in pixels: its area grows with the value (the square root of its share of the largest), between
 * BUBBLE_MIN and BUBBLE_MAX so that the smallest stays visible and the largest does not cover the rest; none below zero. */
export const BUBBLE_MIN = 6;
export const BUBBLE_MAX = 48;
export function bubbleSize(value: number | null, largest: number): number {
  if (value === null || !(value > 0) || !(largest > 0)) return BUBBLE_MIN;
  return Math.max(BUBBLE_MIN, Math.min(BUBBLE_MAX, BUBBLE_MAX * Math.sqrt(value / largest)));
}

/** One point per group, the first two measures on the axes. A bubble chart takes the third as the point's size and colours
 * its groups (of more than eight the seven largest, the rest grey as «سایر»), the largest drawn first so that none hides a
 * smaller one. The tooltip gives every value in its own format. */
function scatter(result: QueryResult, bubble: boolean, s: ChartSettings = {}): EChartsOption | null {
  const ds = dimsOf(result.columns);
  const ms = measuresOf(result.columns).filter((m) => m.type !== "date");
  if (ms.length < (bubble ? 3 : 2)) return null;
  const colors = colorsOf(s);
  const raw = ds[0] ? firstValues(result.rows, ds[0].key) : new Map<string, unknown>();
  const shown = ms.slice(0, bubble ? 3 : 2);
  const [mx, my, mz] = shown;
  const points = result.rows.filter((r) => !r.isOther).map((r) => ({ name: ds[0] ? cellLabel(r, ds[0].key) : "", value: shown.map((m) => num(r[m.key])) }));
  const mark = { borderColor: SURFACE, borderWidth: 2, opacity: 0.9 };
  let series: any[];
  if (!bubble) series = [{ type: "scatter", symbolSize: 10, data: points, itemStyle: { color: SERIES[0], ...mark } }];
  else {
    const largest = Math.max(0, ...points.map((p) => p.value[2] ?? 0));
    const sized = points
      .map((p) => ({ ...p, symbolSize: bubbleSize(p.value[2], largest) }))
      .sort((a, b) => (b.value[2] ?? 0) - (a.value[2] ?? 0));
    const bubbles = { ...mark, opacity: 0.8 };
    if (!ds.length) series = [{ type: "scatter", data: sized, itemStyle: { color: SERIES[0], ...bubbles } }];
    else {
      const keep = sized.length > MAX_SLOTS ? MAX_SLOTS - 1 : sized.length;
      series = sized.slice(0, keep).map((p, i) => ({ type: "scatter", name: p.name, data: [p], itemStyle: { color: colors.value(raw.get(p.name)) ?? colors.slot(i), ...bubbles } }));
      if (sized.length > keep) series.push({ type: "scatter", name: OTHER, data: sized.slice(keep), z: 1, itemStyle: { color: MUTED, ...bubbles } });
    }
    series = series.map((x) => ({ ...x, emphasis: { focus: "series" } }));
  }
  const axisName = { nameTextStyle: { color: TEXT2, fontFamily: FONT } };
  const many = series.length > 1;
  return {
    ...base(),
    legend: legend(many),
    // the value axis's name stands above it: under the legend, not on it
    grid: { left: 16, right: 16, top: many ? 56 : 24, bottom: bubble ? 56 : 36, ...CONTAIN_LABELS },
    tooltip: {
      ...(base().tooltip as object),
      trigger: "item",
      formatter: (p: any) => (p.name ? esc(p.name) + "<br/>" : "") + shown.map((m, i) => `${esc(m.label)}: ${fmt(p.value[i], m.format, m.unit)}`).join("<br/>"),
    },
    xAxis: valueAxis(mx.format, { name: mx.label, nameLocation: "middle", nameGap: 30, ...axisName }),
    yAxis: valueAxis(my.format, { name: my.label, ...axisName }),
    // what a bubble's size stands for, on a printed chart too
    graphic: bubble ? [{ type: "text", right: 16, bottom: 0, style: { text: `اندازهٔ حباب: ${mz.label}`, fill: TEXT2, fontFamily: FONT, fontSize: 12 } }] : undefined,
    series,
  } as EChartsOption;
}

/** One value on an arc: on the goal's scale with its red, amber and green track, a mark at the target, the bar in the colour of
 * where the value stands; without a goal, from zero to a round number above the value (a ratio's to 100%). */
function gauge(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const m = chartMeasures(result, s.measure)[0];
  if (!m) return null;
  const row: Row | undefined = result.totals ?? result.rows[0];
  const v = num(row?.[m.key]) ?? 0;
  const goal = s.goals?.[m.key];
  const { min, max } = gaugeScale(v, goal, m.format === "percent");
  const bands = gaugeBands(goal, min, max);
  const status = goalStatus(v, goal);
  const arc = { type: "gauge" as const, min, max, startAngle: 210, endAngle: -30, axisTick: { show: false }, splitLine: { show: false }, axisLabel: { show: false }, anchor: { show: false } };
  const target = goal?.target ?? null;
  const series: any[] = [{
    ...arc,
    progress: { show: true, width: bands ? 8 : 14, roundCap: !bands, itemStyle: { color: status ? STATUS[status] : SERIES[0] } },
    axisLine: { roundCap: !bands, lineStyle: { width: 14, color: bands ? bands.map(([at, st]) => [at, STATUS_SOFT[st]]) : [[1, "#e3edf9"]] } },
    pointer: { show: false },
    title: { show: true, offsetCenter: [0, "38%"], color: TEXT2, fontFamily: FONT, fontSize: 13 },
    detail: { offsetCenter: [0, "0%"], color: TEXT, fontFamily: FONT, fontSize: 26, fontWeight: 600, formatter: (x: number) => fmtCompact(x, m.format) },
    data: [{ value: v, name: target === null ? m.label : `${m.label} · هدف ${fmtCompact(target, m.format)}` }],
  }];
  // the target: a mark across the track that stays where it is
  if (target !== null)
    series.push({
      ...arc,
      z: 3,
      axisLine: { show: false },
      progress: { show: false },
      pointer: { show: true, icon: "rect", width: 3, length: "22%", offsetCenter: [0, "-80%"], itemStyle: { color: TEXT } },
      title: { show: false },
      detail: { show: false },
      silent: true,
      data: [{ value: Math.min(max, Math.max(min, target)), name: "هدف" }],
    });
  return { ...base(), series } as EChartsOption;
}

// ---------------------------------------------------------------------------------------------- Jalali calendar heatmap
const WEEKDAYS = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];
const DAY = 86_400_000;

function jalaliKeyToUtc(key: string): number | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(key);
  if (!m) return null;
  const g = toGregorian(+m[1], +m[2], +m[3]);
  return Date.UTC(g.gy, g.gm - 1, g.gd);
}

/** Weeks as columns (right to left), Saturday … Friday as rows, Jalali month names where a month starts. */
function calendar(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const d0 = dimsOf(result.columns)[0];
  const m = chartMeasures(result, s.measure)[0];
  if (!d0 || d0.bucket !== "day" || !m) return null;
  const byDay = new Map<number, { key: string; value: number }>();
  for (const r of result.rows) {
    const t = jalaliKeyToUtc(String(r[d0.key] ?? ""));
    if (t !== null) byDay.set(t, { key: String(r[d0.key]), value: num(r[m.key]) ?? 0 });
  }
  if (byDay.size === 0) return null;
  const days = [...byDay.keys()].sort((a, b) => a - b);
  const weekday = (t: number) => (new Date(t).getUTCDay() + 1) % 7;
  const start = days[0] - weekday(days[0]) * DAY;
  const end = days[days.length - 1];
  const weeks = Math.floor((end - start) / DAY / 7) + 1;
  const labels: string[] = Array(weeks).fill("");
  const data: any[] = [];
  let lastMonth = "";
  for (let t = days[0]; t <= end; t += DAY) {
    const w = Math.floor((t - start) / DAY / 7);
    const hit = byDay.get(t);
    const key = hit?.key ?? keyOf(t);
    const month = key.slice(0, 7);
    if (month !== lastMonth) {
      labels[w] = MONTHS[+key.slice(5, 7) - 1];
      lastMonth = month;
    }
    data.push([w, weekday(t), hit?.value ?? 0, key]);
  }
  const values = data.map((d) => d[2] as number);
  return {
    ...base(),
    grid: { left: 8, right: 8, top: 8, bottom: SCALE_ROOM, ...CONTAIN_LABELS },
    tooltip: { ...(base().tooltip as object), trigger: "item", formatter: (p: any) => `${faDigits(String(p.data[3]).replace(/-/g, "/"))}: ${fmt(p.data[2], m.format, m.unit)}` },
    xAxis: {
      type: "category",
      data: labels.map((_, i) => String(i)),
      inverse: true,
      axisTick: { show: false },
      axisLine: { show: false },
      axisLabel: { interval: 0, color: TEXT2, fontFamily: FONT, formatter: (_: string, i: number) => labels[i] ?? "" },
      splitArea: { show: false },
    },
    yAxis: { type: "category", data: WEEKDAYS, inverse: true, position: "right", axisTick: { show: false }, axisLine: { show: false }, axisLabel: { color: TEXT2, fontFamily: FONT } },
    visualMap: {
      dimension: 2,
      min: 0,
      max: Math.max(1, ...values),
      calculable: true,
      orient: "horizontal",
      left: "center",
      bottom: 0,
      itemHeight: 120,
      text: ["بیشتر", "کمتر"],
      textStyle: { color: TEXT2, fontFamily: FONT },
      inRange: { color: SEQ },
      formatter: (v: any) => fmtCompact(v, m.format),
    },
    series: [{ type: "heatmap", data, itemStyle: { borderColor: SURFACE, borderWidth: 2, borderRadius: 2 }, emphasis: { itemStyle: { borderColor: TEXT, borderWidth: 1 } } }],
  } as EChartsOption;
}

function keyOf(utc: number): string {
  const d = new Date(utc);
  const j = toJalaali(d.getUTCFullYear(), d.getUTCMonth() + 1, d.getUTCDate());
  return `${j.jy}-${String(j.jm).padStart(2, "0")}-${String(j.jd).padStart(2, "0")}`;
}

/** Height a calendar needs (seven rows of cells plus the scale). */
export const CALENDAR_HEIGHT = 7 * 24 + 90;

// ---------------------------------------------------------------------------------------------- map of Iran
/** The name the map of Iran is registered under (charts/map.ts loads it). */
export const IRAN_MAP = "iran";

/** A measure by provinces as the map draws it (lib/provinces: names and codes however written): each province's value —
 * several groups naming one add up for a count or a sum, else the first stands —, and the groups the map does not draw
 * (named no province, or one drawn already) to say so under it. Null when the result is not by provinces. */
export function provinceValues(result: QueryResult, s: ChartSettings = {}): { measure: ResultColumn; values: Map<string, number>; notDrawn: string[] } | null {
  const m = chartMeasures(result, s.measure)[0];
  const g = provinceGrouping(result);
  if (!m || !g) return null;
  const d0 = dimsOf(result.columns)[0];
  const additive = m.agg === "count" || m.agg === "sum";
  const values = new Map<string, number>();
  const notDrawn = [...g.unmatched];
  for (const { row, province } of g.rows) {
    const v = num(row[m.key]);
    if (v === null) continue;
    const had = values.get(province.name);
    if (had === undefined) values.set(province.name, v);
    else if (additive) values.set(province.name, had + v);
    else notDrawn.push(`${cellLabel(row, d0.key)} (تکرار ${province.name})`);
  }
  return { measure: m, values, notDrawn };
}

/** A measure by provinces on the map of Iran (registered by charts/map.ts): each province in the colour of its value on the
 * sequential scale, whose legend reads in Persian digits; a province without a value grey; names and values on hover. */
function provinceMap(result: QueryResult, s: ChartSettings): EChartsOption | null {
  const pv = provinceValues(result, s);
  if (!pv || pv.values.size === 0) return null;
  const { measure: m, values } = pv;
  const vs = [...values.values()];
  const lo = Math.min(0, ...vs);
  const hi = Math.max(...vs);
  return {
    ...base(),
    tooltip: {
      ...(base().tooltip as object),
      trigger: "item",
      formatter: (p: any) => `${esc(p.name)}: ${values.has(p.name) ? fmt(values.get(p.name), m.format, m.unit) : "بدون داده"}`,
    },
    visualMap: {
      type: "continuous",
      min: lo,
      max: hi > lo ? hi : lo + 1,
      calculable: true,
      orient: "vertical",
      left: 8,
      bottom: 8,
      itemHeight: 110,
      text: ["بیشتر", "کمتر"],
      textStyle: { color: TEXT2, fontFamily: FONT },
      inRange: { color: SEQ },
      formatter: (v: any) => fmtCompact(v, m.format),
    },
    series: [{
      type: "map",
      map: IRAN_MAP,
      roam: false,
      // a degree of longitude drawn as long as it is at Iran's latitude (about 32°)
      aspectScale: 0.85,
      top: 8,
      bottom: 8,
      left: 16,
      right: 16,
      label: { show: false },
      itemStyle: { areaColor: GRID, borderColor: SURFACE, borderWidth: 1 },
      emphasis: { label: { show: true, color: TEXT, fontFamily: FONT }, itemStyle: { areaColor: SERIES[3], borderColor: TEXT, borderWidth: 1 } },
      select: { disabled: true },
      data: [...values].map(([name, value]) => ({ name, value })),
    }],
  } as EChartsOption;
}

// ---------------------------------------------------------------------------------------------- colours
/** What a colour of the visual can be given to as the chart draws this result: a measure's series (by its column) or a value of
 * a grouping the chart draws as a series, a bar of a single series, a part, a stage, a block, a group or a node (by its
 * `valueKey`), with the colour it is drawn in now. «سایر» and the previous period are nobody's (they stay grey); charts of
 * scales (a heatmap, a calendar, the map, a gauge), tiles and tables have none. */
export interface ColorTarget {
  kind: "measure" | "value";
  /** the measure column (m0 …), or the value's key */
  key: string;
  label: string;
  /** the colour it is drawn in now */
  color: string;
}

export function colorTargets(result: QueryResult, type: string, s: ChartSettings = {}): ColorTarget[] {
  const option = buildOption(result, type, s) as any;
  const ds = dimsOf(result.columns);
  if (!option || ds.length === 0) return [];
  const all: any[] = Array.isArray(option.series) ? option.series : option.series ? [option.series] : [];
  const drawn = (items: any[]) => items.map((x) => ({ name: String(x.name), color: x.itemStyle?.color as string | undefined }));
  const values = (key: string, items: { name: string; color?: string }[]): ColorTarget[] => {
    const raw = firstValues(result.rows, key);
    const seen = new Set<string>();
    return items.flatMap(({ name, color }) => {
      const k = name === OTHER || !raw.has(name) ? null : valueKey(raw.get(name));
      if (k === null || !color || seen.has(k)) return [];
      seen.add(k);
      return [{ kind: "value" as const, key: k, label: name, color }];
    });
  };
  switch (type) {
    case "bar":
    case "hbar":
    case "line":
    case "area":
    case "stacked": {
      if (ds.length >= 2) return values(ds[1].key, drawn(all));
      const plan = seriesPlan(result, type, s);
      const measures = plan.map((p, i) => ({ kind: "measure" as const, key: p.measure.key, label: p.measure.label, color: all[i]?.lineStyle?.color ?? all[i]?.itemStyle?.color }));
      // the bars of a result of one measure, drawn alone: each bar too
      const bars = all.length === 1 && all[0].type === "bar" && oneMeasure(result)
        ? values(ds[0].key, result.rows.flatMap((r, i) => {
          if (r.isOther) return [];
          const d = all[0].data[i];
          return [{ name: cellLabel(r, ds[0].key), color: (d && typeof d === "object" && d.itemStyle?.color) || all[0].itemStyle?.color }];
        }))
        : [];
      return [...measures, ...bars];
    }
    case "pie":
    case "donut":
    case "funnel":
    case "treemap":
    case "radar":
      return values(ds[0].key, drawn(all[0]?.data ?? []));
    case "bubble":
      return values(ds[0].key, drawn(all));
    case "sankey": {
      const nodes = drawn(all[0]?.data ?? []);
      const sources = new Set(result.rows.map((r) => cellLabel(r, ds[0].key)));
      const from = values(ds[0].key, nodes.filter((n) => sources.has(n.name)));
      const to = values(ds[1].key, nodes.filter((n) => !sources.has(n.name)).map((n) => ({ ...n, name: n.name.replace(/‌$/, "") })));
      const keys = new Set(from.map((t) => t.key));
      return [...from, ...to.filter((t) => !keys.has(t.key))];
    }
    default:
      return [];
  }
}

// ---------------------------------------------------------------------------------------------- entry point
export function buildOption(result: QueryResult, type: string, s: ChartSettings = {}): EChartsOption | null {
  if (!result.rows.length) return null;
  switch (type) {
    case "bar":
    case "hbar":
    case "line":
    case "area":
    case "stacked":
      return cartesian(result, type, s);
    case "pie":
      return pie(result, false, s);
    case "donut":
      return pie(result, true, s);
    case "funnel":
      return funnel(result, s);
    case "treemap":
      return treemap(result, s);
    case "heatmap":
      return heatmap(result, s);
    case "sankey":
      return sankey(result, s);
    case "radar":
      return radar(result, s);
    case "scatter":
      return scatter(result, false, s);
    case "bubble":
      return scatter(result, true, s);
    case "gauge":
      return gauge(result, s);
    case "calendar":
      return calendar(result, s);
    case "map":
      return provinceMap(result, s);
    default:
      return null;
  }
}

/** Chart types that can draw this result (the same rules as the server's ChartAdvisor.Fits). */
export function fittingTypes(result: QueryResult): string[] {
  const nd = dimsOf(result.columns).length;
  const nm = measuresOf(result.columns).length;
  // points take their place from numbers: a date measure (the latest date of a group) is no axis of them
  const numeric = measuresOf(result.columns).filter((m) => m.type !== "date").length;
  const first = dimsOf(result.columns)[0];
  const ok: Record<string, boolean> = {
    table: true,
    kpi: nm > 0,
    gauge: nm > 0 && nd === 0,
    pivot: nd >= 1 && nm >= 1,
    bar: nd >= 1 && nd <= 2 && nm >= 1,
    hbar: nd >= 1 && nd <= 2 && nm >= 1,
    line: nd >= 1 && nd <= 2 && nm >= 1,
    area: nd >= 1 && nd <= 2 && nm >= 1,
    stacked: nm >= 1 && (nd === 2 || (nd === 1 && nm >= 2)),
    pie: nd === 1 && nm >= 1,
    donut: nd === 1 && nm >= 1,
    funnel: nd === 1 && nm >= 1 && funnelRows(result) !== null,
    treemap: (nd === 1 || nd === 2) && nm >= 1,
    scatter: numeric >= 2 && nd <= 1,
    bubble: numeric >= 3 && nd <= 1,
    heatmap: nd === 2 && nm >= 1,
    calendar: nd === 1 && nm >= 1 && first?.bucket === "day",
    sankey: nd === 2 && nm >= 1,
    radar: numeric >= 1 && ((nd === 1 && numeric >= 3) || nd === 2),
    // one grouping by provinces (by their names or codes, however written)
    map: nd === 1 && numeric >= 1 && provinceGrouping(result) !== null,
  };
  return Object.keys(ok).filter((k) => ok[k]);
}
