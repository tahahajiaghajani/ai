// The dashboard page: its period «همهٔ زمان‌ها», the file of a scheduled delivery, and the «افزودن بخش» dialog.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { DashboardPage, runTimeRange } from "./Dashboards";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const dashboard = () => ({
  id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد تسهیلات", kind: "dashboard", layout: [],
  filters: [{ type: "time", value: { preset: "this_year" } }, { field: "@unit", op: "eq", label: "واحد" }],
  settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports", "manage_reports"],
});

// without motion: jsdom never ends AntD's closing animation, and a dialog destroys its content only after it
const routes = [{
  path: "/dashboards/:id",
  element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><DashboardPage /></ConfigProvider>,
}];

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const selectWith = (root: ParentNode, text: string) => [...root.querySelectorAll(".ant-select")].find((s) => s.textContent!.includes(text))!;

describe("a dashboard's period", () => {
  it("«همهٔ زمان‌ها» is sent as such, so the stored «امسال» no longer applies", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [] }),
    });
    const runs = () => calls.filter((c) => c.method === "POST" && c.path === "/dashboards/d1/run");
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => runs().length > 0, "the first run");
    expect(runs()[0].body.timeRange).toEqual({ preset: "this_year" });

    await pick(selectWith(page.div, "امسال"), "همهٔ زمان‌ها");
    await waitFor(() => runs().length > 1, "the run for «همهٔ زمان‌ها»");
    expect(runs().at(-1)!.body.timeRange).toEqual({ preset: "all" });
    expect(selectWith(page.div, "همهٔ زمان‌ها")).toBeTruthy();
    await page.unmount();
  });

  it("is «all» for a dashboard without a stored range", () => {
    expect(runTimeRange(null)).toEqual({ preset: "all" });
    expect(runTimeRange({ preset: "last_month" })).toEqual({ preset: "last_month" });
  });
});

describe("a scheduled delivery's link", () => {
  it("offers the delivered Excel file on the dashboard, as on a report", async () => {
    fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [] }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?file=b1");
    await waitFor(() => page.div.textContent!.includes("فایل اکسل ارسال‌شده برای شما آماده است."), "the delivered file");
    const link = page.div.querySelector<HTMLAnchorElement>('a[href="/api/files/b1?download=true"]');
    expect(link?.textContent).toBe("دریافت");
    await page.unmount();
  });
});
