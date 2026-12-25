// Types and calls of the reports API (server: Modules/Reports). Specs are data, never SQL.
import { api, apiError, overNetwork } from "@/app/api";

export interface FieldInfo {
  key: string;
  label: string;
  type: string; // text | number | date | bool | select | multi | user | unit | group | process | library | workspace
  elementType?: string | null;
  dimension: boolean;
  measure: boolean;
  filterable: boolean;
  aggs: string[];
  buckets: string[];
  options?: { value: string; label: string }[] | null;
  format?: string | null;
  unit?: string | null;
  sensitive: boolean;
  masked: boolean;
  highCardinality: boolean;
  description?: string | null;
}

export interface DatasetInfo {
  key: string;
  label: string;
  noun: string;
  group: string;
  description?: string | null;
  defaultTime?: string | null;
  meField?: string | null;
  unitField?: string | null;
  defaultMeasureField?: string | null;
  workspaceId?: string | null;
  canExport: boolean;
  /** the columns a list («فهرست») of it starts with */
  listFields?: string[];
  fields: FieldInfo[];
}

export interface Catalog {
  datasets: DatasetInfo[];
  examples: string[];
  aggregations: { key: string; label: string }[];
  buckets: { key: string; label: string }[];
  charts: { key: string; label: string }[];
}

export interface TimeRange {
  field?: string | null;
  preset?: string | null;
  last?: number | null;
  unit?: string | null;
  from?: string | null;
  to?: string | null;
  jalaliYear?: number | null;
  jalaliMonth?: number | null;
  jalaliQuarter?: number | null;
}

/** A measure: an aggregation of a field (or of the rows), of the rows its own `filter` keeps too, shown as it is or as its share of
 * the total (`window: "percent_of_total"`) or its running total along time (`"cumulative"`); or (`agg: "formula"`) arithmetic over
 * the report's other measures (`formula`: m0, m1 …, numbers, + - * / and parentheses; never SQL text), read as `format`. */
export interface MeasureSpec {
  field?: string | null;
  agg: string;
  label?: string | null;
  /** a condition (the shared condition language) on the rows it aggregates */
  filter?: any;
  formula?: string | null;
  window?: "percent_of_total" | "cumulative" | null;
  /** a formula's: integer | decimal | percent (a ratio, 0..1) | currency */
  format?: string | null;
}

export interface QuerySpec {
  dataset: string;
  dimensions: DimensionSpec[];
  measures: MeasureSpec[];
  filters?: any;
  timeRange?: TimeRange | null;
  sort?: { by: string; dir: "asc" | "desc" }[];
  limit?: number | null;
  compare?: string | null;
  others?: boolean;
  chart?: string | null;
  /** RQL text kept with the report: parsed on every run for whoever runs it and AND-ed to the filters */
  rql?: string | null;
  /** a condition on the measures' values (its fields the measure keys m0, m1 …): the groups the report lists — totals, shares
   * and running totals stay those of every group */
  having?: any;
  /** «مسیر جزئیات»: the fields a click on a group drills into, in order (a time grouping into its finer bucket first, an org unit
   * into the units under it); it changes no result */
  drill?: string[] | null;
}

/** A grouping (of a list: a column): a field, a time field by a bucket. */
export interface DimensionSpec {
  field: string;
  bucket?: string | null;
  label?: string | null;
  /** of an org-unit field: the unit (its id) whose tree it opens — each row by the unit directly under it its own unit is in (the
   * unit itself for its own rows), rows outside the tree left out; a list's column keeps each row's own unit */
  under?: string | null;
}

/** Where the rows behind a report (a drilled group's) are listed: the form's records list or the cases list at `path` with
 * the rows said in that list's RQL (its own row security), else the report's own list («list»). */
export interface DrillTarget {
  target: "records" | "cases" | "list";
  path?: string | null;
  rql?: string | null;
}

export interface ResultColumn {
  key: string;
  label: string;
  role: "dimension" | "measure";
  type: string;
  field?: string | null;
  bucket?: string | null;
  agg?: string | null;
  format?: string | null;
  unit?: string | null;
  masked: boolean;
  /** a column the reader reads on some rows only (a form's case columns where the case is not theirs to see): those rows show the
   * mask, the others its values, which filter and drill like any other */
  withheld?: boolean;
  /** a list's column of a list field: each row's values in one cell (an array; its label holds them all) */
  multi?: boolean;
  /** a measure shown as its share of the total or its running total */
  window?: string | null;
}

export type Row = Record<string, any>;

export interface Period {
  from: string;
  to: string;
  label: string;
}

