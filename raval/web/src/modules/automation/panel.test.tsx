// The automation panel on the record page (module extension point recordPanels): the manual buttons the person may press
// and the runs that touched the record. Run: npx vitest run src/modules/automation
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { RunItem } from "./api";
import automation from "./index";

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
