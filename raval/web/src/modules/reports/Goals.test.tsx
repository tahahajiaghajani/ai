// Goals of a report's measures on the screen: KPI tiles and table cells take the colour of where their values stand, the
// dashboard's widgets show their reports' goals, and whoever may change a report sets them in «هدف» (a percentage typed in
// percent and kept as the ratio its values are). Run: npx vitest run src/modules/reports
import { act, useState } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { Catalog, QueryResult, QuerySpec, ReportOutput, Visual } from "./api";
import { KpiTiles, ResultTable } from "./charts/ReportChart";
import { DashboardPage } from "./Dashboards";
import { ReportPage } from "./ReportPage";
import { ReportView } from "./ReportView";
import { measureMoves, realignVisual } from "./visual";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
// jsdom draws no canvas
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  const FakeChart = React.forwardRef(function FakeChart(_props: unknown, ref: React.Ref<unknown>) {
    React.useImperativeHandle(ref, () => ({ getEchartsInstance: () => ({}) }));
    return React.createElement("div", { className: "fake-chart" });
  });
  return { default: FakeChart };
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// SLA compliance by branch (a ratio) and the number of cases
const result: QueryResult = {
  dataset: "system:tasks", datasetLabel: "کارها", noun: "کار",
  columns: [
    { key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false },
    { key: "m0", label: "انجام در مهلت", role: "measure", type: "number", agg: "avg", format: "percent", masked: false },
    { key: "m1", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
  ],
  rows: [
    { d0: "thr", d0Label: "تهران", m0: 0.97, m1: 140 },
    { d0: "isf", d0Label: "اصفهان", m0: 0.92, m1: 60 },
    { d0: "shz", d0Label: "شیراز", m0: 0.85, m1: 20 },
  ],
  totals: { m0: 0.93, m1: 220 },
  truncated: false, cached: false, elapsedMs: 3, warnings: [],
};
const sla = { target: 0.95, critical: 0.9 };

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const show = (el: React.ReactNode) => renderRoutes([{ path: "/", element: theme(el) }], "/");

/** The cells of a measure column, by the row's label: the classes the table gave them. */
function cells(root: ParentNode, column: number) {
  return Object.fromEntries([...root.querySelectorAll(".ant-table-tbody tr.ant-table-row")].map((tr) => {
    const td = tr.querySelectorAll("td")[column];
    return [tr.querySelector("td")!.textContent, [...td.classList].filter((c) => c.startsWith("rpt-cell-")).join(" ")];
  }));
}

describe("a KPI tile with a goal", () => {
  it("takes the colour of where its value stands and says how far it is from the target", async () => {
    const page = await show(<KpiTiles result={result} goals={{ m0: sla, m1: { target: 200 } }} />);
    const [compliance, count] = [...page.div.querySelectorAll<HTMLElement>(".rpt-kpi")];
    expect(compliance.classList.contains("rpt-kpi-warning")).toBe(true); // 93%: below 95%, above 90%
    expect(compliance.querySelector(".rpt-kpi-goal")!.textContent).toBe("نسبت به هدف: ۹۷٫۹٪ (هدف ۹۵٪)");
    expect(count.classList.contains("rpt-kpi-good")).toBe(true);
    expect(count.querySelector(".rpt-kpi-goal")!.textContent).toBe("نسبت به هدف: ۱۱۰٪ (هدف ۲۰۰)");
    await page.unmount();
  });

  it("without one stays as it was", async () => {
    const page = await show(<KpiTiles result={result} goals={{ m1: { rules: [{ op: "gt", value: 1, color: "good" }] } }} />);
    expect(page.div.querySelectorAll(".rpt-kpi-good, .rpt-kpi-warning, .rpt-kpi-critical").length).toBe(0);
    expect(page.div.querySelector(".rpt-kpi-goal")).toBeNull();
    await page.unmount();
  });
});

describe("a table's cells", () => {
  it("follow their measure's rules first, then its target", async () => {
    const goals = { m0: sla, m1: { rules: [{ op: "gte" as const, value: 100, color: "good" as const }, { op: "lt" as const, value: 30, color: "critical" as const }] } };
    const page = await show(<ResultTable result={result} goals={goals} />);
    expect(cells(page.div, 1)).toEqual({ "تهران": "rpt-cell-good", "اصفهان": "rpt-cell-warning", "شیراز": "rpt-cell-critical" });
    expect(cells(page.div, 2)).toEqual({ "تهران": "rpt-cell-good", "اصفهان": "", "شیراز": "rpt-cell-critical" });
    await page.unmount();
  });
});

const output: ReportOutput = {
  spec: { dataset: "system:tasks", dimensions: [{ field: "branch" }], measures: [{ agg: "avg", field: "onTime" }, { agg: "count" }] },
  understood: "انجام در مهلت به تفکیک شعبه",
  result,
  chart: { type: "bar", reason: "مقایسهٔ دسته‌ها", alternatives: [], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport: false,
};

/** A report on screen whose visual its page keeps (as the report page does until «ذخیرهٔ تغییرات»). */
function Editable({ initial, changes }: { initial: Visual; changes: Visual[] }) {
  const [visual, setVisual] = useState<Visual>(initial);
  return <ReportView output={output} title="انجام در مهلت" visual={visual} onVisualChange={(v) => { changes.push(v); setVisual(v); }} />;
}

const input = (label: string) => document.querySelector<HTMLInputElement>(`.ant-modal input[aria-label="${label}"]`)!;
const dialogOpen = () => !!document.querySelector(".ant-modal input[aria-label=\"هدف\"]");
const apply = () => click(button(document.querySelector(".ant-modal")!, "اعمال"));

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

describe("«هدف» of a report", () => {
  it("sets a measure's target and red line in percent, keeps them as ratios, and the table shows them", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "table" }} changes={changes} />);
    expect(cells(page.div, 1)).toEqual({ "تهران": "", "اصفهان": "", "شیراز": "" });

    await click(button(page.div, "هدف"));
    await waitFor(dialogOpen, "the goal dialog");
    await act(async () => { typeInto(input("هدف"), "95"); });
    await act(async () => { typeInto(input("مرز قرمز"), "90"); });
    await apply();
    await waitFor(() => changes.length === 1, "the new visual");
    expect(changes[0]).toEqual({ type: "table", goals: { m0: { target: 0.95, critical: 0.9 } } });
    expect(cells(page.div, 1)).toEqual({ "تهران": "rpt-cell-good", "اصفهان": "rpt-cell-warning", "شیراز": "rpt-cell-critical" });

    // opened again, it shows the goal in percent
    await click(button(page.div, "هدف"));
    await waitFor(dialogOpen, "the goal dialog again");
    expect([input("هدف").value, input("مرز قرمز").value]).toEqual(["95", "90"]);
    await page.unmount();
  });

  it("refuses a red line on the wrong side of the target, as the server does", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{}} changes={changes} />);
    await click(button(page.div, "هدف"));
    await waitFor(dialogOpen, "the goal dialog");
    await act(async () => { typeInto(input("هدف"), "90"); });
    await act(async () => { typeInto(input("مرز قرمز"), "95"); });
    await apply();
    await waitFor(() => !!document.querySelector(".ant-modal .ant-alert-error"), "the error");
    expect(document.querySelector(".ant-modal .ant-alert-error")!.textContent).toBe("مرز قرمز باید پایین‌تر از هدف باشد.");
    expect(changes).toEqual([]);

    // lower being better, the red line is above the target
    await click([...document.querySelectorAll<HTMLElement>(".ant-modal .ant-segmented-item")].find((x) => x.textContent === "کمتر باشد")!);
    await apply();
    await waitFor(() => changes.length === 1, "the new visual");
    expect(changes[0].goals).toEqual({ m0: { target: 0.9, critical: 0.95, better: "lower" } });
    await page.unmount();
  });

  it("adds table cell rules to the measure chosen", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "table", goals: { m0: sla } }} changes={changes} />);
    await click(button(page.div, "هدف"));
    await waitFor(dialogOpen, "the goal dialog");
    await pick(document.querySelector(".ant-modal .ant-select")!, "تعداد"); // the measure (no rule has a select yet)
    await waitFor(() => input("هدف").value === "", "the count's (empty) goal");
    await click(button(document.querySelector(".ant-modal")!, "قاعدهٔ تازه"));
    await waitFor(() => !!input("مقدار"), "the new rule");
    await act(async () => { typeInto(input("مقدار"), "30"); });
    await apply();
    await waitFor(() => changes.length === 1, "the new visual");
    // the other measure's goal is kept
    expect(changes[0].goals).toEqual({ m0: sla, m1: { rules: [{ op: "lt", value: 30, color: "critical" }] } });
    expect(cells(page.div, 2)).toEqual({ "تهران": "", "اصفهان": "", "شیراز": "rpt-cell-critical" });
    await page.unmount();
  });

  it("is not offered to someone who may not change the report", async () => {
    const page = await show(<ReportView output={output} title="انجام در مهلت" visual={{ goals: { m0: sla } }} />);
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "هدف")).toBe(false);
    await page.unmount();
  });
});

