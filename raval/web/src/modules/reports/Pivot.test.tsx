// A pivot table: every measure under each value across, an outer grouping's lines folding their inner ones, and the server's
// subtotals and grand total — a cut result's «جمع» was the sum of the cells shown, and an average had none.
// Run: npx vitest run src/modules/reports
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { click, renderRoutes, waitFor } from "@/modules/process/testing";
import type { QueryResult, ResultColumn } from "./api";
import { PivotTable } from "./charts/ReportChart";
import { pivotModel } from "./charts/pivot";

afterEach(() => {
  document.body.innerHTML = "";
});

const col = (key: string, label: string, role: "dimension" | "measure", extra: Partial<ResultColumn> = {}): ResultColumn =>
  ({ key, label, role, type: role === "measure" ? "number" : "select", masked: false, ...extra });

// loans by branch and type — the top three cells only (Mashhad and personal loans were cut) — counted and averaged
const cut: QueryResult = {
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    col("d0", "شعبه", "dimension"), col("d1", "نوع وام", "dimension"),
    col("m0", "تعداد", "measure", { agg: "count", format: "integer" }), col("m1", "میانگین مبلغ", "measure", { agg: "avg", format: "decimal" }),
  ],
  rows: [
    { d0: "thr", d0Label: "تهران", d1: "home", d1Label: "مسکن", m0: 30, m1: 100 },
    { d0: "thr", d0Label: "تهران", d1: "car", d1Label: "خودرو", m0: 30, m1: 120 },
    { d0: "isf", d0Label: "اصفهان", d1: "home", d1Label: "مسکن", m0: 20, m1: 90 },
  ],
  totals: { m0: 135, m1: 105 },
  pivot: {
    rows: ["d0"], column: "d1",
    totals: [
      { by: ["d0"], d0: "thr", d0Label: "تهران", m0: 70, m1: 110 },
      { by: ["d0"], d0: "isf", d0Label: "اصفهان", m0: 45, m1: 95 },
      { by: ["d0"], d0: "msh", d0Label: "مشهد", m0: 20, m1: 85 },
      { by: ["d1"], d1: "home", d1Label: "مسکن", m0: 60, m1: 97 },
      { by: ["d1"], d1: "car", d1Label: "خودرو", m0: 45, m1: 118 },
      { by: ["d1"], d1: "personal", d1Label: "شخصی", m0: 30, m1: 80 },
    ],
  },
  truncated: true, cached: false, elapsedMs: 2, warnings: [],
};

// by branch, then type, across the decision
const deep: QueryResult = {
  ...cut,
  columns: [cut.columns[0], cut.columns[1], col("d2", "نتیجه", "dimension"), cut.columns[2]],
  rows: [
    { d0: "thr", d0Label: "تهران", d1: "home", d1Label: "مسکن", d2: "ok", d2Label: "تأیید", m0: 12 },
    { d0: "thr", d0Label: "تهران", d1: "car", d1Label: "خودرو", d2: "ok", d2Label: "تأیید", m0: 8 },
    { d0: "thr", d0Label: "تهران", d1: "home", d1Label: "مسکن", d2: "no", d2Label: "رد", m0: 3 },
    { d0: "isf", d0Label: "اصفهان", d1: "home", d1Label: "مسکن", d2: "ok", d2Label: "تأیید", m0: 5 },
  ],
  totals: { m0: 40 },
  truncated: false,
  pivot: {
    rows: ["d0", "d1"], column: "d2",
    totals: [
      { by: ["d0"], d0: "thr", m0: 23 }, { by: ["d0"], d0: "isf", m0: 5 },
      { by: ["d0", "d2"], d0: "thr", d2: "ok", m0: 20 }, { by: ["d0", "d2"], d0: "thr", d2: "no", m0: 3 }, { by: ["d0", "d2"], d0: "isf", d2: "ok", m0: 5 },
      { by: ["d0", "d1"], d0: "thr", d1: "home", m0: 15 }, { by: ["d0", "d1"], d0: "thr", d1: "car", m0: 8 }, { by: ["d0", "d1"], d0: "isf", d1: "home", m0: 5 },
      { by: ["d2"], d2: "ok", m0: 25 }, { by: ["d2"], d2: "no", m0: 3 },
    ],
  },
};

const show = (result: QueryResult) =>
  renderRoutes([{ path: "/", element: <ConfigProvider theme={{ token: { motion: false } }}><PivotTable result={result} /></ConfigProvider> }], "/");
