// Prints, PDFs, images and Excel files of reports and dashboards follow «خروجی و چاپ», as the Excel file does: offered only
// with it, allowed and audited by the server before the browser makes them, and without it a print shows a notice only.
// An image is of a whole report card, a widget's card (chart, table or pivot) or the whole dashboard. A PDF is made by the
// server, as the screen draws the report (or with the dashboard's chosen period and unit); a scheduled delivery sends an
// Excel file or a PDF.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { ReportOutput } from "./api";
import { DashboardPage } from "./Dashboards";
import { SchedulesDrawer } from "./ReportPage";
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

    await exportItem(page.div, "چاپ");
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
    await exportItem(page.div, "چاپ");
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

/** The files the page downloads from paths ending in /pdf (their method, path, query and body), answered with a PDF named `name`. */
function pdfFiles(name: string, refuse = false) {
  const files: { method: string; path: string; query: string; body?: any }[] = [];
  const inner = globalThis.fetch;
  vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    if (!url.pathname.endsWith("/pdf")) return inner(input, init);
    files.push({
      method: init?.method ?? "GET", path: url.pathname.replace(/^\/api/, ""), query: url.search,
      body: typeof init?.body === "string" ? JSON.parse(init.body) : undefined,
    });
    if (refuse) {
      const body = { status: 403, code: "forbidden", title: "دسترسی «خروجی و چاپ» برای این داده‌ها لازم است." };
      return { ok: false, status: 403, json: async () => body, text: async () => JSON.stringify(body) };
    }
    return {
      ok: true, status: 200, blob: async () => new Blob(["%PDF-1.7"], { type: "application/pdf" }),
      headers: new Headers({ "Content-Disposition": `attachment; filename*=UTF-8''${encodeURIComponent(name)}` }),
    };
  });
  return files;
}

describe("a report's PDF", () => {
  it("is made by the server as the screen draws it: the saved report's, or the question's", async () => {
    fakeApi({});
    const files = pdfFiles("وام‌ها.pdf");
    const saved = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="وام‌ها" reportId="r1" />) }], "/");
    await waitFor(() => !!saved.div.querySelector(".rpt-chart-card"), "the report");
    await exportItem(saved.div, "PDF");
    await waitFor(() => files.length === 1, "the saved report's PDF");
    expect(files[0]).toEqual({ method: "GET", path: "/reports/r1/pdf", query: "?chart=bar", body: undefined });
    // saved under the server's name; the browser prints nothing and logs nothing (the server audits the file it makes)
    expect(order).toEqual(["save وام‌ها.pdf"]);
    await saved.unmount();

    const asked = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="پرسش من" />) }], "/");
    await waitFor(() => !!asked.div.querySelector(".rpt-chart-card"), "the question");
    await exportItem(asked.div, "PDF");
    await waitFor(() => files.length === 2, "the question's PDF");
    expect(files[1]).toEqual({ method: "POST", path: "/reports/pdf", query: "", body: { spec: { ...output(true).spec, chart: "bar" }, title: "پرسش من" } });
    await asked.unmount();
  });

  it("is drawn in the colours on the screen, saved or not: the visual's colours go with the saved report's and the question's", async () => {
    fakeApi({});
    const files = pdfFiles("وام‌ها.pdf");
    const visual = { type: "bar", colors: { m0: "error" }, categoryColors: { "تهران": "success" }, goals: { m0: { target: 5 } } };
    const saved = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="وام‌ها" reportId="r1" visual={visual} />) }], "/");
    await waitFor(() => !!saved.div.querySelector(".rpt-chart-card"), "the report");
    await exportItem(saved.div, "PDF");
    await waitFor(() => files.length === 1, "the saved report's PDF");
    const colors = { colors: { m0: "error" }, categoryColors: { "تهران": "success" } };
    expect(files[0]).toEqual({ method: "POST", path: "/reports/r1/pdf", query: "", body: { chart: "bar", visual: colors } });
    await saved.unmount();

    const asked = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="پرسش من" visual={visual} />) }], "/");
    await waitFor(() => !!asked.div.querySelector(".rpt-chart-card"), "the question");
    await exportItem(asked.div, "PDF");
    await waitFor(() => files.length === 2, "the question's PDF");
    expect(files[1]).toEqual({ method: "POST", path: "/reports/pdf", query: "", body: { spec: { ...output(true).spec, chart: "bar" }, title: "پرسش من", visual: colors } });
    await asked.unmount();
  });

  it("refused, is a message and nothing is saved", async () => {
    fakeApi({});
    const files = pdfFiles("وام‌ها.pdf", true);
    const page = await renderRoutes([{ path: "/", element: theme(<ReportView output={output(true)} title="وام‌ها" reportId="r1" />) }], "/");
    await waitFor(() => !!page.div.querySelector(".rpt-chart-card"), "the report");
    await exportItem(page.div, "PDF");
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 1, "the refusal");
    expect(vi.mocked(message.error).mock.calls[0][0]).toBe("دسترسی «خروجی و چاپ» برای این داده‌ها لازم است.");
    expect(files).toHaveLength(1);
    expect(order).toEqual([]);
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
    expect(has(page.div, "چاپ")).toBe(true);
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
    await click(button(page.div, "چاپ"));
    await waitFor(() => order.includes("print"), "the print");
    expect(order).toEqual([
      "log png w4", "make", "save جدول وام‌ها.png", "log png", "make", "save داشبورد تسهیلات.png", "log print", "print",
    ]);
    expect(printed(calls, "/dashboards/d1/printed").map((c) => c.body)).toEqual([{ format: "png", widgetId: "w4" }, { format: "png" }, { format: "print" }]);
    await page.unmount();
  });

  it("its PDF is made by the server for the period and unit the viewer sees", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => run(true, [true, false]),
    });
    const files = pdfFiles("داشبورد تسهیلات.pdf");
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".fake-chart") && has(page.div, "PDF"), "the dashboard");
    await click(button(page.div, "PDF"));
    await waitFor(() => files.length === 1, "the PDF");
    const runs = calls.filter((c) => c.method === "POST" && c.path === "/dashboards/d1/run");
    expect(files[0]).toEqual({ method: "POST", path: "/dashboards/d1/pdf", query: "", body: runs.at(-1)!.body });
    expect(order).toEqual(["save داشبورد تسهیلات.pdf"]);
    expect(printed(calls, "/dashboards/d1/printed")).toEqual([]);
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
    expect(has(page.div, "چاپ")).toBe(false);
    expect(has(page.div, "PDF")).toBe(false);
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

