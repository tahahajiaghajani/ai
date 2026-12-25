// «رنگ سری‌ها» of a report: whoever may change its visual gives each series or category the chart draws a colour of the
// palette, or «پیش‌فرض» again — kept in the visual (`colors` per measure column, `categoryColors` per value); a reader sees
// the colours without the choice. Run: npx vitest run src/modules/reports
import { act, useState } from "react";
import { ConfigProvider, theme as antTheme } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { QueryResult, ReportOutput, Visual } from "./api";
import { DashboardPage } from "./Dashboards";
import { ReportPage } from "./ReportPage";
import { ReportView } from "./ReportView";
import { SERIES } from "./charts/options";
import { visualToSave } from "./visual";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
// jsdom draws no canvas: the chart shows the colours it would draw — each series' and the bars' of their own
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  const FakeChart = React.forwardRef(function FakeChart({ option }: { option: any }, ref: React.Ref<unknown>) {
    React.useImperativeHandle(ref, () => ({ getEchartsInstance: () => ({}) }));
    const drawn = (option?.series ?? []).map((s: any) => [
      s.name ?? null, s.itemStyle?.color ?? null, (s.data ?? []).map((d: any) => (d && typeof d === "object" ? d.itemStyle?.color ?? null : null)),
    ]);
    return React.createElement("div", { className: "fake-chart", "data-colors": JSON.stringify(drawn) });
  });
  return { default: FakeChart };
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// the loans of three branches: one measure, so each bar can wear its branch's colour
const result: QueryResult = {
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "شعبه", role: "dimension", type: "select", masked: false },
    { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
  ],
  rows: [{ d0: "tehran", d0Label: "تهران", m0: 12 }, { d0: "isfahan", d0Label: "اصفهان", m0: 7 }, { d0: "ahvaz", d0Label: "اهواز", m0: 3 }],
  totals: { m0: 22 },
  truncated: false, cached: false, elapsedMs: 2, warnings: [],
};
const output: ReportOutput = {
  spec: { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] },
  understood: "تعداد درخواست وام به تفکیک شعبه",
  result,
  chart: { type: "bar", reason: "مقایسهٔ دسته‌ها", alternatives: ["pie"], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport: false,
};

const ERROR = "#dc3c3d";
const INFO = "#1b64be";
const SUCCESS = "#0aac23";

/** A report on screen whose visual its page keeps (as the report page does until «ذخیرهٔ تغییرات»). */
function Editable({ initial, changes }: { initial: Visual; changes: Visual[] }) {
  const [visual, setVisual] = useState<Visual>(initial);
  return <ReportView output={output} title="وام‌ها" visual={visual} onVisualChange={(v) => { changes.push(v); setVisual(v); }} />;
}

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const show = (el: React.ReactNode) => renderRoutes([{ path: "/", element: theme(el) }], "/");
const drawn = (root: ParentNode) => JSON.parse(root.querySelector(".fake-chart")!.getAttribute("data-colors")!);
const hasButton = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].some((b) => b.textContent?.replace(/\s/g, "") === text.replace(/\s/g, ""));
const colorButton = (root: ParentNode) => [...root.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent?.replace(/\s/g, "") === "رنگسری‌ها")!;
/** The rows of «رنگ سری‌ها»: what each colours (kind:key). */
const rows = () => [...document.querySelectorAll<HTMLElement>(".rpt-series-row[data-color]")].map((r) => r.dataset.color);

/** Opens the colour choice of a row (mousedown on its select, as a pointer does) and clicks the choice with that name. */
async function choose(row: string, label: string) {
  const select = document.querySelector(`.rpt-series-row[data-color="${row}"] .ant-select`)!;
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.title === label);
  await waitFor(() => !!option(), `the choice «${label}» of ${row}`);
  await click(option()!);
}

