// The record page's collaboration pieces as people see them: the merged activity stream (with its filter), the comment
// box and the refusal of a mention, links to confidential records, and watching. Run: npx vitest run src/modules/forms/collab
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { RecordView } from "../api";
import { ActivityStream } from "./ActivityStream";
import { LinksPanel } from "./LinksPanel";
import { WatchButton } from "./WatchButton";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const R = "/forms/f1/records/r1";

const view = (extra: Partial<RecordView["record"]> = {}): RecordView => ({
  record: {
    id: "r1", formId: "f1", formVersion: 1, number: "LN-1405-00012", title: "وام شرکت الف", status: "submitted", version: 3, data: {},
    createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", uniquePermissions: false, processInstanceId: "i1", ...extra,
  },
  form: { id: "f1", key: "loans", title: "وام‌ها", kind: "list", securableId: "s1" },
  schema: { components: [{ type: "currency", key: "amount", label: "مبلغ" }] },
  masked: [],
  fieldAccess: {},
  permissions: { edit: true, delete: true, restore: false, comment: true, history: true, share: false, managePermissions: false, export: false, viewSensitive: false, design: false },
});

const links = {
  canEdit: true,
  items: [
    { id: "l1", kind: "blocked_by", label: "مسدودشده با", createdAt: "2026-11-03T08:00:00Z", createdByName: "مدیر", confidential: true, record: null },
    {
      id: "l2", kind: "relates", label: "مرتبط با", createdAt: "2026-11-01T09:00:00Z", createdByName: "علی", removedAt: "2026-11-04T08:00:00Z", removedByName: "سارا",
      confidential: false, record: { id: "r2", formId: "f2", formTitle: "قراردادها", number: "CT-7", title: "قرارداد پشتیبانی", status: "submitted", deleted: false },
    },
  ],
};

const routes = (extra: Record<string, (body: any) => unknown> = {}) => fakeApi({
  [`GET ${R}/comments`]: () => [{
    id: "c1", authorId: "u1", authorName: "علی رضایی", body: "@sara لطفاً مدارک را ببینید", createdAt: "2026-11-02T10:00:00Z", mine: true,
    mentions: [{ userId: "u2", username: "sara", name: "سارا کریمی" }],
  }],
  [`GET ${R}/history`]: () => [{
    id: 5, version: 2, action: "update", changedByName: "مریم", changedAt: "2026-11-02T09:00:00Z",
    changes: { amount: { label: "مبلغ", type: "currency", from: 1000, to: 2000, masked: false } },
  }],
  [`GET ${R}/links`]: () => links,
  "GET /automation/records/r1/runs": () => [{
    id: "x1", ruleId: "q1", ruleName: "اطلاع به مدیر", trigger: "record.updated", depth: 1, status: "ok", createdAt: "2026-11-02T09:00:01Z",
    actions: [{ type: "notify", status: "ok", message: "به ۱ نفر اعلان شد." }],
  }],
  "GET /automation/records/r1/manual": () => [],
  "GET /instances/i1": () => ({ timeline: [{ type: "activity", key: "a1", at: "2026-11-01T08:00:01Z", endedAt: "2026-11-01T08:00:01Z", nodeType: "startEvent", nodeName: "آغاز" }] }),
  ...extra,
});

const texts = (div: HTMLElement) => [...div.querySelectorAll("[id^='activity-']")].map((x) => x.id);