describe("a scheduled delivery's file", () => {
  /** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
  async function pick(select: Element, label: string) {
    await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
    const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
    await waitFor(() => !!option(), `the option «${label}»`);
    await click(option()!);
  }
  const formatSelect = () => [...document.querySelectorAll(".ant-form-item")]
    .find((item) => item.querySelector("label")?.textContent === "فایل ارسالی")!.querySelector(".ant-select")!;

  it("is an Excel file or a PDF, as the schedule chose", async () => {
    const schedule = {
      id: "s1", reportId: "r1", schedule: { every: "day", at: "07:30" }, recipients: [{ type: "user", id: "u1", name: "خواننده تهران" }],
      enabled: true, format: "pdf", when: "هر روز ساعت ۰۷:۳۰",
    };
    const calls = fakeApi({
      "GET /reports/r1/schedules": () => [schedule],
      "PUT /reports/schedules/s1": () => ({ ok: true }),
      "GET /directory/search": () => [],
    });
    const page = await renderRoutes([{ path: "/", element: theme(<SchedulesDrawer open onClose={() => {}} reportId="r1" />) }], "/");
    await waitFor(() => document.body.textContent!.includes("هر روز ساعت ۰۷:۳۰ · PDF · خواننده تهران"), "the schedule");
    await click(document.querySelector<HTMLElement>(".ant-list-item-action button")!);
    await waitFor(() => !!document.querySelector(".ant-drawer form"), "the form");
    expect(formatSelect().textContent).toBe("PDF");
    await pick(formatSelect(), "اکسل");
    await click(button(document.body, "ذخیره"));
    const put = () => calls.find((c) => c.method === "PUT" && c.path === "/reports/schedules/s1");
    await waitFor(() => !!put(), "the saved schedule");
    expect(put()!.body).toMatchObject({ format: "xlsx", schedule: { every: "day", at: "07:30" }, recipients: [{ type: "user", id: "u1" }] });

    // a new schedule sends an Excel file unless PDF is chosen
    await waitFor(() => !!document.querySelector(".ant-list"), "the list");
    await click(button(document.body, "زمان‌بندی تازه"));
    await waitFor(() => !!document.querySelector(".ant-drawer form"), "the new form");
    expect(formatSelect().textContent).toBe("اکسل");
    await page.unmount();
  });
});
