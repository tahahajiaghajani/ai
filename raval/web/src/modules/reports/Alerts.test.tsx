// «هشدار داده» of a report: anyone who opens it sets an alert for themself (no recipients picker without «مدیریت گزارش»), a
// change or a percentage is typed in percent and sent as its ratio, a change needs the report's period, and the list says
// each alert's condition and what its last check found. Run: npx vitest run src/modules/reports
import { readFileSync } from "node:fs";
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { AlertOp, ReportAlert, ReportOutput, ResultColumn } from "./api";
import { alertInput, byCategories, describeAlert, hasPeriod } from "./Alerts";
import { ReportPage } from "./ReportPage";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: () => React.createElement("div", { className: "fake-chart" }) };
});

/** How a condition reads, the same in the alert the server sends (tests/Reports/ReportAlertTests.cs reads this file too). */
interface AlertCases {
  measures: Record<string, { key: string; label: string; agg: string; format: string; unit?: string }>;
  describe: { measure: string; op: AlertOp; value: number; on?: "total" | "any"; compare?: string; text: string }[];
}
const CASES = "server/tests/Raval.Tests/Reports/alert-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as AlertCases;

const count: ResultColumn = { key: "m0", label: "تعداد درخواست", role: "measure", type: "number", agg: "count", format: "integer", masked: false };
const share: ResultColumn = { key: "m1", label: "درصد تأیید", role: "measure", type: "number", agg: "avg", format: "percent", masked: false };

const output = (timeRange: object | null, canExport = false): ReportOutput => ({
  spec: { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }, { agg: "avg", field: "approved" }], timeRange },
  understood: "تعداد درخواست به تفکیک شعبه",
  result: {
    dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
    columns: [{ key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false }, count, share],
    rows: [{ d0: "thr", d0Label: "تهران", m0: 23, m1: 0.9 }], totals: { m0: 23, m1: 0.9 },
    truncated: false, cached: false, elapsedMs: 2, warnings: [],
  },
  chart: { type: "table", reason: "جدول", alternatives: [], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport,
});

const alert: ReportAlert = {
  id: "a1", reportId: "r1", title: null, condition: { measure: "m0", op: "gt", value: 20, on: "total" }, recipients: [{ type: "user", id: "u1", name: "خواننده" }],
  everyMinutes: 60, cooldownMinutes: 1440, enabled: true, lastStatus: "fired", lastValue: 23, lastCheckedAt: "2026-12-01T08:00:00Z", firing: true,
  mine: true, every: "هر ساعت", createdBy: "u1", createdByName: "خواننده",
};

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;

/** The report page of someone with these rights on a report with that period (its data theirs to take away or not, compared
 * with another period or not); the alerts they have; returns the calls. */
async function open(permissions: string[], timeRange: object | null, alerts: ReportAlert[] = [], canExport = false, compare: string | null = null) {
  const calls = fakeApi({
    "GET /reports/r1": () => ({
      id: "r1", workspaceId: "w1", securableId: "s1", title: "درخواست‌های وام", source: "manual", visual: {},
      spec: { ...output(timeRange).spec, compare }, createdAt: "2026-11-20T08:00:00Z", updatedAt: "2026-11-20T08:00:00Z", permissions,
    }),
    "POST /reports/r1/run": () => output(timeRange, canExport),
    "GET /reports/catalog": () => ({ datasets: [], examples: [], aggregations: [], buckets: [], charts: [] }),
    "GET /reports/r1/alerts": () => alerts,
    "POST /reports/r1/alerts": () => ({ id: "a2" }),
    "PUT /reports/alerts/a1": () => ({}),
  });
  const page = await renderRoutes([{ path: "/reports/:id", element: theme(<ReportPage />) }], "/reports/r1");
  await waitFor(() => [...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "هشدار"), "the alerts button");
  await click(button(page.div, "هشدار"));
  await waitFor(() => !!document.querySelector(".ant-drawer"), "the drawer");
  return { page, calls };
}

