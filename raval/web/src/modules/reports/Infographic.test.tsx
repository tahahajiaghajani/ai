// An infographic's numbers on the dashboard page: each is its report's, as the viewer's run gave it (never typed), on a
// fixed page that prints and makes its image at that size; the editor picks what a number reads from the report's own
// result, shows it before it is added and refuses a sentence that types a number.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { QueryResult, ReportOutput } from "./api";
import { DashboardPage } from "./Dashboards";

/** The parts of the page each image was made of, and how. */
const made = vi.hoisted(() => [] as { node: HTMLElement; options: any }[]);

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: () => React.createElement("div", { className: "fake-chart" }) };
});
// jsdom draws nothing: the image is made of the part of the page it is given (charts/snapshot.test.ts draws one)
vi.mock("./charts/snapshot", () => ({
  snapshotPng: async (node: HTMLElement, options: any) => {
    made.push({ node, options });
    return new Blob(["png"], { type: "image/png" });
  },
}));

/** A count of loans by branch, as a viewer's run of the report returns it (without Isfahan for one who cannot see it). */
const byBranch = (isfahan = true): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "وام",
  columns: [
    { key: "d0", label: "شعبه", role: "dimension", type: "text", field: "branch", masked: false },
    { key: "m0", label: "تعداد وام", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
  ],
  rows: [
    { d0: "tehran", d0Label: "تهران", m0: 120 },
    ...(isfahan ? [{ d0: "isfahan", d0Label: "اصفهان", m0: 80 }] : []),
    { d0: "karaj", d0Label: "کرج", m0: 90 },
  ],
  totals: { m0: isfahan ? 290 : 210 },
  period: { from: "2026-03-20T20:30:00Z", to: "2027-03-20T20:30:00Z", label: "سال جاری (۱۴۰۵)" },
  truncated: false, cached: false, elapsedMs: 3, warnings: [],
});

const output = (result: QueryResult, canExport = true): ReportOutput => ({
  spec: { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] },
  understood: "تعداد وام به تفکیک شعبه",
  result,
  chart: { type: "bar", reason: "", alternatives: [], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  extra: { id: "r1", title: "وام‌ها به تفکیک شعبه", visual: {} },
  canExport,
});

const LAYOUT = [
  { id: "s1", type: "stat", reportId: "r1", span: 8, row: "تهران", icon: "bank" },
  { id: "p1", type: "pictogram", reportId: "r1", span: 8, row: "تهران", icon: "user", icons: 10, title: "سهم تهران" },
  { id: "c1", type: "compare", reportId: "r1", span: 8, row: "تهران", other: "اصفهان" },
  { id: "t1", type: "callout", reportId: "r1", span: 24, text: "{value:تهران} وام در تهران و {value:اصفهان} در اصفهان؛ {share:تهران} از کل {total}" },
];

const infographic = (settings: object = { canvas: "a4-landscape", theme: "green" }, layout: object[] = LAYOUT) => ({
  id: "d1", workspaceId: "w1", securableId: "s1", title: "اینفوگرافیک وام", kind: "infographic", layout,
  filters: [{ type: "time", value: { preset: "this_year" } }], settings, updatedAt: "2026-11-20T08:00:00Z", reports: [],
  permissions: ["view_reports", "manage_reports"],
});

const runOf = (result: QueryResult, canExport = true) => () => ({
  id: "d1", canExport, widgets: LAYOUT.map((w) => ({ id: w.id, ok: true, report: { id: "r1", title: "وام‌ها به تفکیک شعبه", visual: {} }, output: output(result, canExport) })),
});

const routes = [{
  path: "/dashboards/:id",
  element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><DashboardPage /></ConfigProvider>,
}];

const text = (el: Element | null | undefined) => el?.textContent?.replace(/\s+/g, " ").trim() ?? "";

beforeEach(() => {
  made.length = 0;
  Object.assign(URL, { createObjectURL: () => "blob:infographic", revokeObjectURL: () => {} });
  vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
  vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
  document.head.querySelectorAll("style[data-rpt-canvas]").forEach((s) => s.remove());
});

