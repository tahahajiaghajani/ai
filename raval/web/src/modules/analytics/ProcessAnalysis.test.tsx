// Drilling from process analysis to the cases behind a figure: a path's latest cases, a step's slowest, an open task's case —
// each a link to its case page (which keeps its own access check).
// Run: npx vitest run src/modules/analytics
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { Mining, TaskRisk } from "./api";
import { ProcessAnalysis } from "./ProcessAnalysis";

vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { isSystemAdmin: false } }, can: () => false }) }));
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return { default: React.forwardRef(function FakeChart() { return React.createElement("div", { className: "fake-chart" }); }) };
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const mining: Mining = {
  process: { id: "p1", name: "درخواست وام", key: "loan" },
  period: { from: "2026-08-31T20:30:00Z", to: "2026-11-29T20:30:00Z", label: "۹۰ روز اخیر" },
  truncated: false, versions: 1,
  summary: { cases: 14, completed: 10, active: 4, events: 60 },
  nodes: [], edges: [],
  variants: [
    { rank: 1, activities: ["a", "b"], labels: ["بررسی", "تأیید"], cases: 12, share: 0.86, examples: [{ id: "c1", number: "1405-00012" }, { id: "c2", number: null }] },
    { rank: 2, activities: ["a"], labels: ["بررسی"], cases: 2, share: 0.14, examples: [] },
  ],
  rework: { cases: 0, share: 0, activities: [], selfLoops: [] },
  bottlenecks: [{ id: "b", name: "تأیید", cases: 10, meanWaitHours: 30, meanProcessingHours: 2, p90Hours: 70, timeShare: 0.7, reason: "بیشتر زمان در انتظار", slowest: [{ id: "c7", number: "1405-00007" }] }],
  conformance: null, slowUnits: [], peopleHandovers: [], unitHandovers: [],
};
const risks: TaskRisk[] = [
  { taskId: "t1", level: "high", levelLabel: "ریسک زیاد", risk: 0.8, elapsedHours: 20, budgetHours: 24, basis: "step", step: "تأیید", instanceId: "c9", instanceNumber: "1405-00009" },
];

const tab = (label: string) => [...document.querySelectorAll<HTMLElement>(".ant-tabs-tab")].find((t) => t.textContent === label)!;
const links = (root: ParentNode) => [...root.querySelectorAll<HTMLAnchorElement>("a[href^='/instances/']")].map((a) => [a.textContent, a.getAttribute("href")]);

describe("process analysis drills to its cases", () => {
  it("lists a path's latest cases, a step's slowest and an open task's case as links to their pages", async () => {
    fakeApi({
      "GET /analytics/processes": () => [{ id: "p1", key: "loan", name: "درخواست وام" }],
      "GET /analytics/processes/p1/mining": () => mining,
      "GET /analytics/sla-risk/open": () => risks,
      "GET /analytics/insights": () => [],
    });
    const page = await renderRoutes([
      { path: "/analytics", element: <ProcessAnalysis /> },
      { path: "/instances/:id", element: <p>صفحهٔ پرونده</p> },
    ], "/analytics?process=p1");
    await waitFor(() => !!tab("مسیرها"), "the tabs");

    await click(tab("مسیرها"));
    await waitFor(() => !!page.div.querySelector(".ant-table-row-expand-icon"), "the paths");
    // a path without cases to show has nothing to open
    expect(page.div.querySelectorAll(".ant-table-row-expand-icon:not(.ant-table-row-expand-icon-spaced)").length).toBe(1);
    await click(page.div.querySelector<HTMLElement>(".ant-table-row-expand-icon")!);
    await waitFor(() => links(page.div).length === 2, "the path's cases");
    expect(links(page.div)).toEqual([["1405-00012", "/instances/c1"], ["c2", "/instances/c2"]]);
    expect(page.div.textContent).toContain("و ۱۰ پروندهٔ دیگر");

    await click(tab("گلوگاه‌ها"));
    await waitFor(() => page.div.textContent!.includes("کندترین پرونده‌ها در این گام"), "the step's slowest");
    expect(links(page.div)).toEqual([["1405-00007", "/instances/c7"]]);

    await click(tab("ریسک موعد"));
    await waitFor(() => links(page.div).length === 1 && page.div.textContent!.includes("ریسک زیاد"), "the open task's case");
    expect(links(page.div)).toEqual([["1405-00009", "/instances/c9"]]);
    await click(page.div.querySelector<HTMLAnchorElement>("a[href='/instances/c9']")!);
    await waitFor(() => page.router.state.location.pathname === "/instances/c9", "the case page");
    await page.unmount();
  }, 30_000);
});
