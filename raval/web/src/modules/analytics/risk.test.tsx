// The analytics risk list: the open tasks of a process by SLA-breach risk, with the case, the holder and a link to the task.
// Run: npx vitest run src/modules/analytics/risk.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { TaskRisk } from "./api";
import { RiskTab } from "./ProcessAnalysis";

vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1", displayName: "ناظر" } }, can: () => true }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const risk = (extra: Partial<TaskRisk>): TaskRisk => ({
  taskId: "t1", instanceId: "i1", number: "1405-00012", holderName: "مریم کاظمی", level: "high", levelLabel: "ریسک زیاد", risk: 0.72,
  elapsedHours: 3, budgetHours: 4, dueAt: "2026-12-05T09:00:00Z", basis: "step", samples: 40, step: "بررسی اعتبار", processName: "درخواست تسهیلات",
  ...extra,
});

describe("the analytics risk list", () => {
  it("names the case and the holder of each task and links to the task and the case", async () => {
    const calls = fakeApi({
      "GET /analytics/sla-risk/open": () => [
        risk({}),
        risk({ taskId: "t2", instanceId: "i2", number: "1405-00013", holderName: null, level: "medium", levelLabel: "ریسک متوسط", risk: 0.4, step: "تأیید مدیر" }),
      ],
    });
    const page = await renderRoutes([
      { path: "/analytics", element: <RiskTab processId="p1" /> },
      { path: "/tasks/:id", element: <p>صفحهٔ کار</p> },
      { path: "/instances/:id", element: <p>صفحهٔ پرونده</p> },
    ], "/analytics");
    await waitFor(() => page.div.textContent!.includes("1405-00013"), "the rows");
    expect(calls[0].query.get("processId")).toBe("p1");
    const rows = [...page.div.querySelectorAll("tbody tr.ant-table-row")];
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain("مریم کاظمی");
    expect(rows[1].textContent).toContain("صف گروهی");
    const caseLink = [...rows[1].querySelectorAll("a")].find((a) => a.textContent === "1405-00013")!;
    expect(caseLink.getAttribute("href")).toBe("/instances/i2");
    const taskLink = [...rows[0].querySelectorAll("a")].find((a) => a.textContent === "بررسی اعتبار")!;
    expect(taskLink.getAttribute("href")).toBe("/tasks/t1");
    await click(taskLink);
    await waitFor(() => page.router.state.location.pathname === "/tasks/t1", "the task page");
    await page.unmount();
  }, 30_000);
});
