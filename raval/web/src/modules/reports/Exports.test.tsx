// Prints, PDFs, images and Excel files of reports and dashboards follow «خروجی و چاپ», as the Excel file does: offered only
// with it, allowed and audited by the server before the browser makes them, and without it a print shows a notice only.
// An image is of a whole report card, a widget's card (chart, table or pivot) or the whole dashboard.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { ReportOutput } from "./api";
import { DashboardPage } from "./Dashboards";
import { NOT_PRINTED, ReportView } from "./ReportView";

/** What happened, in order: the server's logs, the prints, the images made and the files saved. */
const order = vi.hoisted(() => [] as string[]);
/** The parts of the page each image was made of. */
const made = vi.hoisted(() => [] as HTMLElement[]);

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: () => React.createElement("div", { className: "fake-chart" }) };
});
// jsdom draws nothing: the image is made of the part of the page it is given (charts/snapshot.test.ts draws one)
vi.mock("./charts/snapshot", () => ({
  snapshotPng: async (node: HTMLElement) => {
    made.push(node);
    order.push("make");
    return new Blob(["png"], { type: "image/png" });
  },
}));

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

beforeEach(() => {
  order.length = 0;
  made.length = 0;
  Object.assign(URL, { createObjectURL: () => "blob:report", revokeObjectURL: () => {} });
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
    const page = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="وام‌ها" reportId="r1" />) }], "/");
    await waitFor(() => !!page.div.querySelector(".rpt-chart-card"), "the report");
    expect(page.div.querySelector(".rpt-chart-card")!.classList.contains("rpt-no-export")).toBe(false);
    expect(page.div.querySelector(".rpt-print-refused")).toBeNull();
    // controls are left out of the print and the image: the narrative's rewrite, the data table while it is closed
    expect(button(page.div, "متن روان‌تر").classList.contains("no-print")).toBe(true);
    const table = () => page.div.querySelector(".rpt-chart-card .ant-collapse")!;
    expect(table().classList.contains("no-print")).toBe(true);
    await click(page.div.querySelector<HTMLElement>(".rpt-chart-card .ant-collapse-header")!);
    await waitFor(() => !table().classList.contains("no-print"), "the open table");

    await exportItem(page.div, "چاپ / PDF");
    await waitFor(() => order.includes("print"), "the print");
    // logged before it printed, and once: the print the page started is not logged again by its «beforeprint»
    expect(order).toEqual(["log print", "print"]);
    expect(printed(calls, "/reports/r1/printed").map((c) => c.body)).toEqual([{ format: "print" }]);

    // the image: of the whole card (its chart, tiles or table with its title and narrative), made once it was logged
    await exportItem(page.div, "تصویر (PNG)");
    await waitFor(() => order.includes("save وام‌ها.png"), "the image");
    expect(order.slice(2)).toEqual(["log png", "make", "save وام‌ها.png"]);
    expect(made).toEqual([page.div.querySelector(".rpt-chart-card")]);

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
    await exportItem(page.div, "تصویر (PNG)");
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 2, "the second refusal");
    expect(order).toEqual([]);
    expect(made).toEqual([]);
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
      { id: "w4", type: "report", reportId: "r1", span: 12, title: "جدول وام‌ها", chart: "table" },
    ],
    filters: [], settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports"],
  });
  const run = (canExport: boolean, dataExport: [boolean, boolean]) => ({
    id: "d1", canExport,
    widgets: [
      { id: "w1", ok: true, report: { id: "r1", title: "وام‌ها", visual: {} }, output: output(canExport && dataExport[0]) },
      { id: "w2", ok: true, report: { id: "r2", title: "حقوق", visual: {} }, output: output(canExport && dataExport[1]) },
      { id: "w3", ok: true, report: { id: "r2", title: "حقوق", visual: {} }, output: output(canExport && dataExport[1]) },
      { id: "w4", ok: true, report: { id: "r1", title: "وام‌ها", visual: {} }, output: output(canExport && dataExport[0]) },
    ],
  });
  const routes = [{ path: "/dashboards/:id", element: theme(<DashboardPage />) }];
  const card = (root: HTMLElement, title: string) =>
    [...root.querySelectorAll<HTMLElement>(".rpt-widget")].find((c) => c.querySelector(".ant-card-head-title")?.textContent === title)!;
  const imageButton = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('button[aria-label="تصویر این بخش"]');
  const has = (root: HTMLElement, text: string) => [...root.querySelectorAll("button")].some((b) => b.textContent?.trim() === text);

  it("offer print, Excel, an image of the dashboard and of a widget by the Excel file's rule, each logged by the server first", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => run(true, [true, false]),
      "POST /dashboards/d1/printed": (body) => { order.push(`log ${body.format}${body.widgetId ? ` ${body.widgetId}` : ""}`); return { ok: true }; },
    });
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".fake-chart") && has(page.div, "اکسل"), "the dashboard");
    expect(has(page.div, "چاپ / PDF")).toBe(true);
    // «وام‌ها» may leave the screen, as a chart or a table; «حقوق» (its data without the right) is neither offered as an
    // image nor printed
    expect(imageButton(card(page.div, "وام‌ها"))).not.toBeNull();
    expect(imageButton(card(page.div, "جدول وام‌ها"))).not.toBeNull();
    expect(imageButton(card(page.div, "حقوق"))).toBeNull();
    expect(card(page.div, "حقوق").classList.contains("rpt-no-export")).toBe(true);
    expect(page.div.querySelectorAll(".rpt-widget.rpt-no-export").length).toBe(2); // and its KPI tiles
    expect([...page.div.querySelectorAll(".rpt-print-refused")].map((n) => n.textContent)).toEqual([`«حقوق»: ${NOT_PRINTED}`, `«حقوق»: ${NOT_PRINTED}`]);

    await click(imageButton(card(page.div, "جدول وام‌ها"))!);
    await waitFor(() => order.includes("save جدول وام‌ها.png"), "the widget's image");
    expect(made).toEqual([card(page.div, "جدول وام‌ها")]);
    // the whole dashboard: with its title for the print and the image, every widget, the notices in place of «حقوق»
    await click(button(page.div, "تصویر"));
    await waitFor(() => order.includes("save داشبورد تسهیلات.png"), "the dashboard's image");
    expect(made[1].querySelector(".rpt-print-title h2")?.textContent).toBe("داشبورد تسهیلات");
    expect(made[1].querySelectorAll(".rpt-widget")).toHaveLength(4);
    expect(made[1].querySelectorAll(".rpt-print-refused")).toHaveLength(2);
    await click(button(page.div, "چاپ / PDF"));
    await waitFor(() => order.includes("print"), "the print");
    expect(order).toEqual([
      "log png w4", "make", "save جدول وام‌ها.png", "log png", "make", "save داشبورد تسهیلات.png", "log print", "print",
    ]);
    expect(printed(calls, "/dashboards/d1/printed").map((c) => c.body)).toEqual([{ format: "png", widgetId: "w4" }, { format: "png" }, { format: "print" }]);
    await page.unmount();
  });

  it("a refused image of the dashboard is a message, and nothing is made", async () => {
    fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => run(true, [true, true]),
    });
    const refused = refusing("POST /dashboards/d1/printed");
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".fake-chart") && has(page.div, "تصویر"), "the dashboard");
    await click(button(page.div, "تصویر"));
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 1, "the refusal");
    expect(refused).toEqual([{ format: "png" }]);
    expect(made).toEqual([]);
    expect(order).toEqual([]);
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
    expect(has(page.div, "تصویر")).toBe(false);
    expect(imageButton(card(page.div, "وام‌ها"))).toBeNull();
    expect(page.div.querySelector(".rpt-no-export .ant-row")).not.toBeNull();
    expect(page.div.textContent).toContain("این داشبورد بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.");
    await act(async () => { window.dispatchEvent(new Event("beforeprint")); });
    expect(printed(calls, "/dashboards/d1/printed")).toEqual([]);
    await page.unmount();
  });
});
