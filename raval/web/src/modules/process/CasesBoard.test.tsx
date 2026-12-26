// The board of cases: columns by the open steps plus «پایان‌یافته», read-only, from the cases list. Run: npx vitest run src/modules/process
import { afterEach, describe, expect, it, vi } from "vitest";
import { caseColumns, FINISHED, NO_STEP } from "./CasesBoard";
import { CasesPage, type InstanceListItem } from "./CasesPage";
import { click, fakeApi, renderRoutes, waitFor } from "./testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const kase = (id: string, steps: string[], extra: Partial<InstanceListItem> = {}): InstanceListItem => ({
  id, number: `1405-0000${id}`, title: `درخواست ${id}`, status: "active", slaStatus: "on_track", startedAt: "2026-11-20T08:00:00Z",
  processId: "p1", processName: "درخواست وام", version: 1, incidents: 0, currentSteps: steps.join("، "), currentStepNames: steps, ...extra,
});

describe("columns of the cases board", () => {
  it("are the open steps by name, cases open without a task, then the finished ones", () => {
    const cols = caseColumns(
      [kase("1", ["بررسی کارشناس"]), kase("2", ["تأیید مدیر", "بررسی کارشناس"]), kase("3", []), kase("4", ["تأیید مدیر"])],
      [kase("5", [], { status: "completed", endedAt: "2026-11-25T08:00:00Z" })],
    );
    expect(cols.map((c) => [c.label, c.cases.map((x) => x.id)])).toEqual([
      ["بررسی کارشناس", ["1", "2"]], // a case with parallel steps is in each of them
      ["تأیید مدیر", ["2", "4"]],
      [NO_STEP, ["3"]],
      [FINISHED, ["5"]],
    ]);
    expect(cols.at(-1)!.finished).toBe(true);
    // a server without the names: the joined text still splits into steps
    expect(caseColumns([kase("6", [], { currentStepNames: undefined, currentSteps: "الف، ب" })], []).map((c) => c.label)).toEqual(["الف", "ب", FINISHED]);
  });
});

describe("the cases page as a board", () => {
  it("toggles to a read-only board of the cases the person may see, open and finished", async () => {
    const calls = fakeApi({
      "GET /instances": (_b, q) => q.get("status") === "completed"
        ? { items: [kase("9", [], { status: "completed", endedAt: "2026-11-30T08:00:00Z" })], total: 1, page: 1, pageSize: 50 }
        : q.get("status") === "active,suspended"
          ? { items: [kase("1", ["بررسی کارشناس"]), kase("2", ["تأیید مدیر"], { status: "suspended" })], total: 2, page: 1, pageSize: 300 }
          : { items: [], total: 0, page: 1, pageSize: 30 },
      "GET /processes": () => [],
      "GET /processes/startable": () => [],
    });
    const page = await renderRoutes([{ path: "/cases", element: <CasesPage /> }, { path: "/instances/:id", element: <p>صفحهٔ پرونده</p> }], "/cases?scope=all");
    await waitFor(() => calls.some((c) => c.path === "/instances"), "the list");
    const toggle = [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent === "بورد")!;
    await click(toggle);
    await waitFor(() => page.router.state.location.search.includes("layout=board"), "the board in the address");
    await waitFor(() => page.div.textContent!.includes(FINISHED) && page.div.textContent!.includes("درخواست 9"), "the board");
    // the board asks for the open and the finished cases with the page's own filters (here: every visible case)
    const asked = calls.filter((c) => c.path === "/instances").map((c) => c.query.get("status"));
    expect(asked).toContain("active,suspended");
    expect(asked).toContain("completed");
    const columns = [...page.div.querySelectorAll(".raval-case-column")].map((c) => c.querySelector(".ant-typography")!.textContent);
    expect(columns).toEqual(["بررسی کارشناس", "تأیید مدیر", FINISHED]);
    expect(page.div.textContent).toContain("معلق"); // a suspended case says so
    // nothing to drag: cases move by completing their tasks
    expect(page.div.querySelectorAll("[draggable=true]")).toHaveLength(0);
    // a card opens its case
    await click(page.div.querySelector<HTMLElement>(".raval-case-card")!);
    await waitFor(() => page.router.state.location.pathname === "/instances/1", "the case page");
    await page.unmount();
  }, 30_000);
});

describe("the cases page from a report's drill", () => {
  it("asks for the cases of the report's RQL (list and board), and a tag drops it", async () => {
    const calls = fakeApi({
      "GET /instances": () => ({ items: [kase("1", ["بررسی کارشناس"])], total: 1, page: 1, pageSize: 30 }),
      "GET /processes": () => [],
      "GET /processes/startable": () => [],
    });
    const rql = "slaStatus = \"breached\"";
    const page = await renderRoutes([{ path: "/cases", element: <CasesPage /> }], `/cases?scope=all&status=all&rql=${encodeURIComponent(rql)}`);
    await waitFor(() => calls.some((c) => c.path === "/instances"), "the list");
    const first = calls.find((c) => c.path === "/instances")!.query;
    expect(first.get("rql")).toBe(rql);
    // every case the person may see, of any status
    expect(first.get("status")).toBeNull();
    expect(first.get("mine")).toBeNull();
    const toggle = [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent === "بورد")!;
    await click(toggle);
    await waitFor(() => calls.filter((c) => c.path === "/instances" && c.query.get("pageSize") !== "30").length >= 2, "the board");
    expect(calls.filter((c) => c.path === "/instances").every((c) => c.query.get("rql") === rql)).toBe(true);
    // the tag drops the report's condition
    const tag = [...page.div.querySelectorAll<HTMLElement>(".ant-tag")].find((t) => t.textContent === "شرط گزارش")!;
    await click(tag.querySelector<HTMLElement>(".ant-tag-close-icon")!);
    await waitFor(() => !page.router.state.location.search.includes("rql="), "the address without it");
    await page.unmount();
  }, 30_000);
});