describe("activity stream", () => {
  it("merges comments, history, links, automation runs and the case's steps, newest first, and filters by kind", async () => {
    routes();
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => texts(page.div).length === 7, "the stream");
    expect(texts(page.div)).toEqual([
      "activity-link:l2:removed", "activity-link:l1:added", "activity-comment:c1", "activity-automation:x1", "activity-history:5", "activity-link:l2:added",
      "activity-process:activity:a1",
    ]);
    const text = page.div.textContent!;
    expect(text).toContain("رکورد محرمانه");
    expect(text).toContain("قرارداد پشتیبانی");
    expect(text).toContain("اطلاع به مدیر");
    expect(text).toContain("آغاز");
    // the person the comment named is marked (left-to-right, the name on hover)
    const mention = [...page.div.querySelectorAll("bdi")].find((b) => b.textContent === "@sara");
    expect(mention?.getAttribute("dir")).toBe("ltr");

    const tag = [...page.div.querySelectorAll(".ant-tag-checkable")].find((t) => t.textContent!.startsWith("نظرها")) as HTMLElement;
    await click(tag);
    expect(texts(page.div)).toEqual(["activity-comment:c1"]);
    await page.unmount();
  }, 30_000);

  it("leaves out what the person may not read: no history permission, a case they do not see", async () => {
    const calls = routes();
    const v = view({ processInstanceId: "i9" });
    v.permissions.history = false;
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={v} /> }], "/r");
    await waitFor(() => texts(page.div).length === 5, "the stream");
    expect(texts(page.div).some((k) => k.includes("history") || k.includes("process"))).toBe(false);
    expect(calls.some((c) => c.path.endsWith("/history"))).toBe(false);
    expect(calls.some((c) => c.path === "/instances/i9")).toBe(true); // asked, answered 404: simply absent
    expect(page.div.textContent).not.toContain("بارگذاری نشد");
    await page.unmount();
  }, 30_000);

  it("sends a comment and shows the server's refusal of a mention under the box", async () => {
    const calls = routes({ [`POST ${R}/comments`]: () => ({ id: "c2" }) });
    // first the server refuses the comment (422, as for a mention of someone who may not read the record)
    let refuse = true;
    const fake = globalThis.fetch as any;
    vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
      if (refuse && init?.method === "POST")
        return {
          ok: false, status: 422,
          text: async () => JSON.stringify({ status: 422, code: "validation", title: "اطلاعات واردشده درست نیست.", errors: { body: ["«@co_out» را نمی‌توان در این نظر نام برد."] } }),
        };
      return fake(input, init);
    }));
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!page.div.querySelector("textarea"), "the comment box");
    const box = page.div.querySelector("textarea")!;
    typeInto(box, "@co_out ببینید");
    await waitFor(() => !button(page.div, "ارسال نظر").disabled, "the send button");
    await click(button(page.div, "ارسال نظر"));
    await waitFor(() => page.div.textContent!.includes("«@co_out» را نمی‌توان در این نظر نام برد."), "the refusal");
    expect(page.div.textContent).not.toContain("اطلاعات واردشده درست نیست.");

    refuse = false;
    typeInto(box, "مدارک کامل است.");
    await click(button(page.div, "ارسال نظر"));
    await waitFor(() => (box as HTMLTextAreaElement).value === "", "the box to empty");
    expect(calls.filter((c) => c.method === "POST").at(-1)?.body).toEqual({ body: "مدارک کامل است." });
    await page.unmount();
  }, 30_000);
});

describe("links panel", () => {
  it("groups current links by kind and shows a confidential record as nothing but «رکورد محرمانه»", async () => {
    routes();
    const page = await renderRoutes([{ path: "/r", element: <LinksPanel formId="f1" recordId="r1" /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("رکورد محرمانه"), "the links");
    expect(page.div.textContent).toContain("مسدودشده با");
    expect(page.div.textContent).not.toContain("قرارداد پشتیبانی"); // removed links are for the stream only
    expect(button(page.div, "افزودن پیوند")).toBeTruthy();
    await page.unmount();
  }, 30_000);
});

describe("watch button", () => {
  it("watches the record and shows how many people do", async () => {
    let watching = false;
    const calls = fakeApi({
      [`GET ${R}/watchers`]: () => ({
        watching, reasons: watching ? ["manual"] : [], canWatch: true, count: watching ? 2 : 1,
        watchers: [{ userId: "u1", name: "علی", reasons: ["creator"], me: false }],
      }),
      [`POST ${R}/watch`]: () => { watching = true; return { watching }; },
    });
    const page = await renderRoutes([{ path: "/r", element: <WatchButton formId="f1" recordId="r1" /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("دنبال کردن"), "the button");
    expect(page.div.textContent).toContain("۱");
    await click(button(page.div, "دنبال کردن"));
    await waitFor(() => page.div.textContent!.includes("دنبال می‌کنید"), "watching");
    expect(page.div.textContent).toContain("۲");
    expect(calls.some((c) => c.method === "POST" && c.path === `${R}/watch`)).toBe(true);
    await page.unmount();
  }, 30_000);

  it("says when more people watch than the list holds, and why each one does", async () => {
    fakeApi({
      [`GET ${R}/watchers`]: () => ({
        watching: true, reasons: ["manual"], canWatch: true, count: 1, more: true,
        watchers: [{ userId: "u1", name: "علی", reasons: ["former"], me: false }],
      }),
    });
    const page = await renderRoutes([{ path: "/r", element: <WatchButton formId="f1" recordId="r1" /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("دنبال می‌کنید"), "the button");
    await click(button(page.div, "۱+"));
    await waitFor(() => document.body.textContent!.includes("پیش‌تر مسئول"), "the list");
    expect(document.body.textContent).toContain("و دنبال‌کنندگان دیگر");
    await page.unmount();
  }, 30_000);
});
