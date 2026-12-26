// Pages of the process module as people see them: case numbers, labels and filters. Run: npx vitest run src/modules/process
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { FormSchema } from "@/components/forms/schema";
import { faDigits } from "@/lib/persian";
import type { TaskListItem, TimelineEntry } from "./api";
import { draftTitle } from "./StartPage";
import { CasesPage } from "./CasesPage";
import { Variables } from "./InstancePage";
import { KartablePage } from "./KartablePage";
import { CaseNumber, CaseTimeline, ltrText } from "./shared";
import { click, fakeApi, renderRoutes, waitFor } from "./testing";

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
/** The text a keystroke leaves in an input. */
const typeKeystroke = (input: HTMLInputElement, text: string) => act(async () => {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, text);
  input.dispatchEvent(new Event("input", { bubbles: true }));
});

describe("case numbers in Persian text", () => {
  it("are isolated left-to-right, or the bidi algorithm shows 1405-00001 as 00001-1405", async () => {
    const page = await renderRoutes([{ path: "/", element: <p>پروندهٔ <CaseNumber value="1405-00001" /> آغاز شد.</p> }], "/");
    const bdi = page.div.querySelector("bdi")!;
    expect(bdi.getAttribute("dir")).toBe("ltr");
    expect(bdi.textContent).toBe("1405-00001");
    expect(ltrText("1405-00001")).toBe(String.fromCharCode(0x2066) + "1405-00001" + String.fromCharCode(0x2069));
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

describe("outcomes in Persian", () => {
  const at = "2026-12-01T08:00:00Z";
  it("the case history shows outcome labels, not keys (done, approve, returned, resubmit)", async () => {
    const items: TimelineEntry[] = [
      { type: "activity", key: "1", at, endedAt: at, nodeType: "userTask", nodeName: "بررسی کارشناس", outcome: "done" },
      { type: "activity", key: "2", at, endedAt: at, nodeType: "userTask", nodeName: "تأیید مدیر مستقیم", outcome: "returned" },
      { type: "activity", key: "3", at, endedAt: at, nodeType: "userTask", nodeName: "اصلاح درخواست", outcome: "resubmit" },
      { type: "activity", key: "4", at, endedAt: at, nodeType: "userTask", nodeName: "تأیید مدیر مستقیم", outcome: "approve", outcomeLabel: "موافقت" },
    ];
    const page = await renderRoutes([{ path: "/", element: <CaseTimeline items={items} /> }], "/");
    const tags = [...page.div.querySelectorAll(".ant-tag")].map((t) => t.textContent);
    expect(tags).toEqual(["انجام شد", "برگشت‌خورده", "ارسال دوباره", "موافقت"]);
    await page.unmount();
  });

  it("the kartable's done folder shows the outcome label", async () => {
    fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({ items: [task({ status: "completed", completedAt: "2026-12-01T09:00:00Z", outcome: "reject" })], total: 1, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
    });
    const page = await renderRoutes([{ path: "/kartable", element: <KartablePage /> }], "/kartable?folder=done");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر مستقیم"), "the done folder");
    const tags = [...page.div.querySelectorAll("tbody .ant-tag")].map((t) => t.textContent);
    expect(tags).toContain("رد");
    expect(tags).not.toContain("reject");
    await page.unmount();
  }, 30_000);
});

describe("start-form drafts", () => {
  const schema: FormSchema = {
    components: [
      { type: "select", key: "leaveType", label: "نوع مرخصی", options: [{ value: "annual", label: "استحقاقی" }, { value: "sick", label: "استعلاجی" }] },
      { type: "number", key: "days", label: "تعداد روز" },
      { type: "date", key: "from", label: "از تاریخ" },
      { type: "textarea", key: "reason", label: "علت" },
    ],
  } as FormSchema;

  it("are titled with what the person chose or wrote, in the form's order (option labels, not values)", () => {
    expect(draftTitle("درخواست مرخصی", schema, { leaveType: "annual", days: 3, from: "2026-12-01" })).toBe("درخواست مرخصی — استحقاقی");
    expect(draftTitle("درخواست مرخصی", schema, { days: 3, from: "2026-12-01", reason: "سفر" })).toBe("درخواست مرخصی — سفر");
    expect(draftTitle("درخواست مرخصی", schema, { days: 3 })).toBe("درخواست مرخصی");
    expect(draftTitle("درخواست مرخصی", schema, { reason: "ا".repeat(80) })).toBe(`درخواست مرخصی — ${"ا".repeat(60)}`);
    expect(draftTitle("درخواست", null, { note: "متن" })).toBe("درخواست — متن");
  });
});

describe("«پرونده‌ها» filters", () => {
  it("clearing the status filter lists cases of every status (and stays cleared)", async () => {
    const calls = fakeApi({
      "GET /instances": () => ({ items: [], total: 0, page: 1, pageSize: 30 }),
      "GET /processes": () => [],
      "GET /processes/startable": () => [],
    });
    const lastStatus = () => calls.filter((c) => c.path === "/instances").at(-1)?.query.get("status");
    const page = await renderRoutes([{ path: "/cases", element: <CasesPage /> }], "/cases?scope=all");
    await waitFor(() => calls.some((c) => c.path === "/instances"), "the list request");
    expect(lastStatus()).toBe("active,suspended"); // the default: cases in progress

    const statusSelect = [...page.div.querySelectorAll(".ant-select")].find((s) => s.textContent!.includes("در جریان"))!;
    await click(statusSelect.querySelector<HTMLElement>(".ant-select-clear")!);
    await waitFor(() => page.router.state.location.search.includes("status=all"), "the cleared filter in the address");
    await waitFor(() => lastStatus() === null, "a request without a status filter");
    expect(statusSelect.textContent).not.toContain("در جریان");
    await page.unmount();
  }, 30_000);

  it("filters by a start date once it is chosen, not by each date typed on the way, nor by text the field refuses", async () => {
    const calls = fakeApi({
      "GET /instances": () => ({ items: [], total: 0, page: 1, pageSize: 30 }),
      "GET /processes": () => [],
      "GET /processes/startable": () => [],
    });
    const lists = () => calls.filter((c) => c.path === "/instances");
    const page = await renderRoutes([{ path: "/cases", element: <CasesPage /> }], "/cases?scope=all");
    await waitFor(() => lists().length > 0, "the list request");
    const from = () => page.div.querySelector<HTMLInputElement>("input[placeholder='آغاز از']")!;
    const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
    const before = lists().length;

    await act(async () => { from().focus(); });
    for (let i = 1; i <= "1405/11/28".length; i++) await typeKeystroke(from(), "1405/11/28".slice(0, i));
    await act(async () => { await new Promise((r) => setTimeout(r, 100)); });
    expect(lists()).toHaveLength(before);                          // nothing for «۱۴۰۵/۱۱/۲» on the way, nor yet
    expect(page.router.state.location.search).not.toContain("from=");
    await act(async () => { search().focus(); });                  // Tab
    await waitFor(() => page.router.state.location.search.includes("from=2027-02-17"), "the date in the address");
    await waitFor(() => lists().some((c) => c.query.get("from") === "2027-02-17"), "the list of the date");
    expect(lists().map((c) => c.query.get("from")).filter(Boolean)).toEqual(["2027-02-17"]);

    const chosen = lists().length;
    await act(async () => { from().focus(); });
    for (let i = 1; i <= "1405/12/30".length; i++) await typeKeystroke(from(), "1405/12/30".slice(0, i));   // Esfand has 29
    await act(async () => { search().focus(); });
    await act(async () => { await new Promise((r) => setTimeout(r, 300)); });
    expect(lists()).toHaveLength(chosen);
    expect(page.router.state.location.search).toContain("from=2027-02-17");
    expect(from().value).toBe(faDigits("1405/11/28"));
    await page.unmount();
  }, 30_000);
});

describe("the case page's variables", () => {
  it("a value read masked (sensitive) is marked and never edited or removed: the value shown is not the value", async () => {
    const edits: (string | null)[] = [];
    const removes: string[] = [];
    const page = await renderRoutes([{
      path: "/", element: <Variables vars={{ customer: "شرکت گاما", nid: "••••5678", tasks: {} }} masked={["nid"]} editable
        onEdit={(k) => edits.push(k)} onRemove={(k) => removes.push(k)} />,
    }], "/");
    const row = (key: string) => [...page.div.querySelectorAll("tbody tr")].find((r) => r.querySelector("td")?.textContent === key)!;
    expect(row("nid").textContent).toContain("محرمانه");
    expect(row("nid").querySelectorAll("button")).toHaveLength(0);
    expect(row("customer").textContent).not.toContain("محرمانه");
    expect(row("customer").querySelectorAll("button")).toHaveLength(2);
    await click(row("customer").querySelector("button")!);
    expect(edits).toEqual(["customer"]);
    expect(removes).toEqual([]);
    await page.unmount();
  });
});
