// «ارسال زمان‌بندی‌شده» of a report: each delivery chooses whether its file goes with the email (the administrator's policy
// may still keep it behind the link); the list says which do. Run: npx vitest run src/modules/reports/Schedules.test.tsx
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { ReportOutput, Schedule } from "./api";
import { ReportPage } from "./ReportPage";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: () => React.createElement("div", { className: "fake-chart" }) };
});

const output: ReportOutput = {
  spec: { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] },
  understood: "تعداد درخواست به تفکیک شعبه",
  result: {
    dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
    columns: [
      { key: "d0", label: "شعبه", role: "dimension", type: "select", field: "branch", masked: false },
      { key: "m0", label: "تعداد درخواست", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
    ],
    rows: [{ d0: "thr", d0Label: "تهران", m0: 23 }], totals: { m0: 23 },
    truncated: false, cached: false, elapsedMs: 2, warnings: [],
  },
  chart: { type: "table", reason: "جدول", alternatives: [], stacked: false },
  narrative: { facts: [], text: "", polished: false },
  canExport: true,
};

const schedule = (attach: boolean): Schedule => ({
  id: "s1", reportId: "r1", schedule: { every: "day", at: "07:00" }, recipients: [{ type: "user", id: "u1", name: "خواننده" }],
  attach, enabled: true, when: "هر روز ساعت ۰۷:۰۰",
});

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const drawer = () => document.querySelector<HTMLElement>(".ant-drawer")!;

/** The schedules of a report its manager opens; returns the calls. */
async function open(schedules: Schedule[]) {
  const calls = fakeApi({
    "GET /reports/r1": () => ({
      id: "r1", workspaceId: "w1", securableId: "s1", title: "درخواست‌های وام", source: "manual", visual: {},
      spec: output.spec, createdAt: "2026-11-20T08:00:00Z", updatedAt: "2026-11-20T08:00:00Z", permissions: ["view_reports", "manage_reports", "export_data"],
    }),
    "POST /reports/r1/run": () => output,
    "GET /reports/catalog": () => ({ datasets: [], examples: [], aggregations: [], buckets: [], charts: [] }),
    "GET /reports/r1/schedules": () => schedules,
    "PUT /reports/schedules/s1": () => ({ ok: true }),
  });
  const page = await renderRoutes([{ path: "/reports/:id", element: theme(<ReportPage />) }], "/reports/r1");
  await waitFor(() => [...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "ارسال زمان‌بندی‌شده"), "the schedules button");
  await click(button(page.div, "ارسال زمان‌بندی‌شده"));
  await waitFor(() => !!drawer()?.querySelector(".ant-list-item"), "the schedules");
  return { page, calls };
}

/** Opens the first schedule's form and turns its «پیوست فایل به ایمیل»; returns what is saved. */
async function toggleAttach(calls: ReturnType<typeof fakeApi>) {
  await click(drawer().querySelector<HTMLElement>(".ant-list-item .anticon-edit")!.closest("button")!);
  await waitFor(() => !!drawer().querySelector("#attach"), "the form");
  const attach = drawer().querySelector<HTMLElement>("#attach")!;
  const was = attach.getAttribute("aria-checked");
  await act(async () => { attach.click(); });
  expect(attach.getAttribute("aria-checked")).not.toBe(was);
  await click(button(drawer(), "ذخیره"));
  await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
  return calls.find((c) => c.method === "PUT")!.body;
}

beforeEach(() => {
  vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
  vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("a scheduled delivery's email", () => {
  it("carries the file when its schedule asks for it", async () => {
    const { page, calls } = await open([schedule(false)]);
    expect(drawer().querySelector(".ant-list-item")!.textContent).not.toContain("پیوست ایمیل");
    const body = await toggleAttach(calls);
    expect(body).toEqual({
      title: null, format: "xlsx", enabled: true, attach: true, schedule: { every: "day", at: "07:00" },
      recipients: [{ type: "user", id: "u1", name: "خواننده" }],
    });
    await page.unmount();
  });

  it("links to the file only when its schedule no longer asks for it", async () => {
    const { page, calls } = await open([schedule(true)]);
    expect(drawer().querySelector(".ant-list-item")!.textContent).toContain("پیوست ایمیل");
    expect((await toggleAttach(calls)).attach).toBe(false);
    await page.unmount();
  });
});