export interface QueryResult {
  dataset: string;
  datasetLabel: string;
  noun: string;
  columns: ResultColumn[];
  rows: Row[];
  totals?: Row | null;
  period?: Period | null;
  comparePeriod?: Period | null;
  truncated: boolean;
  cached: boolean;
  elapsedMs: number;
  warnings: string[];
  /** a single grouping's values in the order of their stages (a select's options, process steps by when they come in their
   * cases): a funnel draws them so, whatever order the rows are listed in */
  stages?: string[] | null;
  /** the subtotals of two or three groupings with measures drawn as a pivot (none for a result drawn otherwise: drawn as one on
   * screen only, it is run again with `chart: "pivot"`) */
  pivot?: PivotTotals | null;
  /** a list's rows in all — of every page, no more than its limit — (none for a report of figures) */
  total?: number | null;
  /** the page of a list read a page at a time: its first row (from 0) and its size */
  offset?: number | null;
  pageSize?: number | null;
}

/** A page of a list (a spec without measures): its first row (from 0) and how many rows. */
export interface ListPage {
  offset: number;
  pageSize: number;
}

/** A pivot's subtotals, computed by the server over every row the result reads (exact for any aggregate, and for a cut
 * result, whose listed groups' they are): by the leading row groupings with and without the column grouping. The grand total is
 * the result's `totals`. */
export interface PivotTotals {
  /** the groupings down the side (their keys), outer first */
  rows: string[];
  /** the grouping across */
  column: string;
  /** each with the groupings it is by (`by`: their keys; their values and labels) and every measure */
  totals: (Row & { by: string[] })[];
  /** false when there are more subtotals than the server computes: none are given */
  complete: boolean;
}

export interface ChartChoice {
  type: string;
  reason: string;
  alternatives: string[];
  stacked: boolean;
}

export interface NarrativeResult {
  facts: { kind: string; text: string }[];
  text: string;
  polished: boolean;
  note?: string | null;
}

export interface ReportOutput {
  spec: QuerySpec;
  understood: string;
  result: QueryResult;
  chart: ChartChoice;
  narrative: NarrativeResult;
  extra?: any;
  /** whether it may leave the screen — Excel, print or PDF, image — by the rule of its Excel file («خروجی و چاپ») */
  canExport: boolean;
}

export interface NlAnswer {
  ok: boolean;
  question: string;
  source: "ai" | "rules";
  confidence: number;
  spec?: QuerySpec | null;
  understood?: string | null;
  unknown: string[];
  notes: string[];
  result?: QueryResult | null;
  chart?: ChartChoice | null;
  narrative?: NarrativeResult | null;
  error?: string | null;
  suggestions?: string[] | null;
  /** «خروجی و چاپ» on the answer's data */
  canExport: boolean;
}

/** How a saved report is drawn (chart type and options); the server keeps only these (Visuals.cs). */
export interface Visual {
  type?: string;
  stacked?: boolean;
  measure?: string;
  showTable?: boolean;
  /** per measure column (m0 …): its target, red line, gauge scale and table cell rules */
  goals?: Record<string, Goal>;
  /** per measure column (m0 …) of a bar, line or area chart of one grouping: bars or a line, and its value axis */
  series?: Record<string, SeriesSetting>;
  /** per measure column (m0 …): the colour token of its series (charts/colors.ts) */
  colors?: Record<string, string>;
  /** per value of a grouping (its `valueKey`): the colour token of its series, bar, part, stage or node. A saved report's
   * come with its run, of the values in the viewer's own result only (the server's `Visuals.ForResult`). */
  categoryColors?: Record<string, string>;
}

/** A visual as an editor saves it: a value's colour they took back to its default goes as null; the server keeps the colours
 * of values they were not shown (`Visuals.KeepUnseenValueColors`). */
export type SavedVisual = Omit<Visual, "categoryColors"> & { categoryColors?: Record<string, string | null> };

/** How a measure of a bar, line or area chart is drawn: as bars or a line, against the main value axis (on the right) or a
 * second one on the left — each axis holds one unit —, or not at all. */
export interface SeriesSetting {
  type?: "bar" | "line";
  axis?: "right" | "left";
  hidden?: boolean;
}

/** A table cell rule: a value above or below this one takes the colour. */
export interface CellRule {
  op: "gt" | "gte" | "lt" | "lte";
  value: number;
  color: "good" | "warning" | "critical";
}

/** A measure's goal (in its own unit; a percentage as a ratio, 0.95 for 95%). Green when the target is met, amber up to the
 * red line, red beyond it (without one: red as soon as the target is missed); `better: "lower"` mirrors it. */