const texts = (els: Iterable<Element>) => [...els].map((e) => e.textContent ?? "");
const body = (root: ParentNode) => [...root.querySelectorAll(".ant-table-tbody tr.ant-table-row")].map((tr) => texts(tr.querySelectorAll("td")));

describe("a pivot table", () => {
  it("shows every measure under each value across, and the server's totals of a cut result", async () => {
    const page = await show(cut);
    // two header rows: the values across over their measures, then «جمع»
    const [top, under] = [...page.div.querySelectorAll(".ant-table-thead tr")];
    expect(texts(top.querySelectorAll("th"))).toEqual(["شعبه", "مسکن", "خودرو", "جمع"]);
    expect(texts(under.querySelectorAll("th"))).toEqual(["تعداد", "میانگین مبلغ", "تعداد", "میانگین مبلغ", "تعداد", "میانگین مبلغ"]);
    // Tehran's «جمع» is its 70 loans (the shown cells add up to 60), its average the server's; a cut cell is a dash
    expect(body(page.div)).toEqual([
      ["تهران", "۳۰", "۱۰۰", "۳۰", "۱۲۰", "۷۰", "۱۱۰"],
      ["اصفهان", "۲۰", "۹۰", "—", "—", "۴۵", "۹۵"],
    ]);
    expect(texts(page.div.querySelectorAll(".ant-table-summary td"))).toEqual(["جمع کل", "۶۰", "۹۷", "۴۵", "۱۱۸", "۱۳۵", "۱۰۵"]);
    await page.unmount();
  });

  it("folds an outer grouping's lines under its subtotals", async () => {
    const page = await show(deep);
    expect(texts(page.div.querySelector(".ant-table-thead tr")!.querySelectorAll("th"))).toEqual(["شعبه / نوع وام", "تأیید", "رد", "جمع"]);
    const lines = () => body(page.div).map((cells) => cells.join(" "));
    expect(lines()).toEqual([
      "تهران ۲۰ ۳ ۲۳", "مسکن ۱۲ ۳ ۱۵", "خودرو ۸ — ۸",
      "اصفهان ۵ — ۵", "مسکن ۵ — ۵",
    ]);
    expect(page.div.querySelectorAll("tr.ant-table-row-level-1").length).toBe(3);
    expect(texts(page.div.querySelectorAll(".ant-table-summary td"))).toEqual(["جمع کل", "۲۵", "۳", "۴۰"]);
    // folded, Tehran keeps its subtotals and its types go
    await click(page.div.querySelector<HTMLElement>("tr.ant-table-row-level-0 .ant-table-row-expand-icon")!);
    await waitFor(() => lines().length === 3, "Tehran folded");
    expect(lines()).toEqual(["تهران ۲۰ ۳ ۲۳", "اصفهان ۵ — ۵", "مسکن ۵ — ۵"]);
    await page.unmount();
  });

  it("without the server's subtotals shows the cells and the grand total, and says so", async () => {
    const page = await show({ ...cut, pivot: null });
    expect(body(page.div)[0]).toEqual(["تهران", "۳۰", "۱۰۰", "۳۰", "۱۲۰", "—", "—"]);
    expect(texts(page.div.querySelectorAll(".ant-table-summary td")).slice(-2)).toEqual(["۱۳۵", "۱۰۵"]);
    expect(page.div.textContent).toContain("جمع‌های جزء برای این تعداد گروه حساب نشد.");
    await page.unmount();
  });
});

describe("a pivot's model", () => {
  it("puts a time bucket's values across in time order, whatever order the rows come in", () => {
    const monthly: QueryResult = {
      ...cut,
      columns: [cut.columns[0], col("d1", "ماه", "dimension", { type: "bucket", bucket: "jalali_month" }), cut.columns[2]],
      rows: [
        { d0: "thr", d1: "1405-03", d1Label: "خرداد", m0: 1 },
        { d0: "isf", d1: "1405-01", d1Label: "فروردین", m0: 2 },
        { d0: "thr", d1: "1405-02", d1Label: "اردیبهشت", m0: 3 },
      ],
    };
    expect(pivotModel(monthly)!.columns.map((c) => c.label)).toEqual(["فروردین", "اردیبهشت", "خرداد"]);
  });

  it("is for two or three groupings with a measure", () => {
    expect(pivotModel({ ...cut, columns: [cut.columns[0], cut.columns[2]] })).toBeNull();
    expect(pivotModel({ ...cut, columns: [cut.columns[0], cut.columns[1]] })).toBeNull();
    expect(pivotModel(cut)!.exact).toBe(true);
    expect(pivotModel({ ...cut, pivot: undefined })!.exact).toBe(false);
  });
});
