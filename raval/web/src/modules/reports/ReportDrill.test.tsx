// Drilling on screen: a click on a chart's mark opens its group's details under a breadcrumb (the catalog read only then);
// «ردیف‌ها» opens the form's records with the server's RQL, or lists the rows in the report itself; a group without a next level
// offers its groupings; a dashboard's widget opens its group in a drawer.
// Run: npx vitest run src/modules/reports/ReportDrill.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { DatasetInfo, FieldInfo, QueryResult, ReportOutput, ResultColumn, Row } from "./api";
import { DashboardPage } from "./Dashboards";
import { ReportView } from "./ReportView";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

// jsdom draws no canvas: a mark per value of the first series, a click on it as ECharts reports one
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  const FakeChart = React.forwardRef(function FakeChart(props: any, ref: React.Ref<unknown>) {
    React.useImperativeHandle(ref, () => ({ getEchartsInstance: () => ({}) }));
    const data: unknown[] = props.option?.series?.[0]?.data ?? [];
    return React.createElement("div", { className: "fake-chart" }, data.map((_, i) => React.createElement("button", {
      key: i, type: "button", className: "fake-mark",
      onClick: () => props.onEvents?.click?.({ componentType: "series", seriesIndex: 0, dataIndex: i, name: "" }),
    }, `mark ${i}`)));
  });
  return { default: FakeChart };
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const field = (key: string, label: string, type: string, buckets: string[] = []): FieldInfo => ({
  key, label, type, dimension: type !== "date", measure: false, filterable: true, aggs: [], buckets, sensitive: false, masked: false, highCardinality: false,
});
const loans: DatasetInfo = {
  key: "form:loan", label: "درخواست وام", noun: "درخواست", group: "form", defaultTime: "$createdAt", canExport: true,
  fields: [field("$createdAt", "تاریخ ثبت", "date", ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"]), field("branch", "شعبه", "select"), field("loanType", "نوع وام", "select")],
};
const catalog = { datasets: [loans], examples: [], aggregations: [], buckets: [], charts: [] };

const count: ResultColumn = { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false };
const result = (columns: ResultColumn[], rows: Row[], extra: Partial<QueryResult> = {}): QueryResult =>
  ({ dataset: loans.key, datasetLabel: loans.label, noun: loans.noun, columns, rows, truncated: false, cached: false, elapsedMs: 1, warnings: [], ...extra });
const output = (spec: ReportOutput["spec"], r: QueryResult): ReportOutput => ({
  spec, understood: "", result: r, chart: { type: "bar", reason: "مقایسهٔ گروه‌ها", alternatives: [], stacked: false }, narrative: { facts: [], text: "", polished: false }, canExport: true,
});

const year1405 = { from: "2026-03-20T20:30:00Z", to: "2027-03-20T20:30:00Z", label: "۱۴۰۵" };
const byMonth = output(
  { dataset: loans.key, dimensions: [{ field: "$createdAt", bucket: "jalali_month" }], measures: [{ agg: "count" }], timeRange: { jalaliYear: 1405 } },
  result([{ key: "d0", label: "ماه", role: "dimension", type: "bucket", field: "$createdAt", bucket: "jalali_month", masked: false }, count], [
    { d0: "1405-06", d0Label: "شهریور ۱۴۰۵", m0: 4 },
    { d0: "1405-07", d0Label: "مهر ۱۴۰۵", m0: 12 },
  ], { period: year1405 }),
);
const byDay = (spec: ReportOutput["spec"]) => output(spec,
  result([{ key: "d0", label: "روز", role: "dimension", type: "bucket", field: "$createdAt", bucket: "day", masked: false }, count], [
    { d0: "1405-07-01", d0Label: "۱۴۰۵/۰۷/۰۱", m0: 5 },
    { d0: "1405-07-02", d0Label: "۱۴۰۵/۰۷/۰۲", m0: 7 },
  ], { period: { from: "2026-09-22T20:30:00Z", to: "2026-10-22T20:30:00Z", label: "مهر ۱۴۰۵" } }));
const byBranch = output(
  { dataset: loans.key, dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] },
  result([{ key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false }, count], [
    { d0: "thr", d0Label: "تهران", m0: 8 },
    { d0: "isf", d0Label: "اصفهان", m0: 3 },
  ]),
);

const view = (o: ReportOutput) => [
  { path: "/", element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><ReportView output={o} title="درخواست‌ها" /></ConfigProvider> },
  { path: "/forms/:id/records", element: <p>فهرست رکوردها</p> },
];
const marks = (root: ParentNode = document.body) => [...root.querySelectorAll<HTMLElement>(".fake-mark")];
const crumbs = () => document.querySelector(".rpt-drill-crumbs")?.textContent ?? null;
const queries = (calls: ReturnType<typeof fakeApi>) => calls.filter((c) => c.method === "POST" && c.path === "/reports/query");

describe("a drill on a report", () => {
  it("opens a month's days under a breadcrumb, then its rows in the form's records with the server's RQL", async () => {
    const rql = "$createdAt >= \"1405-07-01\"";
    const calls = fakeApi({
      "GET /reports/catalog": () => catalog,
      "POST /reports/query": (b) => byDay(b.spec),
      "POST /reports/drill-through": () => ({ target: "records", path: "/forms/f1/records", rql }),
    });
    const opened: string[] = [];
    vi.stubGlobal("open", (url: string) => { opened.push(url); return {}; });
    const page = await renderRoutes(view(byMonth), "/");
    // nothing read before a click
    expect(calls.map((c) => c.path)).toEqual([]);

    await click(marks()[1]);
    await waitFor(() => queries(calls).length === 1, "the month's days");
    expect(queries(calls)[0].body.spec).toMatchObject({ dimensions: [{ field: "$createdAt", bucket: "day" }], timeRange: { jalaliYear: 1405, jalaliMonth: 7 } });
    await waitFor(() => crumbs() !== null, "the breadcrumb");
    expect(crumbs()).toContain("مهر ۱۴۰۵ · روز");
    // the level's own chart: a mark per day
    await waitFor(() => marks().length === 2 && !document.querySelector(".ant-spin-spinning"), "the days drawn");

    await click(button(page.div, "ردیف‌ها"));
    await waitFor(() => opened.length === 1, "the records list");
    const through = calls.find((c) => c.path === "/reports/drill-through")!;
    expect(through.body.spec).toMatchObject({ timeRange: { jalaliYear: 1405, jalaliMonth: 7 } });
    expect(opened[0]).toBe(`/forms/f1/records?rql=${encodeURIComponent(rql)}`);

    // back to the whole
    const all = [...document.querySelectorAll<HTMLElement>(".rpt-drill-crumbs a")].find((a) => a.textContent === "همه")!;
    await click(all);
    await waitFor(() => crumbs() === null, "the whole again");
    expect(marks().length).toBe(2);
    await page.unmount();
  });

  it("offers a group without a next level its groupings and its rows, listed in the report where no list shows them", async () => {
    const calls = fakeApi({
      "GET /reports/catalog": () => catalog,
      "POST /reports/query": (b) => b.spec.measures.length === 0
        ? output(b.spec, result([{ key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false }], [{ d0: "thr", d0Label: "تهران" }], { total: 1, offset: 0, pageSize: 50 }))
        : output(b.spec, result([{ key: "d0", label: "نوع وام", role: "dimension", type: "select", field: "loanType", masked: false }, count], [{ d0: "home", d0Label: "مسکن", m0: 8 }])),
      "POST /reports/drill-through": () => ({ target: "list" }),
    });
    const page = await renderRoutes(view(byBranch), "/");
    await click(marks()[0]);
    await waitFor(() => !!document.querySelector(".rpt-drill-bar"), "the group's choices");
    expect(queries(calls)).toEqual([]);
    expect(document.querySelector(".rpt-drill-bar")!.textContent).toContain("تهران");

    // its rows: no records list for them (the server says so), the report lists them
    await click(button(page.div, "ردیف‌ها"));
    await waitFor(() => queries(calls).length === 1, "the rows");
    expect(queries(calls)[0].body.spec).toMatchObject({ measures: [], filters: { field: "branch", op: "eq", value: "thr" }, limit: null });
    await waitFor(() => crumbs()?.includes("تهران · ردیف‌ها") ?? false, "the rows' level");

    // back, and by another grouping
    await click([...document.querySelectorAll<HTMLElement>(".rpt-drill-crumbs a")].find((a) => a.textContent === "همه")!);
    await waitFor(() => crumbs() === null, "the whole again");
    await click(marks()[0]);
    await waitFor(() => !!document.querySelector(".rpt-drill-bar"), "the choices again");
    await click(button(page.div, "جزئیات به تفکیک…"));
    const item = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((x) => x.textContent === "نوع وام");
    await waitFor(() => !!item(), "the groupings");
    await click(item()!);
    await waitFor(() => queries(calls).length === 2, "by type");
    expect(queries(calls)[1].body.spec).toMatchObject({ dimensions: [{ field: "loanType" }], filters: { field: "branch", op: "eq", value: "thr" } });
    await waitFor(() => crumbs()?.includes("تهران · نوع وام") ?? false, "the type level");
    await page.unmount();
  });

  it("lists the rows a group's measures count: a filtered measure's own, else those any of them counts, so named", async () => {
    const home = { field: "loanType", op: "eq", value: "home" };
    const car = { field: "loanType", op: "eq", value: "car" };
    const thr = { field: "branch", op: "eq", value: "thr" };
    const branch: ResultColumn = { key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false };
    const filtered = (measures: ReportOutput["spec"]["measures"]) => output({ dataset: loans.key, dimensions: [{ field: "branch" }], measures },
      result([branch, count, { ...count, key: "m1", label: "خودرو" }], [{ d0: "thr", d0Label: "تهران", m0: 8, m1: 3 }]));
    const calls = fakeApi({
      "GET /reports/catalog": () => catalog,
      "POST /reports/query": (b) => output(b.spec, result([branch], [{ d0: "thr", d0Label: "تهران" }], { total: 1, offset: 0, pageSize: 50 })),
      "POST /reports/drill-through": (b) => (b.spec.measures.length > 1 ? { target: "list" } : { target: "records", path: "/forms/f1/records", rql: "x" }),
    });
    const opened: string[] = [];
    vi.stubGlobal("open", (url: string) => { opened.push(url); return {}; });
    const through = () => calls.filter((c) => c.path === "/reports/drill-through");

    // «تعداد وام‌های مسکن»: its rows are the home loans of Tehran
    let page = await renderRoutes(view(filtered([{ agg: "count", filter: home }])), "/");
    await click(marks()[0]);
    await waitFor(() => !!document.querySelector(".rpt-drill-bar"), "the group's choices");
    await click(button(page.div, "ردیف‌ها"));
    await waitFor(() => opened.length === 1, "the records list");
    expect(through()[0].body.spec.filters).toEqual({ all: [thr, home] });
    expect(through()[0].body.spec.measures).toEqual([{ agg: "count" }]);
    await page.unmount();

    // home and car loans counted apart: the rows either counts, not «ردیف‌ها» of one figure
    page = await renderRoutes(view(filtered([{ agg: "count", filter: home }, { agg: "count", filter: car }])), "/");
    await click(marks()[0]);
    await waitFor(() => !!document.querySelector(".rpt-drill-bar"), "the group's choices");
    expect(() => button(page.div, "ردیف‌ها")).toThrow();
    await click(button(page.div, "ردیف‌های همهٔ سنجه‌ها"));
    await waitFor(() => queries(calls).length === 1, "the rows");
    expect(through()[1].body.spec.filters).toEqual({ all: [thr, { any: [home, car] }] });
    expect(queries(calls)[0].body.spec).toMatchObject({ measures: [], filters: { all: [thr, { any: [home, car] }] }, limit: null });
    await waitFor(() => crumbs()?.includes("تهران · ردیف‌های همهٔ سنجه‌ها") ?? false, "the rows' level");
    await page.unmount();
  });
});

describe("a drill on a dashboard", () => {
  it("opens the clicked group of a widget in a drawer, from the widget's own result", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => ({
        id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد تسهیلات", kind: "dashboard", filters: [], settings: {}, updatedAt: "2026-11-20T08:00:00Z",
        reports: [], permissions: ["view_reports"], layout: [{ id: "x1", type: "report", reportId: "r1", span: 12 }],
      }),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [{ id: "x1", ok: true, report: { id: "r1", title: "درخواست‌های ماهانه", visual: {} }, output: byMonth }] }),
      "GET /reports/catalog": () => catalog,
      "POST /reports/query": (b) => byDay(b.spec),
    });
    const page = await renderRoutes([{
      path: "/dashboards/:id",
      element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><DashboardPage /></ConfigProvider>,
    }], "/dashboards/d1");
    await waitFor(() => marks(page.div).length === 2, "the widget");
    await click(marks(page.div)[1]);
    await waitFor(() => queries(calls).length === 1, "the month's days");
    expect(queries(calls)[0].body.spec).toMatchObject({ dimensions: [{ field: "$createdAt", bucket: "day" }], timeRange: { jalaliYear: 1405, jalaliMonth: 7 } });
    await waitFor(() => !!document.querySelector(".ant-drawer .rpt-drill-crumbs"), "the drawer's breadcrumb");
    expect(document.querySelector(".ant-drawer-title")!.textContent).toBe("درخواست‌های ماهانه");
    expect(document.querySelector(".ant-drawer .rpt-drill-crumbs")!.textContent).toContain("مهر ۱۴۰۵ · روز");
    await act(async () => { (document.querySelector(".ant-drawer-close") as HTMLElement).click(); });
    await waitFor(() => !document.querySelector(".ant-drawer .rpt-drill-crumbs"), "the drawer closed");
    await page.unmount();
  });
});