describe("a report's «رنگ سری‌ها»", () => {
  it("lists the measure and each bar the chart draws, and gives each a colour of the palette or its default again", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "bar" }} changes={changes} />);
    expect(drawn(page.div)).toEqual([["تعداد", SERIES[0], [null, null, null]]]);

    await click(colorButton(page.div));
    await waitFor(() => rows().length > 0, "the series and categories");
    expect(rows()).toEqual(["measure:m0", "value:tehran", "value:isfahan", "value:ahvaz"]);

    // Tehran's bar in the colour of an error
    await choose("value:tehran", "خطا");
    await waitFor(() => changes.length === 1, "the visual with Tehran's colour");
    expect(changes[0]).toEqual({ type: "bar", categoryColors: { tehran: "error" } });
    expect(drawn(page.div)).toEqual([["تعداد", SERIES[0], [ERROR, null, null]]]);

    // the measure's series calm blue, Tehran's bar keeps its own
    await choose("measure:m0", "اطلاع");
    await waitFor(() => changes.length === 2, "the visual with the measure's colour");
    expect(changes[1]).toEqual({ type: "bar", categoryColors: { tehran: "error" }, colors: { m0: "info" } });
    expect(drawn(page.div)).toEqual([["تعداد", INFO, [ERROR, null, null]]]);

    // «پیش‌فرض»: the colour given is taken away
    await choose("value:tehran", "پیش‌فرض");
    await waitFor(() => changes.length === 3, "Tehran's colour taken away");
    expect(changes[2].categoryColors).toBeUndefined();
    expect(changes[2].colors).toEqual({ m0: "info" });
    expect(drawn(page.div)).toEqual([["تعداد", INFO, [null, null, null]]]);
    await page.unmount();
  });

  it("follows the chart drawn: a pie's parts, by their values, and the colours already given", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "pie", colors: { m0: "info" }, categoryColors: { isfahan: "success" } }} changes={changes} />);
    expect(drawn(page.div)).toEqual([[null, null, [SERIES[0], SUCCESS, SERIES[2]]]]);
    await click(colorButton(page.div));
    await waitFor(() => rows().length > 0, "the parts");
    // a pie has no measure's series to colour
    expect(rows()).toEqual(["value:tehran", "value:isfahan", "value:ahvaz"]);
    expect(document.querySelector('.rpt-series-row[data-color="value:isfahan"] .ant-select')!.textContent).toBe("موفق");
    await choose("value:ahvaz", "خطا");
    await waitFor(() => changes.length === 1, "Ahvaz's colour");
    expect(changes[0].categoryColors).toEqual({ isfahan: "success", ahvaz: "error" });
    expect(drawn(page.div)).toEqual([[null, null, [SERIES[0], SUCCESS, ERROR]]]);
    await page.unmount();
  });

  it("on a dark surface draws the dark steps of the colours and of the slots", async () => {
    const dark = (el: React.ReactNode) =>
      <ConfigProvider theme={{ algorithm: antTheme.darkAlgorithm, token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
    const page = await renderRoutes([{
      path: "/", element: dark(<ReportView output={output} title="وام‌ها" visual={{ type: "pie", categoryColors: { tehran: "info" } }} />),
    }], "/");
    // info's dark step, and the second and third slots' (orange, teal)
    expect(drawn(page.div)).toEqual([[null, null, ["#338ced", "#e76624", "#00a888"]]]);
    await page.unmount();
  });

  it("is not offered to a reader, who sees the colours the visual gives", async () => {
    const page = await show(<ReportView output={output} title="وام‌ها" visual={{ type: "bar", colors: { m0: "info" }, categoryColors: { ahvaz: "error" } }} />);
    expect(drawn(page.div)).toEqual([["تعداد", INFO, [null, null, ERROR]]]);
    expect(hasButton(page.div, "رنگ سری‌ها")).toBe(false);
    await page.unmount();
  });
});