export interface Goal {
  target?: number | null;
  critical?: number | null;
  better?: "higher" | "lower";
  /** the gauge's scale */
  min?: number | null;
  max?: number | null;
  rules?: CellRule[];
}

export interface SavedReportItem {
  id: string;
  workspaceId?: string;
  workspaceName?: string;
  securableId: string;
  title: string;
  description?: string;
  dataset?: string;
  chart?: string;
  source: string;
  updatedAt: string;
  createdByName?: string;
  permissions: string[];
}

export interface SavedReport {
  id: string;
  workspaceId?: string;
  securableId: string;
  title: string;
  description?: string;
  spec: QuerySpec;
  visual: Visual;
  source: string;
  prompt?: string;
  createdAt: string;
  updatedAt: string;
  datasetLabel?: string;
  understood?: string;
  permissions: string[];
}

export interface Widget {
  id: string;
  /** an infographic's numbers (figures.ts): stat «عدد با نماد», pictogram «نمادنگار», compare «مقایسهٔ دوتایی», callout «متن با عدد» */
  type: "report" | "kpi" | "text" | "narrative" | "stat" | "pictogram" | "compare" | "callout";
  reportId?: string;
  span: number;
  title?: string | null;
  height?: number | null;
  /** a text's, or a callout's with its placeholders */
  text?: string | null;
  chart?: string | null;
  /** of a number: its measure (the key; else the report's first), the group it reads (else the total), a pair's second
   * group (else the compared period), a stat's or pictogram's icon, a pictogram's count of icons */
  measure?: string | null;
  row?: string | null;
  other?: string | null;
  icon?: string | null;
  icons?: number | null;
}

export interface DashboardFilter {
  type?: "time";
  field?: string;
  op?: string;
  value?: any;
  label?: string;
}

export interface Dashboard {
  id: string;
  workspaceId?: string;
  securableId: string;
  title: string;
  description?: string;
  kind: "dashboard" | "infographic";
  layout: Widget[];
  filters: DashboardFilter[];
  /** an infographic's colours, subtitle and page (`canvas`: figures.ts CANVASES; none: as wide as the screen) */
  settings: { theme?: string; subtitle?: string; canvas?: string | null };
  updatedAt: string;
  reports: { id: string; title: string; visual: Visual; dataset: string }[];
  permissions: string[];
}

export interface DashboardItem {
  id: string;
  workspaceId?: string;
  securableId: string;
  title: string;
  description?: string;
  kind: string;
  widgets: number;
  updatedAt: string;
  permissions: string[];
}

export interface WidgetRun {
  id: string;
  ok: boolean;
  error?: string;
  /** a widget that did not run: its answer's status — 403 or 404 when the viewer may not read its report or its data
   * (security trimming: «گزارش پیدا نشد.»، «منبع دادهٔ گزارش پیدا نشد.»), anything else an error: 410 (`code`
   * "widget_broken") for a widget broken for everyone (its report deleted; its form gone, told to whoever may change the
   * dashboard) */
  status?: number;
  code?: string;
  report?: { id: string; title: string; visual: Visual };
  /** its canExport: the widget is a sheet of the dashboard's Excel file (export on the dashboard and on the widget's data) */
  output?: ReportOutput;
}

export interface DashboardRun {
  id: string;
  widgets: WidgetRun[];
  timeRange?: TimeRange | null;
  /** «خروجی و چاپ» on the dashboard: its Excel file, print and images (each widget's data by its own output.canExport) */
  canExport: boolean;
}

/** A print (the browser's print or PDF) or an image (PNG). */
export type PrintFormat = "print" | "png";

/** The file a scheduled delivery sends. */
export type ScheduleFormat = "xlsx" | "pdf";

export interface Schedule {
  id: string;
  reportId?: string;
  dashboardId?: string;
  schedule: { every: "day" | "week" | "month"; at: string; weekday?: number; jalaliDay?: number };
  recipients: { type: string; id: string; name?: string }[];
  /** the file goes with the email (as the administrator's policy allows); else the email links to it */
  attach?: boolean;
  enabled: boolean;
  /** the file each recipient gets: an Excel workbook (the default) or a PDF */
  format?: ScheduleFormat;
  lastRunAt?: string;
  nextRunAt?: string;
  title?: string;
  lastStatus?: string;
  lastError?: string;
  when: string;
}

/** gt, gte, lt, lte: the value against `value`; rise, fall: its change against the previous period, at least `value` (a ratio). */
export type AlertOp = "gt" | "gte" | "lt" | "lte" | "rise" | "fall";