describe("an infographic's numbers", () => {
  it("are their report's, as the viewer's run gave them", async () => {
    fakeApi({ "GET /dashboards/d1": () => infographic(), "POST /dashboards/d1/run": runOf(byBranch()) });
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".rpt-callout b"), "the widgets");

    // a big number with its icon: the group's count, labelled by the measure and the group
    const stat = page.div.querySelector(".rpt-stat")!;
    expect(text(stat.querySelector(".rpt-stat-value"))).toBe("۱۲۰");
    expect(text(stat.querySelector(".rpt-stat-label"))).toBe("تعداد وام · تهران");
    expect(stat.querySelector(".anticon-bank")).toBeTruthy();
    // a pictogram: Tehran's share of the total (120 of 290) in ten icons
    const icons = page.div.querySelectorAll(".rpt-pictogram-icons .anticon");
    expect(icons.length).toBe(10);
    expect(page.div.querySelectorAll(".rpt-pictogram-icons .on").length).toBe(4);
    expect(text(page.div.querySelector(".rpt-pictogram-caption"))).toBe("۴ از هر ۱۰ تعداد وام · تهران (۴۱٫۴٪)");
    expect(text(page.div.querySelector(".rpt-pictogram .rpt-figure-title"))).toBe("سهم تهران");
    // a pair: Tehran against Isfahan
    expect([...page.div.querySelectorAll(".rpt-compare-value")].map(text)).toEqual(["۱۲۰", "۸۰"]);
    expect([...page.div.querySelectorAll(".rpt-compare-label")].map(text)).toEqual(["تهران", "اصفهان"]);
    expect(text(page.div.querySelector(".rpt-compare-sentence"))).toBe("تهران ۵۰٪ بیشتر از اصفهان");
    // a sentence whose numbers are the result's, each set apart
    const callout = page.div.querySelector(".rpt-callout p")!;
    expect(text(callout)).toBe("۱۲۰ وام در تهران و ۸۰ در اصفهان؛ ۴۱٫۴٪ از کل ۲۹۰");
    expect([...callout.querySelectorAll("b")].map(text)).toEqual(["۱۲۰", "۸۰", "۴۱٫۴٪", "۲۹۰"]);
    await page.unmount();
  });

  it("have no number where the viewer's result has none", async () => {
    // the viewer may not see Isfahan's loans: their run has no Isfahan, and nothing stands in for its number
    fakeApi({ "GET /dashboards/d1": () => infographic(), "POST /dashboards/d1/run": runOf(byBranch(false)) });
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".rpt-callout b"), "the widgets");
    expect(text(page.div.querySelector(".rpt-callout p"))).toBe("۱۲۰ وام در تهران و — در اصفهان؛ ۵۷٫۱٪ از کل ۲۱۰");
    expect([...page.div.querySelectorAll(".rpt-compare-value")].map(text)).toEqual(["۱۲۰", "—"]);
    expect(page.div.querySelector(".rpt-compare-sentence")).toBeNull();
    await page.unmount();
  });

  it("lie on a page of fixed size, which is what is printed and what its image is", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => infographic(),
      "POST /dashboards/d1/run": runOf(byBranch()),
      "POST /dashboards/d1/printed": () => ({ ok: true }),
    });
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".rpt-callout b") && [...page.div.querySelectorAll("button")].some((b) => text(b) === "تصویر"), "the widgets");
    // A4 landscape: 297 × 210 mm, 1123 × 794 CSS pixels, printed on a page of that size without margins
    const canvas = page.div.querySelector<HTMLElement>(".rpt-canvas")!;
    expect([canvas.style.width, canvas.style.height]).toEqual(["1123px", "794px"]);
    expect(canvas.classList.contains("theme-green")).toBe(true);
    expect(document.head.querySelector("style[data-rpt-canvas]")?.textContent).toBe("@media print { @page { size: 297mm 210mm; margin: 0; } }");

    // its image is that page, at print sharpness, once the server has allowed and logged it
    await click(button(page.div, "تصویر"));
    await waitFor(() => made.length === 1, "the image");
    expect(made[0].node).toBe(canvas);
    expect(made[0].options).toEqual({ padding: 0, scale: 3 });
    expect(calls.filter((c) => c.method === "POST" && c.path === "/dashboards/d1/printed").map((c) => c.body)).toEqual([{ format: "png" }]);
    anchorClick.mockRestore();
    await page.unmount();
    // the page size goes with the page
    expect(document.head.querySelector("style[data-rpt-canvas]")).toBeNull();
  });

  it("without a canvas stretch with the screen, and the whole dashboard is the image", async () => {
    fakeApi({
      "GET /dashboards/d1": () => infographic({ theme: "blue" }),
      "POST /dashboards/d1/run": runOf(byBranch()),
      "POST /dashboards/d1/printed": () => ({ ok: true }),
    });
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => !!page.div.querySelector(".rpt-callout b") && [...page.div.querySelectorAll("button")].some((b) => text(b) === "تصویر"), "the widgets");
    expect(page.div.querySelector(".rpt-canvas")).toBeNull();
    expect(document.head.querySelector("style[data-rpt-canvas]")).toBeNull();
    await click(button(page.div, "تصویر"));
    await waitFor(() => made.length === 1, "the image");
    expect(made[0].node.contains(page.div.querySelector(".rpt-infographic"))).toBe(true);
    expect(made[0].options).toBeUndefined();
    await page.unmount();
  });
});