describe("a saved report's values' colours", () => {
  // the server gives a value's colour only with a run, of the values its viewer's result shows (Visuals.ForResult)
  const described = {
    id: "r1", workspaceId: "w1", securableId: "s1", title: "وام‌ها", spec: output.spec, source: "manual", visual: { type: "bar", colors: { m0: "info" } },
    createdAt: "2026-11-20T08:00:00Z", updatedAt: "2026-11-20T08:00:00Z", permissions: ["view_reports", "manage_reports"],
  };
  const ran: ReportOutput = { ...output, extra: { id: "r1", title: "وام‌ها", visual: { type: "bar", colors: { m0: "info" }, categoryColors: { tehran: "error", isfahan: "success" } } } };

  it("are drawn as the run gives them, and one taken back to its default is saved as none, the others as they are", async () => {
    const calls = fakeApi({ "GET /reports/r1": () => described, "POST /reports/r1/run": () => ran, "GET /reports/catalog": () => ({ datasets: [] }), "PUT /reports/r1": () => null });
    const page = await renderRoutes([{ path: "/reports/:id", element: theme(<ReportPage />) }], "/reports/r1");
    await waitFor(() => !!page.div.querySelector(".fake-chart"), "the report's chart");
    expect(drawn(page.div)).toEqual([["تعداد", INFO, [ERROR, SUCCESS, null]]]);

    await click(colorButton(page.div));
    await waitFor(() => rows().length > 0, "the series and categories");
    await choose("value:tehran", "پیش‌فرض");
    await waitFor(() => drawn(page.div)[0][2][0] === null, "Tehran's colour taken back");
    await click(button(page.div, "ذخیرهٔ تغییرات"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    // the server keeps the colours of values this person is not shown; Tehran's goes
    expect(calls.find((c) => c.method === "PUT")!.body.visual).toEqual({ type: "bar", colors: { m0: "info" }, categoryColors: { isfahan: "success", tehran: null } });
    await page.unmount();
  });

  it("go as none only when the run gave them and they were taken back", () => {
    const saved: Visual = { type: "pie", categoryColors: { tehran: "error", isfahan: "success" } };
    expect(visualToSave({ type: "pie", categoryColors: { tehran: "error", isfahan: "success" } }, saved)).toEqual(saved);
    expect(visualToSave({ type: "bar", categoryColors: { ahvaz: "info" } }, saved)).toEqual({ type: "bar", categoryColors: { ahvaz: "info", tehran: null, isfahan: null } });
    expect(visualToSave({ type: "bar" }, { type: "pie" })).toEqual({ type: "bar" });
  });
});

describe("a dashboard's widget", () => {
  it("draws its report in the colours the report's visual gives, as the report page does", async () => {
    fakeApi({
      "GET /dashboards/d1": () => ({
        id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد تسهیلات", kind: "dashboard",
        layout: [{ id: "w1", type: "report", reportId: "r1", span: 12, title: "وام‌ها" }, { id: "w2", type: "report", reportId: "r1", span: 12, title: "سهم شعبه‌ها", chart: "pie" }],
        filters: [], settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports"],
      }),
      "POST /dashboards/d1/run": () => {
        const report = { id: "r1", title: "وام‌ها", visual: { type: "bar", colors: { m0: "info" }, categoryColors: { tehran: "error", isfahan: "success" } } };
        return { id: "d1", canExport: false, widgets: [{ id: "w1", ok: true, report, output }, { id: "w2", ok: true, report, output }] };
      },
    });
    const page = await renderRoutes([{ path: "/dashboards/:id", element: theme(<DashboardPage />) }], "/dashboards/d1");
    await waitFor(() => page.div.querySelectorAll(".fake-chart").length === 2, "the widgets");
    const [bars, pie] = [...page.div.querySelectorAll(".fake-chart")].map((c) => JSON.parse(c.getAttribute("data-colors")!));
    expect(bars).toEqual([["تعداد", INFO, [ERROR, SUCCESS, null]]]);
    expect(pie).toEqual([[null, null, [ERROR, SUCCESS, SERIES[2]]]]);
    await page.unmount();
  });
});