/** A data alert's condition: a measure column (m0 …) of the report, on its total or on each row (the groups of a report by categories). */
export interface AlertCondition {
  measure: string;
  op: AlertOp;
  /** in the measure's own unit (a percentage as its ratio); for rise and fall the change as a ratio (0.3 = ۳۰٪) */
  value: number;
  on: "total" | "any";
}

export interface ReportAlert {
  id: string;
  reportId: string;
  title?: string | null;
  condition: AlertCondition;
  recipients: { type: string; id: string; name?: string | null }[];
  everyMinutes: number;
  cooldownMinutes: number;
  enabled: boolean;
  nextCheckAt?: string | null;
  lastCheckedAt?: string | null;
  /** ok | fired | failed | skipped */
  lastStatus?: string | null;
  lastError?: string | null;
  createdBy?: string | null;
  createdByName?: string | null;
  /** set by the person (they may change it); else by whoever manages the report */
  mine: boolean;
  /** how often it is checked, in words */
  every: string;
  /** the last check for the person: whether it held, the total they saw and when they were last told */
  firing?: boolean | null;
  lastValue?: number | null;
  lastFiredAt?: string | null;
}

export interface AlertInput {
  title?: string | null;
  measure: string;
  op: AlertOp;
  value: number;
  on: "total" | "any";
  /** none: a new alert goes to the person themself and a changed one keeps whom it goes to; an empty list: the person themself
   * (others need «مدیریت گزارش» on the report, except to keep those a changed alert already goes to) */
  recipients?: { type: string; id: string; name?: string | null }[];
  everyMinutes: number;
  cooldownMinutes: number;
  enabled: boolean;
}

export const reportsApi = {
  catalog: () => api.get<Catalog>("/reports/catalog"),
  /** `page`: the page of a list to read (the first fifty rows without one) */
  query: (spec: QuerySpec, page?: ListPage) => api.post<ReportOutput>("/reports/query", { spec, ...page }),
  /** where the rows of a spec (a drilled group's) are listed */
  drillThrough: (spec: QuerySpec) => api.post<DrillTarget>("/reports/drill-through", { spec }),
  nl: (question: string, dataset?: string | null, ai = true) => api.post<NlAnswer>("/reports/nl", { question, dataset, ai }),
  narrative: (spec: QuerySpec, title?: string) => api.post<NarrativeResult>("/reports/narrative", { spec, title }),
  questions: () => api.get<{ question: string; dataset?: string; createdAt: string }[]>("/reports/questions"),
  values: (dataset: string, field: string, q?: string) => api.get<{ value: string; label: string; count?: number }[]>("/reports/values", { dataset, field, q }),
  list: (workspaceId?: string, q?: string) => api.get<SavedReportItem[]>("/reports", { workspaceId, q }),
  get: (id: string) => api.get<SavedReport>(`/reports/${id}`),
  create: (body: { workspaceId: string; title: string; description?: string; spec: QuerySpec; visual?: Visual; source?: string; prompt?: string }) =>
    api.post<{ id: string }>("/reports", body),
  update: (id: string, body: { title: string; description?: string; spec?: QuerySpec; visual?: SavedVisual }) => api.put(`/reports/${id}`, body),
  remove: (id: string) => api.del(`/reports/${id}`),
  /** `chart`: as it is drawn on screen when that is not as saved (a pivot's subtotals come with a result drawn as one); `offset`
   * and `pageSize`: the page of a list */
  run: (id: string, input?: { timeRange?: TimeRange | null; filters?: any; chart?: string } & Partial<ListPage>) =>
    api.post<ReportOutput>(`/reports/${id}/run`, input ?? {}),
  schedules: (id: string) => api.get<Schedule[]>(`/reports/${id}/schedules`),
  addSchedule: (id: string, body: any) => api.post<{ id: string }>(`/reports/${id}/schedules`, body),
  dashboardSchedules: (id: string) => api.get<Schedule[]>(`/dashboards/${id}/schedules`),
  addDashboardSchedule: (id: string, body: any) => api.post<{ id: string }>(`/dashboards/${id}/schedules`, body),
  updateSchedule: (sid: string, body: any) => api.put(`/reports/schedules/${sid}`, body),
  removeSchedule: (sid: string) => api.del(`/reports/schedules/${sid}`),
  runSchedule: (sid: string) => api.post(`/reports/schedules/${sid}/run`),
  alerts: (id: string) => api.get<ReportAlert[]>(`/reports/${id}/alerts`),
  addAlert: (id: string, body: AlertInput) => api.post<{ id: string }>(`/reports/${id}/alerts`, body),
  updateAlert: (aid: string, body: AlertInput) => api.put(`/reports/alerts/${aid}`, body),
  removeAlert: (aid: string) => api.del(`/reports/alerts/${aid}`),
  checkAlert: (aid: string) => api.post(`/reports/alerts/${aid}/check`),
  dashboards: (workspaceId?: string) => api.get<DashboardItem[]>("/dashboards", { workspaceId }),
  dashboard: (id: string) => api.get<Dashboard>(`/dashboards/${id}`),
  createDashboard: (body: any) => api.post<{ id: string }>("/dashboards", body),
  updateDashboard: (id: string, body: any) => api.put(`/dashboards/${id}`, body),
  removeDashboard: (id: string) => api.del(`/dashboards/${id}`),
  runDashboard: (id: string, input?: DashboardInput) => api.post<DashboardRun>(`/dashboards/${id}/run`, input ?? {}),
  /** The dashboard's Excel file, made with the same run-time period and filters as the run the viewer sees. */
  exportDashboard: (id: string, input?: DashboardInput) => downloadPost(`/dashboards/${id}/export`, input ?? {}, "dashboard.xlsx"),
  /** A saved report's Excel file. */
  /** as it is drawn on the screen (`chart`: a pivot keeps its layout), else as it was saved */
  exportReport: (id: string, chart?: string) =>
    download("GET", `/reports/${id}/export${chart ? `?chart=${encodeURIComponent(chart)}` : ""}`, undefined, "report.xlsx"),
  // a print or an image is allowed and audited by the server before the browser makes it (403 without «خروجی و چاپ»)
  printed: (spec: QuerySpec, title: string | undefined, format: PrintFormat) => api.post("/reports/printed", { spec, title, format }),
  reportPrinted: (id: string, format: PrintFormat) => api.post(`/reports/${id}/printed`, { format }),
  dashboardPrinted: (id: string, format: PrintFormat, widgetId?: string) => api.post(`/dashboards/${id}/printed`, { format, widgetId }),
  // PDF files made on the server (charts, rows, totals and summary), with the Excel file's right and audit
  /** an ad-hoc result as drawn on the screen, in the colours of its visual */
  pdf: (spec: QuerySpec, title?: string, visual?: Visual) =>
    downloadPost("/reports/pdf", { spec, title, visual: visual && colorsOnly(visual) }, "report.pdf"),
  /** a saved report, drawn as on the screen (`chart`, the colours of the visual on it, saved or not), else as saved */
  reportPdf: (id: string, chart?: string, visual?: Visual) =>
    visual
      ? downloadPost(`/reports/${id}/pdf`, { chart, visual: colorsOnly(visual) }, "report.pdf")
      : download("GET", `/reports/${id}/pdf${chart ? `?chart=${encodeURIComponent(chart)}` : ""}`, undefined, "report.pdf"),
  /** a dashboard with the run-time period and filters the viewer sees, its text blocks in their places */
  dashboardPdf: (id: string, input?: DashboardInput) => downloadPost(`/dashboards/${id}/pdf`, input ?? {}, "dashboard.pdf"),
};

