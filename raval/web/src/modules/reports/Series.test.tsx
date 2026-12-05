// «سری‌ها» of a report: a bar, line or area chart draws every measure — two units on two value axes —, each as bars or a
// line against the main axis or the second one, kept in the report's visual; one measure can still be chosen alone, and
// «همهٔ سنجه‌ها» draws them all again. Run: npx vitest run src/modules/reports
import { act, useState } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, renderRoutes, waitFor } from "@/modules/process/testing";
import type { QueryResult, ReportOutput, Visual } from "./api";
import { ReportView } from "./ReportView";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
// jsdom draws no canvas: the chart shows what it would draw (each series' name, mark and value axis)
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  const FakeChart = React.forwardRef(function FakeChart({ option }: { option: any }, ref: React.Ref<unknown>) {
    React.useImperativeHandle(ref, () => ({ getEchartsInstance: () => ({}) }));
    const drawn = (option?.series ?? []).map((s: any) => [s.name, s.type, s.yAxisIndex ?? 0]);
    return React.createElement("div", { className: "fake-chart", "data-series": JSON.stringify(drawn) });
  });
  return { default: FakeChart };
});

afterEach(() => {
  document.body.innerHTML = "";
});

// the loans of each month: their total amount (rial) and their number
const result: QueryResult = {
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "ماه", role: "dimension", type: "text", bucket: "jalali_month", masked: false },
    { key: "m0", label: "مجموع مبلغ", role: "measure", type: "number", agg: "sum", format: "currency", masked: false },
    { key: "m1", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
  ],
  rows: [
    { d0: "1404-01", d0Label: "فروردین ۱۴۰۴", m0: 2.1e10, m1: 40 },
    { d0: "1404-02", d0Label: "اردیبهشت ۱۴۰۴", m0: 2.6e10, m1: 52 },
    { d0: "1404-03", d0Label: "خرداد ۱۴۰۴", m0: 1.9e10, m1: 37 },
  ],
  totals: { m0: 6.6e10, m1: 129 },
  truncated: false, cached: false, elapsedMs: 3, warnings: [],
};
const output: ReportOutput = {
  spec: { dataset: "form:loan", dimensions: [{ field: "createdAt", bucket: "jalali_month" }], measures: [{ agg: "sum", field: "amount" }, { agg: "count" }] },
  understood: "مبلغ و تعداد وام‌ها به تفکیک ماه",
  result,
  chart: { type: "bar", reason: "مقایسهٔ دوره‌ها", alternatives: ["line", "area"], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport: false,
};

/** A report on screen whose visual its page keeps (as the report page does until «ذخیرهٔ تغییرات»). */
function Editable({ initial, changes }: { initial: Visual; changes: Visual[] }) {
  const [visual, setVisual] = useState<Visual>(initial);
  return <ReportView output={output} title="وام‌ها" visual={visual} onVisualChange={(v) => { changes.push(v); setVisual(v); }} />;
}

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const show = (el: React.ReactNode) => renderRoutes([{ path: "/", element: theme(el) }], "/");
const drawn = (root: ParentNode) => JSON.parse(root.querySelector(".fake-chart")!.getAttribute("data-series")!);
/** The choice with that text in a measure's row of «سری‌ها». */
const choice = (measure: string, text: string) =>
  [...document.querySelectorAll<HTMLElement>(`.rpt-series-row[data-measure="${measure}"] .ant-segmented-item`)].find((x) => x.textContent === text)!;
const disabled = (el: HTMLElement) => el.classList.contains("ant-segmented-item-disabled");
/** The card's second select: the chart type's comes first. */
const measureSelect = (root: ParentNode) => root.querySelectorAll(".ant-card-extra .ant-select")[1];

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

describe("a report's «سری‌ها»", () => {
  it("draws the amount as bars on the main axis and the number as a line on the second, and changes each as asked", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "bar" }} changes={changes} />);
    expect(drawn(page.div)).toEqual([["مجموع مبلغ", "bar", 0], ["تعداد", "line", 1]]);

    await click(button(page.div, "سری‌ها"));
    await waitFor(() => !!choice("m1", "ستون"), "the series of each measure");
    // the main axis holds the amount (rial): the number cannot join it
    expect(disabled(choice("m1", "محور راست"))).toBe(true);
    expect(disabled(choice("m1", "محور چپ"))).toBe(false);

    await click(choice("m1", "ستون"));
    await waitFor(() => changes.length === 1, "the new visual");
    expect(changes[0]).toEqual({ type: "bar", series: { m0: { type: "bar", axis: "right" }, m1: { type: "bar", axis: "left" } } });
    expect(drawn(page.div)).toEqual([["مجموع مبلغ", "bar", 0], ["تعداد", "bar", 1]]);

    // the amount hidden: the number alone, on its own axis; the last measure shown cannot be hidden
    await click(choice("m0", "پنهان"));
    await waitFor(() => changes.length === 2, "the amount hidden");
    expect(changes[1].series).toEqual({ m0: { type: "bar", axis: "right", hidden: true }, m1: { type: "bar", axis: "left" } });
    expect(drawn(page.div)).toEqual([["تعداد", "bar", 0]]);
    expect(disabled(choice("m1", "پنهان"))).toBe(true);
    // shown again on the main axis: the number's axis is the other one
    await click(choice("m0", "محور راست"));
    await waitFor(() => changes.length === 3, "the amount shown again");
    expect(drawn(page.div)).toEqual([["مجموع مبلغ", "bar", 0], ["تعداد", "bar", 1]]);
    await page.unmount();
  });

  it("gives way to one measure chosen alone, and «همهٔ سنجه‌ها» draws them all again", async () => {
    const changes: Visual[] = [];
    const page = await show(<Editable initial={{ type: "bar", series: { m1: { type: "bar", axis: "left" } } }} changes={changes} />);
    const select = measureSelect(page.div);
    expect(select.textContent).toContain("همهٔ سنجه‌ها");
    await pick(select, "تعداد");
    await waitFor(() => changes.length === 1, "the measure chosen");
    expect(changes[0].measure).toBe("m1");
    expect(drawn(page.div)).toEqual([["تعداد", "bar", 0]]);
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "سری‌ها")).toBe(false);

    await pick(select, "همهٔ سنجه‌ها");
    await waitFor(() => changes.length === 2, "every measure again");
    expect(changes[1].measure).toBeUndefined();
    // the series kept as they were set
    expect(drawn(page.div)).toEqual([["مجموع مبلغ", "bar", 0], ["تعداد", "bar", 1]]);
    await page.unmount();
  });

  it("is a chart's own: a pie of the same result shows one measure, with no series to set", async () => {
    const page = await show(<ReportView output={output} title="وام‌ها" visual={{ type: "pie" }} />);
    expect(drawn(page.div)).toEqual([[null, "pie", 0]]);
    expect(measureSelect(page.div).textContent).toContain("مجموع مبلغ");
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "سری‌ها")).toBe(false);
    await page.unmount();
  });
});
