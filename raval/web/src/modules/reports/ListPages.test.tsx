// A list («فهرست») on screen is read a page at a time: its pager asks the server for the page chosen — the saved report's
// run, else the spec's query —, the same rows under the same access as the first page. Run: npx vitest run src/modules/reports
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { faNum } from "@/lib/persian";
import type { QueryResult, ReportOutput } from "./api";
import { ResultTable } from "./charts/ReportChart";
import { ReportView } from "./ReportView";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: React.forwardRef(function FakeChart() { return React.createElement("div", { className: "fake-chart" }); }) };
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const TOTAL = 120;
const SIZE = 50;

/** The rows from `offset` on (the loans by number; their amounts a million rial apart). */
function rows(offset: number, size: number) {
  return Array.from({ length: Math.max(0, Math.min(size, TOTAL - offset)) }, (_, i) => {
    const n = offset + i + 1;
    return { d0: `L-${n}`, d1: "thr", d1Label: "تهران", d2: n * 1_000_000, d3: n % 2 === 0, d3Label: n % 2 === 0 ? "بله" : "خیر" };
  });
}

const page = (offset: number, size = SIZE): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "شماره", role: "dimension", type: "text", field: "_number", masked: false },
    { key: "d1", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false },
    { key: "d2", label: "مبلغ", role: "dimension", type: "number", field: "amount", format: "currency", masked: false },
    { key: "d3", label: "تأیید شده", role: "dimension", type: "bool", field: "approved", masked: false },
  ],
  rows: rows(offset, size),
  totals: null,
  truncated: false, cached: false, elapsedMs: 4, warnings: [],
  total: TOTAL, offset, pageSize: size,
});

const output = (offset = 0): ReportOutput => ({
  spec: { dataset: "form:loan", dimensions: [{ field: "_number" }, { field: "branch" }, { field: "amount" }, { field: "approved" }], measures: [],
    sort: [{ by: "amount", dir: "desc" }] },
  understood: "فهرست درخواست وام",
  result: page(offset),
  chart: { type: "table", reason: "فهرست", alternatives: [], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport: false,
});

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const show = (el: React.ReactNode) => renderRoutes([{ path: "/", element: theme(el) }], "/");
/** The text of each cell of the table's body rows. */
const cells = (root: ParentNode) => [...root.querySelectorAll(".ant-table-tbody tr.ant-table-row")]
  .map((tr) => [...tr.querySelectorAll("td")].map((td) => td.textContent));
/** A loan's number as the table shows it (Persian digits). */
const loan = (n: number) => `L-${faNum(n)}`;
/** A page item's link (rc-pagination's button for that page). */
const pageItem = (root: ParentNode, n: number) => root.querySelector<HTMLElement>(`.ant-pagination-item-${n} a`)!;
const active = (root: ParentNode) => root.querySelector(".ant-pagination-item-active")?.textContent;

describe("a list read a page at a time", () => {
  it("turns the pages of a question's list with its spec's query", async () => {
    const calls = fakeApi({ "POST /reports/query": (body) => ({ ...output(body.offset), result: page(body.offset, body.pageSize) }) });
    const t = await show(<ReportView output={output()} title="وام‌ها" />);
    expect(cells(t.div)).toHaveLength(SIZE);
    expect(cells(t.div)[0][0]).toBe(loan(1));
    expect(cells(t.div)[0][1]).toBe("تهران");
    expect(cells(t.div)[1][3]).toBe("بله");
    // the pager knows every row: three pages of fifty
    expect([...t.div.querySelectorAll(".ant-pagination-item")].map((li) => li.textContent)).toEqual(["۱", "۲", "۳"]);
    expect(t.div.textContent).toContain(`${faNum(TOTAL)} ردیف`);

    await click(pageItem(t.div, 2));
    await waitFor(() => cells(t.div)[0]?.[0] === loan(51), "the second page");
    expect(calls.filter((c) => c.path === "/reports/query").map((c) => c.body)).toEqual([{ spec: output().spec, offset: 50, pageSize: 50 }]);
    expect(active(t.div)).toBe("۲");
    expect(cells(t.div)).toHaveLength(SIZE);

    await click(pageItem(t.div, 3));
    await waitFor(() => cells(t.div)[0]?.[0] === loan(101), "the last page");
    expect(cells(t.div)).toHaveLength(TOTAL - 100);
    expect(active(t.div)).toBe("۳");
    await t.unmount();
  });

  it("turns the pages of a saved report with its own run (the report as saved, under the viewer's access)", async () => {
    const calls = fakeApi({ "POST /reports/r1/run": (body) => ({ ...output(body.offset), result: page(body.offset, body.pageSize) }) });
    const t = await show(<ReportView output={output()} title="وام‌ها" reportId="r1" />);
    await click(pageItem(t.div, 3));
    await waitFor(() => cells(t.div)[0]?.[0] === loan(101), "the last page");
    expect(calls.map((c) => [c.method, c.path, c.body])).toEqual([["POST", "/reports/r1/run", { offset: 100, pageSize: 50 }]]);
    await t.unmount();
  });

  it("shows the rows it has when there is no pager to turn: a dashboard's first rows of all of them", async () => {
    const t = await show(<ResultTable result={page(0, 10)} />);
    expect(cells(t.div)).toHaveLength(10);
    expect(t.div.querySelector(".ant-pagination")).toBeNull();
    expect(t.div.textContent).toContain(`${faNum(10)} ردیف از ${faNum(TOTAL)}`);
    // an amount is a number in its own column, formatted as the field's figures are
    expect(cells(t.div)[0][2]).toMatch(/[۰-۹]/);
    expect(t.div.querySelector(".ant-table-tbody td.num")).not.toBeNull();
    await t.unmount();
  });

  it("is a whole list's table when every row came at once (no page read)", async () => {
    const whole: QueryResult = { ...page(0, TOTAL), offset: null, pageSize: null };
    const t = await show(<ResultTable result={whole} />);
    expect(cells(t.div)).toHaveLength(20);
    expect(t.div.querySelectorAll(".ant-pagination-item")).toHaveLength(6);
    expect(t.div.textContent).toContain(`${faNum(TOTAL)} ردیف`);
    // no sorting a list by its columns' headers: its order is the one asked for
    expect(t.div.querySelector(".ant-table-column-has-sorters")).toBeNull();
    await t.unmount();
  });
});
