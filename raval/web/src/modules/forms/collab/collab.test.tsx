// The record page's collaboration pieces as people see them: the merged activity stream (with its filter), the comment
// box and the refusal of a mention, comments' markdown, internal comments, edits and their history, @«group» mentions,
// links to confidential records, and watching. Run: npx vitest run src/modules/forms/collab
import { act } from "react";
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

/** A key pressed in the comment box, as rc-mentions reads it (key and keyCode). The suggestions list scrolls its active
 * item into view, which jsdom does not do. */
const press = async (el: Element, type: "keydown" | "keyup", key: string, keyCode = 0) => {
  if (!Element.prototype.scrollIntoView) Element.prototype.scrollIntoView = () => {};
  const e = new KeyboardEvent(type, { key, bubbles: true, cancelable: true });
  Object.defineProperty(e, "keyCode", { get: () => keyCode });
  Object.defineProperty(e, "which", { get: () => keyCode });
  await act(async () => { el.dispatchEvent(e); });
};

describe("discussing a record", () => {
  const later = new Date(Date.now() + 30 * 60_000).toISOString();
  const earlier = new Date(Date.now() - 30 * 60_000).toISOString();

  it("shows a comment's markdown as elements, never as HTML, an internal one marked, and the texts its edits replaced", async () => {
    routes({
      [`GET ${R}/comments`]: () => [{
        id: "c3", authorId: "u2", authorName: "سارا کریمی", createdAt: "2026-11-02T10:00:00Z", mine: false, visibility: "internal",
        body: "**مهم:** [سامانه](https://bank.ir/a) و [بد](javascript:alert(1)) <b>تگ</b> @«کمیتهٔ اعتبار»\n- یکم\n- دوم",
        editedAt: "2026-11-02T11:00:00Z", edits: 1, mentions: [], groupMentions: [{ type: "group", id: "g1", name: "کمیتهٔ اعتبار" }],
      }],
      [`GET ${R}/comments/c3/edits`]: () => [
        { id: 1, body: "متن **نخست**", writtenAt: "2026-11-02T10:00:00Z", replacedAt: "2026-11-02T11:00:00Z", replacedByName: "سارا کریمی" },
      ],
    });
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!page.div.querySelector("#activity-comment\\:c3 strong"), "the comment");
    const row = page.div.querySelector("#activity-comment\\:c3")!;
    expect(row.querySelector("strong")!.textContent).toBe("مهم:");
    const links = [...row.querySelectorAll("a")];
    expect(links.map((a) => a.getAttribute("href"))).toEqual(["https://bank.ir/a"]);
    expect(links[0].getAttribute("rel")).toBe("noopener noreferrer");
    expect(links[0].getAttribute("target")).toBe("_blank");
    // the tag and the javascript: address stay text
    expect(row.querySelector(".comment-markdown b")).toBeNull();
    expect(row.textContent).toContain("<b>تگ</b>");
    expect(row.textContent).toContain("[بد](javascript:alert(1))");
    expect([...row.querySelectorAll("li")].map((li) => li.textContent)).toEqual(["یکم", "دوم"]);
    expect(row.textContent).toContain("داخلی");
    // the group it named is marked
    expect([...row.querySelectorAll("span")].some((s) => s.textContent === "@«کمیتهٔ اعتبار»" && s.getAttribute("style")?.includes("font-weight"))).toBe(true);
    // not theirs: no edit button
    expect(row.querySelector("button[aria-label='ویرایش نظر']")).toBeNull();

    await click(button(row, "ویرایش‌شده (۱)"));
    await waitFor(() => [...document.body.querySelectorAll(".ant-popover strong")].some((s) => s.textContent === "نخست"), "the earlier text");
    expect(document.body.querySelector(".ant-popover")!.textContent).toContain("سارا کریمی");
    await page.unmount();
  }, 30_000);

  it("lets the author change a comment while the window is open, and only then", async () => {
    let body = "متن اول";
    const calls = routes({
      [`GET ${R}/comments`]: () => [
        { id: "c1", authorId: "u1", authorName: "علی رضایی", body, createdAt: "2026-11-02T10:00:00Z", mine: true, editableUntil: later, mentions: [] },
        { id: "c2", authorId: "u1", authorName: "علی رضایی", body: "دیرتر از مهلت", createdAt: "2026-11-01T10:00:00Z", mine: true, editableUntil: earlier, mentions: [] },
      ],
      [`PUT ${R}/comments/c1`]: (b) => { body = b.body; return { ok: true }; },
    });
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("دیرتر از مهلت"), "the comments");
    expect(page.div.querySelector("#activity-comment\\:c2 button[aria-label='ویرایش نظر']")).toBeNull();
    await click(page.div.querySelector<HTMLButtonElement>("#activity-comment\\:c1 button[aria-label='ویرایش نظر']")!);
    const box = page.div.querySelector<HTMLTextAreaElement>("#activity-comment\\:c1 textarea")!;
    expect(box.value).toBe("متن اول");
    typeInto(box, "متن **دوم**");
    await click(button(page.div, "ذخیرهٔ ویرایش"));
    await waitFor(() => !page.div.querySelector("#activity-comment\\:c1 textarea"), "the editor to close");
    expect(calls.find((c) => c.method === "PUT")?.body).toEqual({ body: "متن **دوم**" });
    await waitFor(() => page.div.querySelector("#activity-comment\\:c1 strong")?.textContent === "دوم", "the new text");
    await page.unmount();
  }, 30_000);

  it("offers internal comments only to the record's staff, and names groups picked from the suggestions", async () => {
    const calls = routes({
      [`POST ${R}/comments`]: () => ({ id: "c9" }),
      [`GET ${R}/mentions`]: () => [],
      [`GET ${R}/mention-groups`]: () => [{ type: "group", id: "g1", name: "کمیتهٔ اعتبار", detail: null }],
    });
    // someone who only submitted the record: public comments only
    const submitter = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!submitter.div.querySelector("textarea"), "the comment box");
    expect(submitter.div.querySelector(".ant-segmented")).toBeNull();
    await submitter.unmount();

    const v = view();
    v.permissions.internalComments = true;
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={v} /> }], "/r");
    await waitFor(() => !!page.div.querySelector(".ant-segmented"), "the visibility switch");
    const internal = [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent!.includes("داخلی"))!;
    await click(internal);
    await waitFor(() => !!button(page.div, "ارسال نظر داخلی"), "the internal send button");

    // «@» then a word: people who may read an internal comment and groups; Enter picks the first
    const box = page.div.querySelector("textarea")!;
    typeInto(box, "@");
    await press(box, "keyup", "@");
    typeInto(box, "@کمیته");
    await press(box, "keyup", "ه");
    await waitFor(() => [...document.body.querySelectorAll(".ant-mentions-dropdown-menu-item")].some((x) => x.textContent!.includes("کمیتهٔ اعتبار")), "the group");
    expect(calls.filter((c) => c.path === `${R}/mentions`).at(-1)?.query.get("internal")).toBe("true");
    await press(box, "keydown", "Enter", 13);
    await waitFor(() => box.value.startsWith("@«کمیتهٔ اعتبار»"), "the group's name in the text");
    typeInto(box, box.value + "لطفاً بررسی کنید.");
    await click(button(page.div, "ارسال نظر داخلی"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the comment");
    expect(calls.find((c) => c.method === "POST")?.body).toEqual({
      body: "@«کمیتهٔ اعتبار» لطفاً بررسی کنید.", visibility: "internal", mentions: [{ type: "group", id: "g1" }],
    });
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