const drawer = () => document.querySelector<HTMLElement>(".ant-drawer")!;

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  return option()!;
}
const selectOf = (label: string) => drawer().querySelector<HTMLElement>(`input[aria-label="${label}"]`)!.closest(".ant-select")!;

beforeEach(() => {
  vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
  vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("an alert's condition", () => {
  it("reads as the alert the server sends says it (alert-cases.json), against the period the report compares with", () => {
    for (const c of cases.describe) {
      const m = cases.measures[c.measure];
      const column: ResultColumn = { key: m.key, label: m.label, role: "measure", type: "number", agg: m.agg, format: m.format, unit: m.unit ?? null, masked: false };
      expect([c, describeAlert({ measure: m.key, op: c.op, value: c.value, on: c.on ?? "total" }, column, c.compare)]).toEqual([c, c.text]);
    }
  });

  it("reads as the server tells it and is sent in the measure's own unit", () => {
    expect(describeAlert({ measure: "m0", op: "gt", value: 20, on: "total" }, count)).toBe("تعداد درخواست بیشتر از ۲۰");
    expect(describeAlert({ measure: "m0", op: "lte", value: 20, on: "any" }, count)).toBe("تعداد درخواست ۲۰ یا کمتر (در هر ردیف)");
    expect(describeAlert({ measure: "m0", op: "fall", value: 0.3, on: "total" }, count)).toBe("تعداد درخواست دست‌کم ۳۰٪ کاهش نسبت به دورهٔ قبل");
    expect(describeAlert({ measure: "m1", op: "gte", value: 0.95, on: "total" }, share)).toBe("درصد تأیید ۹۵٪ یا بیشتر");

    const base = { measure: "m1", on: "total" as const, everyMinutes: 60, cooldownMinutes: 1440, enabled: true };
    expect(alertInput({ ...base, op: "gte", value: 95 }, [count, share]).value).toBe(0.95);
    expect(alertInput({ ...base, measure: "m0", op: "rise", value: 30 }, [count, share]).value).toBe(0.3);
    expect(alertInput({ ...base, measure: "m0", op: "gt", value: 20 }, [count, share])).toEqual(
      { title: null, measure: "m0", op: "gt", value: 20, on: "total", everyMinutes: 60, cooldownMinutes: 1440, enabled: true });
    // recipients from whoever may name them (an empty list: oneself); from anyone else none, and a changed alert keeps whom it goes to
    expect(alertInput({ ...base, op: "gt", value: 1, recipients: [{ type: "group", id: "g1", name: "شعب" }] }, [count, share], true).recipients)
      .toEqual([{ type: "group", id: "g1", name: "شعب" }]);
    expect(alertInput({ ...base, op: "gt", value: 1, recipients: [] }, [count, share], true).recipients).toEqual([]);
    expect(alertInput({ ...base, op: "gt", value: 1, recipients: [{ type: "group", id: "g1", name: "شعب" }] }, [count, share])).not.toHaveProperty("recipients");

    expect(hasPeriod({ timeRange: { preset: "this_month" } })).toBe(true);
    expect(hasPeriod({ timeRange: { preset: "all" } })).toBe(false);
    expect(hasPeriod({ timeRange: {} })).toBe(false);
    expect(byCategories({ dimensions: [{ bucket: null }] })).toBe(true);
    expect(byCategories({ dimensions: [{ bucket: "jalali_month" }] })).toBe(false);
    expect(byCategories({ dimensions: [] })).toBe(false);
  });
});

describe("the alerts of a report", () => {
  it("lets a reader set one for themself, a change in percent", async () => {
    const { page, calls } = await open(["view_reports"], { preset: "this_month" });
    await click(button(drawer(), "هشدار تازه"));
    await waitFor(() => !!drawer().querySelector('input[aria-label="مقدار"]'), "the form");
    // telling others is for whoever manages the report
    expect(drawer().textContent).not.toContain("گیرندگان");
    // its data do not leave the screen for them: the alert says that it holds, without the numbers
    expect(drawer().textContent).toContain("هشدار بدون عدد به شما می‌رسد");
    await click(await pick(selectOf("شرط"), "کاهش دست‌کم (٪)"));
    await act(async () => { typeInto(drawer().querySelector<HTMLInputElement>('input[aria-label="مقدار"]')!, "30"); });
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/reports/r1/alerts"), "the save");
    expect(calls.find((c) => c.method === "POST" && c.path === "/reports/r1/alerts")!.body).toEqual(
      { title: null, measure: "m0", op: "fall", value: 0.3, on: "total", everyMinutes: 60, cooldownMinutes: 1440, enabled: true });
    await page.unmount();
  });

  it("offers no change without the report's period, and recipients to whoever manages it", async () => {
    const { page } = await open(["view_reports", "manage_reports", "export"], null, [], true);
    await click(button(drawer(), "هشدار تازه"));
    await waitFor(() => !!drawer().querySelector('input[aria-label="مقدار"]'), "the form");
    expect(drawer().textContent).toContain("گیرندگان");
    expect(drawer().textContent).not.toContain("هشدار بدون عدد به شما می‌رسد");
    expect(drawer().textContent).toContain("هشدار تغییر برای گزارشی است که بازهٔ زمانی دارد.");
    const fall = await pick(selectOf("شرط"), "کاهش دست‌کم (٪)");
    expect(fall.classList.contains("ant-select-item-option-disabled")).toBe(true);
    await page.unmount();
  });

  it("lists each alert with its condition and what its last check found", async () => {
    const { page } = await open(["view_reports"], null, [alert]);
    await waitFor(() => !!drawer().querySelector(".rpt-alert"), "the alert");
    const item = drawer().querySelector<HTMLElement>(".rpt-alert")!;
    expect(item.textContent).toContain("تعداد درخواست بیشتر از ۲۰");
    expect(item.textContent).toContain("هشدار داده شد");
    expect(item.textContent).toContain("برقرار برای شما");
    expect(item.textContent).toContain("آخرین مقدار برای شما: ۲۳");
    expect(item.textContent).toContain("هر ساعت");
    // it goes to them alone: no recipients to tell
    expect(item.textContent).not.toContain("گیرندگان");
    await page.unmount();
  });

  it("says a change against the previous year on a report compared with it", async () => {
    const rise: ReportAlert = { ...alert, condition: { measure: "m0", op: "rise", value: 0.05, on: "total" } };
    const { page } = await open(["view_reports"], { preset: "this_month" }, [rise], false, "previous_year");
    await waitFor(() => !!drawer().querySelector(".rpt-alert"), "the alert");
    expect(drawer().querySelector(".rpt-alert")!.textContent).toContain("تعداد درخواست دست‌کم ۵٪ افزایش نسبت به سال قبل");
    await page.unmount();
  });

  it("shows a reader whom a manager added to their alert, and their change keeps them", async () => {
    const shared: ReportAlert = { ...alert, recipients: [...alert.recipients, { type: "group", id: "g1", name: "مدیران شعب" }] };
    const { page, calls } = await open(["view_reports"], null, [shared]);
    await waitFor(() => !!drawer().querySelector(".rpt-alert"), "the alert");
    expect(drawer().querySelector(".rpt-alert")!.textContent).toContain("گیرندگان: خواننده، مدیران شعب");
    await click(drawer().querySelector<HTMLElement>('button[aria-label="ویرایش"]')!);
    await waitFor(() => !!drawer().querySelector('input[aria-label="مقدار"]'), "the form");
    expect(drawer().textContent).toContain("گیرندگان: خواننده، مدیران شعب (مدیر گزارش تعیین می‌کند)");
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT" && c.path === "/reports/alerts/a1"), "the save");
    // no recipients sent: the server keeps whom it goes to
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual(
      { title: null, measure: "m0", op: "gt", value: 20, on: "total", everyMinutes: 60, cooldownMinutes: 1440, enabled: true });
    await page.unmount();
  });
});
