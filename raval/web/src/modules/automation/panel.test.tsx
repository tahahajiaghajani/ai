// Pages of the automation module as people see them: the panel on the record page (module extension point recordPanels)
// with the manual buttons and the runs that touched the record, and the workspace's rules list.
// Run: npx vitest run src/modules/automation
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { RuleSummary, RunItem } from "./api";
import automation from "./index";
import { countText, WorkspaceAutomation } from "./WorkspaceAutomation";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const run = (extra: Partial<RunItem> = {}): RunItem => ({
  id: "run1", ruleId: "rule2", ruleName: "اعلان وام بزرگ", trigger: "record.created", depth: 1, status: "ok", actions: [],
  createdAt: "2026-12-01T08:00:00Z", actorName: "کارمند شعبه", ...extra,
});

const panel = () => {
  const p = automation.recordPanels?.find((x) => x.key === "automation");
  if (!p) throw new Error("the automation module registers no record panel");
  return p;
};

describe("the record page's automation panel", () => {
  it("is a record panel of the module: the manual buttons and the record's runs", async () => {
    const calls = fakeApi({
      "GET /automation/records/r1/manual": () => [{ id: "rule1", name: "دکمهٔ ارجاع", label: "ارجاع به کارشناس" }],
      "GET /automation/records/r1/runs": () => [run()],
      "POST /automation/rules/rule1/run": () => ({ runId: "run2", queued: true }),
    });
    const page = await renderRoutes([{ path: "/", element: <>{panel().render({ formId: "f1", recordId: "r1" })}</> }], "/");
    await waitFor(() => page.div.textContent!.includes("اعلان وام بزرگ"), "the record's runs");
    expect(page.div.textContent).toContain("اتوماسیون");
    await click(button(page.div, "ارجاع به کارشناس"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/automation/rules/rule1/run"), "the button's run");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ recordId: "r1" });
    await page.unmount();
  }, 30_000);

  it("shows nothing when no rule touched the record and none may be pressed", async () => {
    const calls = fakeApi({
      "GET /automation/records/r2/manual": () => [],
      "GET /automation/records/r2/runs": () => [],
    });
    const page = await renderRoutes([{ path: "/", element: <div id="host">{panel().render({ formId: "f1", recordId: "r2" })}</div> }], "/");
    await waitFor(() => calls.length >= 2, "the panel's requests");
    await waitFor(() => !page.div.querySelector(".ant-card"), "an empty panel");
    expect(page.div.querySelector("#host")!.textContent).toBe("");
    await page.unmount();
  }, 30_000);
});

describe("the rules list", () => {
  const ws: Workspace = { id: "w1", securableId: "s1", key: "loans", name: "وام", permissions: ["manage_lists"] };
  const rule = (id: string, failures: number): RuleSummary => ({
    id, name: `قاعدهٔ ${id}`, enabled: true, triggerType: "record.created", triggerLabel: "ثبت رکورد", actions: ["webhook"], runAs: "owner",
    updatedAt: "2026-12-01T08:00:00Z", stats: { failures, lastStatus: failures ? "failed" : "ok", lastAt: "2026-12-01T08:00:00Z" },
    permissions: { manage: true, viewRuns: true },
  });

  it("counts failures in Persian digits, zero included", async () => {
    fakeApi({ "GET /automation/rules": () => [rule("a", 3), rule("b", 0), rule("c", 1200)] });
    const page = await renderRoutes([{ path: "/", element: <WorkspaceAutomation ws={ws} /> }], "/");
    await waitFor(() => page.div.querySelectorAll(".ant-badge").length === 3, "the failure badges");
    const badges = [...page.div.querySelectorAll(".ant-badge")].map((b) => b.textContent);
    expect(badges).toEqual(["۳", "۰", "۹۹۹+"]);
    expect(page.div.textContent).not.toMatch(/[0-9]/);
    await page.unmount();
  }, 30_000);

  it("writes a count in Persian digits with the limit", () => {
    expect(countText(7, 999)).toBe("۷");
    expect(countText(1000, 999)).toBe("۹۹۹+");
  });
});
