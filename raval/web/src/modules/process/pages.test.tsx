// Pages of the process module as people see them: case numbers, labels and filters. Run: npx vitest run src/modules/process
import { afterEach, describe, expect, it, vi } from "vitest";
import type { TaskListItem } from "./api";
import { KartablePage } from "./KartablePage";
import { CaseNumber, ltrText } from "./shared";
import { fakeApi, renderRoutes, waitFor } from "./testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const task = (extra: Partial<TaskListItem> = {}): TaskListItem => ({
  id: "t1", name: "تأیید مدیر مستقیم", kind: "approval", status: "open", priority: 0, slaStatus: "on_track", createdAt: "2026-12-01T08:00:00Z",
  instanceId: "i1", processId: "p1", processName: "درخواست مرخصی", number: "1405-00001", claimable: false, returned: false, hasDraft: false,
  escalationLevel: 0, ...extra,
});
const counts = { counts: { current: 1, overdue: 0, unseen: 0, group: 0, followup: 0, cc: 0, drafts: 0 }, queues: [], delegations: 0 };

describe("case numbers in Persian text", () => {
  it("are isolated left-to-right, or the bidi algorithm shows 1405-00001 as 00001-1405", async () => {
    const page = await renderRoutes([{ path: "/", element: <p>پروندهٔ <CaseNumber value="1405-00001" /> آغاز شد.</p> }], "/");
    const bdi = page.div.querySelector("bdi")!;
    expect(bdi.getAttribute("dir")).toBe("ltr");
    expect(bdi.textContent).toBe("1405-00001");
    expect(ltrText("1405-00001")).toBe("⁦1405-00001⁩");
    await page.unmount();
  });

  it("kartable rows show the number isolated next to the process name", async () => {
    fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({ items: [task()], total: 1, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
    });
    const page = await renderRoutes([{ path: "/kartable", element: <KartablePage /> }], "/kartable");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر مستقیم"), "the kartable rows");
    const bdi = [...page.div.querySelectorAll("bdi")].find((b) => b.textContent === "1405-00001");
    expect(bdi?.getAttribute("dir")).toBe("ltr");
    await page.unmount();
  }, 30_000);
});