/** What a file takes of a visual: its colours. */
const colorsOnly = (v: Visual): Visual => ({ colors: v.colors, categoryColors: v.categoryColors });

/** Run-time choices of a dashboard's viewer (its period and global filters), for its run and its Excel file alike. */
export interface DashboardInput {
  timeRange?: TimeRange | null;
  filters?: any;
}

/** Downloads a file from a POST endpoint (Excel of an ad-hoc report). */
export function downloadPost(path: string, body: unknown, fallbackName: string): Promise<void> {
  return download("POST", path, body, fallbackName);
}

/** Downloads a file; a refusal is an error with the server's Persian message (never a page of JSON in place of the app). */
async function download(method: "GET" | "POST", path: string, body: unknown, fallbackName: string): Promise<void> {
  const res = await overNetwork(() => fetch(`/api${path}`, {
    method,
    headers: method === "POST" ? { "Content-Type": "application/json", "X-Raval-Request": "1" } : { "X-Raval-Request": "1" },
    body: method === "POST" ? JSON.stringify(body) : undefined,
    credentials: "same-origin",
  }));
  if (!res.ok) {
    let data: any;
    try {
      data = await res.json();
    } catch {
      data = undefined;
    }
    throw apiError(res.status, data);
  }
  const blob = await overNetwork(() => res.blob());
  const disposition = res.headers.get("Content-Disposition") ?? "";
  const star = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
  const plain = /filename="?([^";]+)"?/i.exec(disposition);
  const name = star ? decodeURIComponent(star[1]) : plain ? plain[1] : fallbackName;
  saveBlob(blob, name);
}

export function saveBlob(blob: Blob, name: string) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 2000);
}