describe("a dashboard's KPI widget", () => {
  it("shows its report's goals", async () => {
    fakeApi({
      "GET /dashboards/d1": () => ({
        id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد شعب", kind: "dashboard",
        layout: [{ id: "k1", type: "kpi", reportId: "r1", span: 6 }],
        filters: [], settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports"],
      }),
      "POST /dashboards/d1/run": () => ({
        id: "d1", canExport: false,
        widgets: [{ id: "k1", ok: true, report: { id: "r1", title: "انجام در مهلت", visual: { goals: { m0: sla } } }, output }],
      }),
    });
    const page = await renderRoutes([{ path: "/dashboards/:id", element: theme(<DashboardPage />) }], "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".rpt-kpi"), "the tiles");
    expect(page.div.querySelector(".rpt-kpi")!.classList.contains("rpt-kpi-warning")).toBe(true);
    expect(page.div.querySelector(".rpt-kpi-goal")!.textContent).toContain("هدف ۹۵٪");
    await page.unmount();
  });
});

describe("a report's goals and series", () => {
  const both = output.spec; // the on-time ratio (m0) and the count (m1)
  const visual: Visual = { type: "bar", measure: "m1", goals: { m0: sla, m1: { target: 200 } }, series: { m0: { type: "line", axis: "left" }, m1: { type: "bar" } } };
  const of = (...measures: QuerySpec["measures"]): QuerySpec => ({ ...both, measures });

  it("follow their measure when the measures change, and go with one removed", () => {
    // swapped (and relabelled): each keeps its own
    expect(realignVisual(visual, both, of({ agg: "count", label: "شمار" }, { agg: "avg", field: "onTime" }))).toEqual(
      { type: "bar", measure: "m0", goals: { m1: sla, m0: { target: 200 } }, series: { m1: { type: "line", axis: "left" }, m0: { type: "bar" } } });
    // the ratio removed: the count's settings move to m0, the ratio's go
    expect(realignVisual(visual, both, of({ agg: "count" }))).toEqual({ type: "bar", measure: "m0", goals: { m0: { target: 200 } }, series: { m0: { type: "bar" } } });
    // another aggregation of the field is another measure
    expect(realignVisual(visual, both, of({ agg: "avg", field: "onTime" }, { agg: "count_distinct", field: "branch" }))).toEqual(
      { type: "bar", goals: { m0: sla }, series: { m0: { type: "line", axis: "left" } } });
    // another dataset's measures are other measures; equal measures pair in order
    expect(realignVisual(visual, both, { ...both, dataset: "system:cases" })).toEqual({ type: "bar" });
    expect([...measureMoves(of({ agg: "count" }, { agg: "count" }), of({ agg: "sum", field: "x" }, { agg: "count" }, { agg: "count" }))]).toEqual([["m0", "m1"], ["m1", "m2"]]);
  });

  it("take their colours with them, and the values' colours stay", () => {
    const coloured: Visual = { ...visual, colors: { m0: "success", m1: "info" }, categoryColors: { thr: "error" } };
    // swapped: each keeps its own colour
    expect(realignVisual(coloured, both, of({ agg: "count" }, { agg: "avg", field: "onTime" }))).toMatchObject(
      { colors: { m1: "success", m0: "info" }, categoryColors: { thr: "error" } });
    // the ratio removed: its colour goes, the count's moves to m0
    const left = realignVisual(coloured, both, of({ agg: "count" }));
    expect([left.colors, left.categoryColors]).toEqual([{ m0: "info" }, { thr: "error" }]);
    // of another dataset no measure's colour stays
    expect(realignVisual(coloured, both, { ...both, dataset: "system:cases" })).toEqual({ type: "bar", categoryColors: { thr: "error" } });
  });

  it("are saved with the measures the report page previewed, each on its own", async () => {
    const catalog = {
      datasets: [{
        key: "system:tasks", label: "کارها", noun: "کار", group: "system", canExport: false, defaultTime: null,
        fields: [
          { key: "branch", label: "شعبه", type: "select", dimension: true, measure: false, filterable: true, aggs: ["count"], buckets: [], options: [{ value: "thr", label: "تهران" }], sensitive: false, masked: false, highCardinality: false },
          { key: "onTime", label: "انجام در مهلت", type: "bool", dimension: false, measure: true, filterable: true, aggs: ["count", "avg"], buckets: [], sensitive: false, masked: false, highCardinality: false },
        ],
      }],
      examples: [], aggregations: [], buckets: [], charts: [],
    } as unknown as Catalog;
    // the designer drops the ratio: the count is m0 now
    const counted: ReportOutput = {
      ...output, spec: of({ agg: "count" }),
      result: { ...result, columns: [result.columns[0], { ...result.columns[2], key: "m0" }], rows: result.rows.map((x) => ({ d0: x.d0, d0Label: x.d0Label, m0: x.m1 })), totals: { m0: 220 } },
    };
    const calls = fakeApi({
      "GET /reports/r1": () => ({
        id: "r1", workspaceId: "w1", securableId: "s1", title: "انجام در مهلت", spec: both, source: "manual",
        visual: { type: "table", measure: "m1", goals: { m0: sla, m1: { target: 200 } } },
        createdAt: "2026-11-20T08:00:00Z", updatedAt: "2026-11-20T08:00:00Z", permissions: ["view_reports", "manage_reports"],
      }),
      "POST /reports/r1/run": () => output,
      "GET /reports/catalog": () => catalog,
      "GET /query/rql/fields": () => [],
      "POST /reports/query": () => counted,
      "PUT /reports/r1": () => null,
    });
    const page = await renderRoutes([{ path: "/reports/:id", element: theme(<ReportPage />) }], "/reports/r1");
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 3, "the report's table");
    expect(cells(page.div, 1)).toEqual({ "تهران": "rpt-cell-good", "اصفهان": "rpt-cell-warning", "شیراز": "rpt-cell-critical" });

    await click(button(page.div, "ویرایش"));
    await waitFor(() => [...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "اجرای گزارش"), "the builder");
    await click(button(page.div, "اجرای گزارش"));
    await waitFor(() => page.div.querySelectorAll(".ant-table-thead th").length === 2, "the preview");
    // the count is coloured by its own goal (under 200: red), not by the ratio's 95% that its column held
    expect(cells(page.div, 1)).toEqual({ "تهران": "rpt-cell-critical", "اصفهان": "rpt-cell-critical", "شیراز": "rpt-cell-critical" });

    await click(button(page.div, "ذخیرهٔ تغییرات"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const saved = calls.find((c) => c.method === "PUT")!.body;
    expect(saved.spec.measures).toEqual([{ agg: "count" }]);
    expect(saved.visual).toEqual({ type: "table", measure: "m0", goals: { m0: { target: 200 } } });
    await page.unmount();
  });
});