describe("the editor of an infographic's numbers", () => {
  /** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that title. */
  async function pick(select: Element, title: string) {
    await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
    const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === title || text(o) === title);
    await waitFor(() => !!option(), `the option «${title}»`);
    await click(option()!);
  }
  const item = (root: ParentNode, label: string) =>
    [...root.querySelectorAll(".ant-form-item")].find((i) => text(i.querySelector("label")) === label) as HTMLElement | undefined;
  const dialog = () => document.querySelector<HTMLElement>(".ant-modal .ant-form");

  it("reads the report's result, refuses a typed number and shows the widget before it is saved", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => infographic({ theme: "blue" }, []),
      "POST /dashboards/d1/run": () => ({ id: "d1", canExport: true, widgets: [] }),
      "GET /reports": () => [{ id: "r1", title: "وام‌ها به تفکیک شعبه", securableId: "x1", source: "manual", updatedAt: "2026-11-20T08:00:00Z", permissions: [] }],
      "POST /reports/r1/run": () => output(byBranch()),
      "PUT /dashboards/d1": () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?edit=1");
    await waitFor(() => page.div.textContent!.includes("افزودن بخش"), "the editor");

    // a page of fixed size for the infographic
    const canvasSelect = page.div.querySelector('[aria-label="اندازهٔ صفحه"]')!.closest(".ant-select")!;
    expect(text(canvasSelect)).toBe("اندازهٔ آزاد");
    await pick(canvasSelect, "A4 ایستاده");
    await waitFor(() => text(canvasSelect) === "A4 ایستاده", "the canvas chosen");

    await click(button(page.div, "افزودن بخش"));
    await waitFor(() => !!dialog(), "the dialog");
    await pick(item(dialog()!, "نوع")!.querySelector(".ant-select")!, "متن با عدد");
    await waitFor(() => !!item(dialog()!, "متن"), "the callout's fields");
    await pick(item(dialog()!, "گزارش")!.querySelector(".ant-select")!, "وام‌ها به تفکیک شعبه");
    // the report is run as the editor sees it, for the dashboard's period, drawn as numbers
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/reports/r1/run"), "the report's run");
    expect(calls.find((c) => c.path === "/reports/r1/run")!.body).toEqual({ timeRange: { preset: "this_year" }, chart: "kpi" });

    // a number typed in is refused, with the reason
    const textarea = item(dialog()!, "متن")!.querySelector("textarea")!;
    await act(async () => typeInto(textarea, "۲۰۰ وام در تهران"));
    await waitFor(() => item(dialog()!, "متن")!.textContent!.includes("نه تایپ‌شده"), "the refusal");
    expect(text(item(dialog()!, "متن")!.querySelector(".ant-form-item-explain"))).toBe("عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: به‌جای «۲۰۰» جای‌نگهداری مانند {value} بگذارید.");
    await click(button(dialog()!, "افزودن"));
    expect(dialog()).toBeTruthy(); // not added

    // the placeholders fill from the report's result, shown before it is added
    await act(async () => typeInto(textarea, "{value:تهران} وام در تهران از "));
    await click([...dialog()!.querySelectorAll("button")].find((b) => b.textContent!.includes("{total}"))!);
    await waitFor(() => text(document.querySelector(".rpt-figure-preview .rpt-callout p")) === "۱۲۰ وام در تهران از ۲۹۰", "the preview");
    await click(button(dialog()!, "افزودن"));
    await waitFor(() => !dialog(), "the dialog closing");
    // on the draft at once, with the same numbers
    await waitFor(() => text(page.div.querySelector(".rpt-canvas .rpt-callout p")) === "۱۲۰ وام در تهران از ۲۹۰", "the widget on the page");

    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const body = calls.find((c) => c.method === "PUT")!.body;
    expect(body.settings).toEqual({ theme: "blue", canvas: "a4-portrait" });
    expect(body.layout).toHaveLength(1);
    expect(body.layout[0]).toMatchObject({ type: "callout", reportId: "r1", text: "{value:تهران} وام در تهران از {total}", row: null, measure: null, span: 12 });
    await page.unmount();
  });

  it("refuses a number typed in a stat's label or the page's subtitle, but a year", async () => {
    fakeApi({
      "GET /dashboards/d1": () => infographic({ theme: "blue" }, []),
      "POST /dashboards/d1/run": () => ({ id: "d1", canExport: true, widgets: [] }),
      "GET /reports": () => [{ id: "r1", title: "وام‌ها به تفکیک شعبه", securableId: "x1", source: "manual", updatedAt: "2026-11-20T08:00:00Z", permissions: [] }],
      "POST /reports/r1/run": () => output(byBranch()),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?edit=1");
    await waitFor(() => page.div.textContent!.includes("افزودن بخش"), "the editor");
    await click(button(page.div, "افزودن بخش"));
    await waitFor(() => !!dialog(), "the dialog");
    await pick(item(dialog()!, "نوع")!.querySelector(".ant-select")!, "عدد با نماد");
    await pick(item(dialog()!, "گزارش")!.querySelector(".ant-select")!, "وام‌ها به تفکیک شعبه");
    const label = item(dialog()!, "برچسب (اختیاری)")!.querySelector("input")!;
    await act(async () => typeInto(label, "رضایت ۹۹٪"));
    await waitFor(() => item(dialog()!, "برچسب (اختیاری)")!.textContent!.includes("نه تایپ‌شده"), "the refusal");
    expect(text(item(dialog()!, "برچسب (اختیاری)")!.querySelector(".ant-form-item-explain")))
      .toBe("عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: «۹۹٪» را از برچسب بردارید (سالی مانند ۱۴۰۵ می‌ماند)؛ عدد گزارش را با «متن با عدد» بیاورید.");
    await click(button(dialog()!, "افزودن"));
    expect(dialog()).toBeTruthy(); // not added
    // a year is no claim of the data
    await act(async () => typeInto(label, "وام‌های ۱۴۰۵"));
    await click(button(dialog()!, "افزودن"));
    await waitFor(() => !dialog(), "the dialog closing");

    // the page's own head: shown at once, before the server refuses it
    const subtitle = page.div.querySelector<HTMLInputElement>('input[placeholder="زیرعنوان اینفوگرافیک"]')!;
    await act(async () => typeInto(subtitle, "رضایت ۹۸٪"));
    await waitFor(() => text(page.div.querySelector(".ant-alert-error")).includes("«۹۸٪» را از زیرعنوان بردارید"), "the page's refusal");
    await act(async () => typeInto(subtitle, "سال ۱۴۰۵"));
    await waitFor(() => !page.div.querySelector(".ant-alert-error"), "no refusal");
    await page.unmount();
  });

  it("changes a stat's group and icon in place", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => infographic({}, [LAYOUT[0]]),
      "POST /dashboards/d1/run": runOf(byBranch()),
      "GET /reports": () => [{ id: "r1", title: "وام‌ها به تفکیک شعبه", securableId: "x1", source: "manual", updatedAt: "2026-11-20T08:00:00Z", permissions: [] }],
      "POST /reports/r1/run": () => output(byBranch()),
      "PUT /dashboards/d1": () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?edit=1");
    await waitFor(() => text(page.div.querySelector(".rpt-stat-value")) === "۱۲۰", "the stat");
    await click(page.div.querySelector<HTMLElement>('button[aria-label="ویرایش بخش"]')!);
    await waitFor(() => !!dialog() && !!item(dialog()!, "گروه"), "the dialog");
    // the group is typed (a group the editor's result has not may still be one the viewers' have)
    const group = item(dialog()!, "گروه")!.querySelector("input")!;
    expect(group.value).toBe("تهران");
    await act(async () => typeInto(group, "كرج"));
    await pick(item(dialog()!, "نماد")!.querySelector(".ant-select")!, "خودرو");
    await waitFor(() => text(document.querySelector(".rpt-figure-preview .rpt-stat-value")) === "۹۰", "the preview");
    await click(button(dialog()!, "ثبت"));
    await waitFor(() => !dialog(), "the dialog closing");
    await waitFor(() => text(page.div.querySelector(".rpt-stat-label")) === "تعداد وام · کرج", "the stat changed");
    expect(page.div.querySelector(".rpt-stat .anticon-car")).toBeTruthy();
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body.layout).toEqual([
      { id: "s1", type: "stat", reportId: "r1", span: 8, title: null, height: null, text: null, chart: null, measure: null, row: "كرج", other: null, icon: "car", icons: null },
    ]);
    await page.unmount();
  });
});
