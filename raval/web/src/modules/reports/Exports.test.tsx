// Prints, PDFs, images and Excel files of reports and dashboards follow «خروجی و چاپ», as the Excel file does: offered only
// with it, allowed and audited by the server before the browser makes them, and without it a print shows a notice only.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { ReportOutput } from "./api";
import { DashboardPage } from "./Dashboards";
import { NOT_PRINTED, ReportView } from "./ReportView";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
// jsdom draws no canvas: a chart whose instance the page can ask for its image
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  const FakeChart = React.forwardRef(function FakeChart(_props: unknown, ref: React.Ref<unknown>) {
    React.useImperativeHandle(ref, () => ({ getEchartsInstance: () => ({}) }));
    return React.createElement("div", { className: "fake-chart" });
  });
  return { default: FakeChart };
});
vi.mock("./charts/png", () => ({ chartPng: () => "data:image/png;base64,AAAA" }));

const output = (canExport: boolean): ReportOutput => ({
  spec: { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] },
  understood: "تعداد درخواست وام به تفکیک شعبه",
  result: {
    dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست وام",
    columns: [
      { key: "branch", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false },
      { key: "count", label: "تعداد", role: "measure", type: "number", agg: "count", masked: false },
    ],
    rows: [{ branch: "تهران", count: 3 }, { branch: "اصفهان", count: 2 }],
    truncated: false, cached: false, elapsedMs: 4, warnings: [],
  },
  chart: { type: "bar", reason: "مقایسهٔ دسته‌ها", alternatives: [], stacked: false },
  narrative: { facts: [{ kind: "top", text: "بیشترین: تهران" }], text: "بیشترین: تهران", polished: false },
  canExport,
});

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;

/** The fake api, with one call refused as the server refuses it without «خروجی و چاپ»; returns the refused calls' bodies. */
function refusing(key: string): any[] {
  const refused: any[] = [];
  const inner = globalThis.fetch;
  vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
    const path = new URL(input, "http://raval.test").pathname.replace(/^\/api/, "");
    if (`${init?.method ?? "GET"} ${path}` !== key) return inner(input, init);
    refused.push(JSON.parse(String(init?.body)));
    const body = { status: 403, code: "forbidden", title: "دسترسی «خروجی و چاپ» برای این داده‌ها لازم است." };
    return { ok: false, status: 403, text: async () => JSON.stringify(body) };
  });
  return refused;
}

/** Opens the «خروجی» menu (it opens on hover) and clicks its item. */
async function exportItem(root: HTMLElement, label: string) {
  await act(async () => { button(root, "خروجی").dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
  const item = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((i) => i.textContent === label);
  await waitFor(() => !!item(), `the item «${label}»`);
  await click(item()!);
}

const printed = (calls: { method: string; path: string; body?: any }[], path: string) => calls.filter((c) => c.method === "POST" && c.path === path);

let order: string[];
beforeEach(() => {
  order = [];
  // the toasts render through their own React root: record them instead
  vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
  vi.spyOn(message, "info").mockImplementation((() => Promise.resolve(true)) as any);
  // the browser's print: it fires «beforeprint» itself, synchronously, before its dialog
  vi.spyOn(window, "print").mockImplementation(() => {
    order.push("print");
    window.dispatchEvent(new Event("beforeprint"));
  });
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) { order.push(`save ${this.download}`); });
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("a report's exports", () => {
  it("are not offered without «خروجی و چاپ», and its print is a notice only", async () => {
    const calls = fakeApi({});
    const page = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(false)} title="وام‌ها" reportId="r1" />) }], "/");
    await waitFor(() => !!page.div.querySelector(".rpt-chart-card"), "the report");
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "خروجی")).toBe(false);
    expect(page.div.querySelector(".rpt-chart-card")!.classList.contains("rpt-no-export")).toBe(true);
    expect(page.div.querySelector(".rpt-print-refused")!.textContent).toBe(NOT_PRINTED);
    // the browser's own print (Ctrl+P) asks nothing of the server: what it prints is blank
    await act(async () => { window.dispatchEvent(new Event("beforeprint")); });
    expect(calls).toEqual([]);
    await page.unmount();
  });

  it("print, image and Excel ask the server first; the browser makes them only once it allowed and logged them", async () => {
    const calls = fakeApi({
      "POST /reports/r1/printed": (body) => { order.push(`log ${body.format}`); return { ok: true }; },
    });
    const files: string[] = [];
    const inner = globalThis.fetch;
    vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
      if (!new URL(input, "http://raval.test").pathname.endsWith("/reports/r1/export")) return inner(input, init);
      files.push(init?.method ?? "GET");
      return { ok: true, status: 200, blob: async () => new Blob(["xlsx"]), headers: new Headers({ "Content-Disposition": "attachment; filename=\"loans.xlsx\"" }) };
    });
    Object.assign(URL, { createObjectURL: () => "blob:report", revokeObjectURL: () => {} });
    const page = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="وام‌ها" reportId="r1" />) }], "/");
    await waitFor(() => !!page.div.querySelector(".rpt-chart-card"), "the report");
    expect(page.div.querySelector(".rpt-chart-card")!.classList.contains("rpt-no-export")).toBe(false);
    expect(page.div.querySelector(".rpt-print-refused")).toBeNull();

    await exportItem(page.div, "چاپ / PDF");
    await waitFor(() => order.includes("print"), "the print");
    // logged before it printed, and once: the print the page started is not logged again by its «beforeprint»
    expect(order).toEqual(["log print", "print"]);
    expect(printed(calls, "/reports/r1/printed").map((c) => c.body)).toEqual([{ format: "print" }]);

    await exportItem(page.div, "تصویر نمودار (PNG)");
    await waitFor(() => order.includes("save وام‌ها.png"), "the image");
    expect(order.slice(2)).toEqual(["log png", "save وام‌ها.png"]);

    // the browser's own print (Ctrl+P) cannot wait for the server: it is logged as it starts
    await act(async () => { window.dispatchEvent(new Event("beforeprint")); });
    await waitFor(() => printed(calls, "/reports/r1/printed").length === 3, "the log of Ctrl+P");
    expect(printed(calls, "/reports/r1/printed")[2].body).toEqual({ format: "print" });

    // the saved report's Excel file comes through the page (a refusal is a message, never a page of JSON)
    await exportItem(page.div, "اکسل");
    await waitFor(() => files.length === 1, "the Excel file");
    expect(files).toEqual(["GET"]);
    expect(order.at(-1)).toBe("save loans.xlsx");
    await page.unmount();
  });

  it("a refusal prints and saves nothing", async () => {
    fakeApi({});
    const refused = refusing("POST /reports/printed");
    // an ad-hoc result: the right is its data's
    const page = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="پرسش من" />) }], "/");
    await waitFor(() => !!page.div.querySelector(".rpt-chart-card"), "the report");
    await exportItem(page.div, "چاپ / PDF");
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 1, "the refusal");
    await exportItem(page.div, "تصویر نمودار (PNG)");
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 2, "the second refusal");
    expect(order).toEqual([]);
    expect(vi.mocked(message.error).mock.calls[0][0]).toBe("دسترسی «خروجی و چاپ» برای این داده‌ها لازم است.");
    expect(refused).toEqual([
      { spec: output(true).spec, title: "پرسش من", format: "print" },
      { spec: output(true).spec, title: "پرسش من", format: "png" },
    ]);
    await page.unmount();
  });
});

describe("a dashboard's exports", () => {
  const dashboard = () => ({
    id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد تسهیلات", kind: "dashboard",
    layout: [
      { id: "w1", type: "report", reportId: "r1", span: 12, title: "وام‌ها" },
      { id: "w2", type: "report", reportId: "r2", span: 12, title: "حقوق" },
      { id: "w3", type: "kpi", reportId: "r2", span: 6 },
    ],
    filters: [], settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports"],
  });
  const run = (canExport: boolean, dataExport: [boolean, boolean]) => ({
    id: "d1", canExport,
    widgets: [
      { id: "w1", ok: true, report: { id: "r1", title: "وام‌ها", visual: {} }, output: output(canExport && dataExport[0]) },
      { id: "w2", ok: true, report: { id: "r2", title: "حقوق", visual: {} }, output: output(canExport && dataExport[1]) },
      { id: "w3", ok: true, report: { id: "r2", title: "حقوق", visual: {} }, output: output(canExport && dataExport[1]) },
    ],
  });
  const routes = [{ path: "/dashboards/:id", element: theme(<DashboardPage />) }];
  const card = (root: HTMLElement, title: string) =>
    [...root.querySelectorAll<HTMLElement>(".rpt-widget")].find((c) => c.querySelector(".ant-card-head-title")?.textContent === title)!;
  const imageButton = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('button[aria-label="تصویر نمودار"]');
  const has = (root: HTMLElement, text: string) => [...root.querySelectorAll("button")].some((b) => b.textContent?.trim() === text);

  it("offer print, Excel and a widget's image by the Excel file's rule, each logged by the server first", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => run(true, [true, false]),
      "POST /dashboards/d1/printed": (body) => { order.push(`log ${body.format}${body.widgetId ? ` ${body.widgetId}` : ""}`); return { ok: true }; },
    });
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".fake-chart") && has(page.div, "اکسل"), "the dashboard");
    expect(has(page.div, "چاپ / PDF")).toBe(true);
    // «وام‌ها» may leave the screen; «حقوق» (its data without the right) is neither offered as an image nor printed
    expect(imageButton(card(page.div, "وام‌ها"))).not.toBeNull();
    expect(imageButton(card(page.div, "حقوق"))).toBeNull();
    expect(card(page.div, "حقوق").classList.contains("rpt-no-export")).toBe(true);
    expect(page.div.querySelectorAll(".rpt-widget.rpt-no-export").length).toBe(2); // and its KPI tiles
    expect([...page.div.querySelectorAll(".rpt-print-refused")].map((n) => n.textContent)).toEqual([`«حقوق»: ${NOT_PRINTED}`, `«حقوق»: ${NOT_PRINTED}`]);

    await click(imageButton(card(page.div, "وام‌ها"))!);
    await waitFor(() => order.includes("save وام‌ها.png"), "the image");
    await click(button(page.div, "چاپ / PDF"));
    await waitFor(() => order.includes("print"), "the print");
    expect(order).toEqual(["log png w1", "save وام‌ها.png", "log print", "print"]);
    expect(printed(calls, "/dashboards/d1/printed").map((c) => c.body)).toEqual([{ format: "png", widgetId: "w1" }, { format: "print" }]);
    await page.unmount();
  });

  it("without «خروجی و چاپ» on the dashboard offer nothing, and its print is a notice only", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => run(false, [true, true]),
    });
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".fake-chart"), "the dashboard");
    expect(has(page.div, "چاپ / PDF")).toBe(false);
    expect(has(page.div, "اکسل")).toBe(false);
    expect(imageButton(card(page.div, "وام‌ها"))).toBeNull();
    expect(page.div.querySelector(".rpt-no-export .ant-row")).not.toBeNull();
    expect(page.div.textContent).toContain("این داشبورد بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.");
    await act(async () => { window.dispatchEvent(new Event("beforeprint")); });
    expect(printed(calls, "/dashboards/d1/printed")).toEqual([]);
    await page.unmount();
  });
});
