// The record page's collaboration pieces as people see them: the merged activity stream (with its filter), the comment
// box and the refusal of a mention, comments' markdown, internal comments, edits and their history, @«group» mentions,
// files attached to the record and to comments, links to confidential records, and watching.
// Run: npx vitest run src/modules/forms/collab
import { act } from "react";
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { RecordView } from "../api";
import { ActivityStream } from "./ActivityStream";
import { AttachmentsPanel } from "./AttachmentsPanel";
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
    { id: "l1", kind: "blocked_by", label: "مسدودشده با", createdAt: "2026-11-03T08:00:00Z", createdByName: "مدیر", canRemove: false, confidential: true, record: null },
    {
      id: "l2", kind: "relates", label: "مرتبط با", createdAt: "2026-11-01T09:00:00Z", createdByName: "علی", removedAt: "2026-11-04T08:00:00Z", removedByName: "سارا",
      canRemove: false, confidential: false,
      record: { id: "r2", formId: "f2", formTitle: "قراردادها", number: "CT-7", title: "قرارداد پشتیبانی", status: "submitted", deleted: false },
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

/**
 * Uploads (POST /api/files, multipart) behind the fake API: each file's name is kept, a file `refuse` names a reason for
 * is refused with it (400, as the blob store refuses a blocked type), the others are answered with ids b1, b2, … in the
 * order they were sent.
 */
const uploads = (refuse: (name: string) => string | undefined = () => undefined) => {
  const names: string[] = [];
  let n = 0;
  const inner = globalThis.fetch as any;
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    if (!(init?.body instanceof FormData)) return inner(input, init);
    const file = init.body.get("file") as File;
    names.push(file.name);
    const reason = refuse(file.name);
    if (reason) return { ok: false, status: 400, text: async () => JSON.stringify({ status: 400, code: "blocked_type", title: reason }) };
    const uploaded = [{ id: `b${++n}`, name: file.name, size: file.size, contentType: file.type }];
    return { ok: true, status: 200, text: async () => JSON.stringify(uploaded) };
  }));
  return names;
};

/** Files chosen in an Upload's file dialog (or dropped on it). */
const choose = async (input: HTMLInputElement, files: File[]) => {
  Object.defineProperty(input, "files", { value: files, configurable: true });
  await act(async () => { input.dispatchEvent(new Event("change", { bubbles: true })); });
};

/** A paste of files (a screenshot, files copied in the file manager) on an element, with the `data` copied with them by
 * type (text/plain, text/html). */
const paste = async (target: Element, files: File[], data: Record<string, string> = {}) => {
  const e = new Event("paste", { bubbles: true, cancelable: true });
  const types = [...Object.keys(data), ...(files.length ? ["Files"] : [])];
  Object.defineProperty(e, "clipboardData", { value: { files, items: [], types, getData: (type: string) => data[type] ?? "" } });
  await act(async () => { target.dispatchEvent(e); });
  return e;
};

const screenshot = () => new File([new Uint8Array(64)], "image.png", { type: "image/png" });

describe("attaching files", () => {
  // the toasts render through their own React root, which outlives a test's page: record them instead
  beforeEach(() => {
    for (const kind of ["success", "error"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
  });
  afterEach(() => vi.restoreAllMocks());
  const toasts = (kind: "success" | "error") => vi.mocked(message[kind]).mock.calls.map((c) => String(c[0]));

  const withFiles = (attach = true): RecordView => {
    const v = view({ data: { docs: [{ id: "bf1", name: "شناسنامه.jpg", size: 3 * 1024 }] } });
    v.schema = { components: [{ type: "files", key: "docs", label: "مدارک" }] };
    v.permissions.attach = attach;
    return v;
  };
  const attachments = () => [
    {
      id: "a1", blobId: "b11", name: "contract-v2.pdf", size: 2048, contentType: "application/pdf", internal: false,
      addedBy: "u1", addedByName: "علی رضایی", addedAt: "2026-11-03T08:00:00Z", mine: true, canRemove: true,
    },
    {
      id: "a2", blobId: "b12", name: "screen.png", size: 900, contentType: "image/png", commentId: "c7", internal: true,
      addedBy: "u2", addedByName: "سارا کریمی", addedAt: "2026-11-04T08:00:00Z", mine: false, canRemove: false,
    },
  ];

  it("lists the files of the record's fields, its own and its comments', and removes only those the person may", async () => {
    let list = attachments();
    const calls = fakeApi({
      [`GET ${R}/attachments`]: () => list,
      [`DELETE ${R}/attachments/a1`]: () => { list = list.filter((a) => a.id !== "a1"); return { ok: true }; },
    });
    const opened: string[] = [];
    const page = await renderRoutes([{
      path: "/r", element: <AttachmentsPanel formId="f1" recordId="r1" view={withFiles()} active onComment={(id) => opened.push(id)} />,
    }], "/r");
    await waitFor(() => page.div.textContent!.includes("contract-v2.pdf"), "the files");
    const text = page.div.textContent!;
    expect(text).toContain("شناسنامه.jpg");
    expect(text).toContain("مدارک"); // the field it is in
    expect(text).toContain("۲ کیلوبایت");
    const hrefs = [...page.div.querySelectorAll("a")].map((a) => a.getAttribute("href"));
    expect(hrefs).toEqual(expect.arrayContaining(["/api/files/b11", "/api/files/b11?download=true", "/api/files/b12", "/api/files/bf1?download=true"]));

    // a comment's file: its comment opens; an internal comment's is marked
    const row = [...page.div.querySelectorAll(".ant-list-item")].find((li) => li.textContent!.includes("screen.png"))!;
    expect(row.textContent).toContain("داخلی");
    await click([...row.querySelectorAll("a")].find((a) => a.textContent!.includes("در نظر سارا کریمی")) as HTMLElement);
    expect(opened).toEqual(["c7"]);

    // only the record's own file the person may remove has the button; removing asks first
    const removers = page.div.querySelectorAll<HTMLButtonElement>("button[aria-label='برداشتن پیوست']");
    expect(removers.length).toBe(1);
    await click(removers[0]);
    await waitFor(() => !!document.body.querySelector(".ant-popconfirm"), "the confirmation");
    await click(button(document.body.querySelector(".ant-popconfirm")!, "برداشتن"));
    await waitFor(() => !page.div.textContent!.includes("contract-v2.pdf"), "the file to go");
    expect(calls.some((c) => c.method === "DELETE" && c.path === `${R}/attachments/a1`)).toBe(true);
    await page.unmount();
  }, 30_000);

  it("attaches chosen files in one request, says which the server refused, and attaches a screenshot pasted on the tab", async () => {
    const calls = fakeApi({
      [`GET ${R}/attachments`]: () => [],
      [`POST ${R}/attachments`]: (b) => ({ attached: b.blobIds.length }),
    });
    const names = uploads((name) => (name.endsWith(".exe") ? "بارگذاری فایل‌های «.exe» مجاز نیست." : undefined));
    const page = await renderRoutes([{ path: "/r", element: <AttachmentsPanel formId="f1" recordId="r1" view={withFiles()} active onComment={() => {}} /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("شناسنامه.jpg"), "the tab");
    const input = page.div.querySelector<HTMLInputElement>("input[type=file]")!;
    expect(input.multiple).toBe(true);

    await choose(input, [
      new File(["%PDF"], "گزارش.pdf", { type: "application/pdf" }),
      new File(["MZ"], "setup.exe", { type: "application/octet-stream" }),
      new File(["x,y"], "list.csv", { type: "text/csv" }),
    ]);
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === `${R}/attachments`), "the attach request");
    expect(names).toEqual(["گزارش.pdf", "setup.exe", "list.csv"]);
    // the refused file is named, the others are attached together
    expect(calls.filter((c) => c.method === "POST" && c.path === `${R}/attachments`).map((c) => c.body)).toEqual([{ blobIds: ["b1", "b2"] }]);
    await waitFor(() => toasts("success").length === 1, "the success");
    expect(toasts("success")).toEqual(["۲ فایل پیوست شد."]);
    // the name isolated (first strong), so a Latin name keeps its order in the Persian text
    expect(toasts("error")).toEqual([`«${String.fromCharCode(0x2068)}setup.exe${String.fromCharCode(0x2069)}»: بارگذاری فایل‌های «.exe» مجاز نیست.`]);

    // a paste into a text box is that box's own
    const box = document.createElement("textarea");
    page.div.appendChild(box);
    await paste(box, [screenshot()]);
    expect(names.length).toBe(3);

    // a screenshot pasted on the tab is uploaded under a name people can read, and attached
    const e = await paste(document.body, [screenshot()]);
    expect(e.defaultPrevented).toBe(true);
    await waitFor(() => calls.filter((c) => c.method === "POST" && c.path === `${R}/attachments`).length === 2, "the screenshot");
    expect(names[3]).toMatch(/^تصویر [۰-۹]{4}-[۰-۹]{2}-[۰-۹]{2} [۰-۹]{2}-[۰-۹]{2}\.png$/);
    expect(calls.filter((c) => c.method === "POST" && c.path === `${R}/attachments`).at(-1)?.body).toEqual({ blobIds: ["b3"] });
    await page.unmount();
  }, 30_000);

  it("offers nothing to attach to someone who may not, nor on a tab that is not shown", async () => {
    const calls = fakeApi({ [`GET ${R}/attachments`]: () => attachments() });
    const names = uploads();
    const reader = await renderRoutes([{ path: "/r", element: <AttachmentsPanel formId="f1" recordId="r1" view={withFiles(false)} active onComment={() => {}} /> }], "/r");
    await waitFor(() => reader.div.textContent!.includes("contract-v2.pdf"), "the files");
    expect(reader.div.querySelector("input[type=file]")).toBeNull();
    await paste(document.body, [screenshot()]);
    await reader.unmount();

    const hiddenTab = await renderRoutes([{ path: "/r", element: <AttachmentsPanel formId="f1" recordId="r1" view={withFiles()} active={false} onComment={() => {}} /> }], "/r");
    await waitFor(() => !!hiddenTab.div.querySelector("input[type=file]"), "the tab");
    await paste(document.body, [screenshot()]);
    await hiddenTab.unmount();

    const deleted = withFiles();
    deleted.record.deletedAt = "2026-11-05T08:00:00Z";
    const bin = await renderRoutes([{ path: "/r", element: <AttachmentsPanel formId="f1" recordId="r1" view={deleted} active onComment={() => {}} /> }], "/r");
    await waitFor(() => bin.div.textContent!.includes("contract-v2.pdf"), "the files");
    expect(bin.div.querySelector("input[type=file]")).toBeNull();
    await bin.unmount();
    expect(names).toEqual([]);
    expect(calls.some((c) => c.method === "POST")).toBe(false);
  }, 30_000);

  it("lets a comment carry files chosen, pasted or dropped, and be only files", async () => {
    const calls = routes({ [`POST ${R}/comments`]: () => ({ id: "c8" }) });
    const names = uploads();
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!page.div.querySelector("textarea"), "the comment box");
    const box = page.div.querySelector("textarea")!;
    expect(button(page.div, "ارسال نظر").disabled).toBe(true);

    await choose(page.div.querySelector<HTMLInputElement>("input[type=file]")!, [new File(["%PDF"], "نامهٔ بانک.pdf", { type: "application/pdf" })]);
    await waitFor(() => page.div.textContent!.includes("نامهٔ بانک.pdf"), "the chosen file");
    const pasted = await paste(box, [screenshot()]);
    expect(pasted.defaultPrevented).toBe(true);
    await waitFor(() => [...page.div.querySelectorAll(".ant-tag")].some((t) => /^تصویر .+\.png/.test(t.textContent!)), "the pasted screenshot");
    expect(box.value).toBe("");

    // dropped on the box
    const drop = new Event("drop", { bubbles: true, cancelable: true });
    Object.defineProperty(drop, "dataTransfer", { value: { files: [new File(["a"], "notes.txt", { type: "text/plain" })], types: ["Files"] } });
    await act(async () => { box.dispatchEvent(drop); });
    await waitFor(() => page.div.textContent!.includes("notes.txt"), "the dropped file");
    expect(names.length).toBe(3);

    // one taken away again before sending
    const chip = [...page.div.querySelectorAll(".ant-tag")].find((t) => t.textContent!.includes("notes.txt"))!;
    await click(chip.querySelector<HTMLElement>(".ant-tag-close-icon")!);
    await waitFor(() => !page.div.textContent!.includes("notes.txt"), "the file to go");

    // files alone make a comment
    expect(button(page.div, "ارسال نظر").disabled).toBe(false);
    await click(button(page.div, "ارسال نظر"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === `${R}/comments`), "the comment");
    expect(calls.find((c) => c.method === "POST" && c.path === `${R}/comments`)?.body).toEqual({ body: "", attachments: ["b1", "b2"] });
    await waitFor(() => page.div.querySelectorAll(".ant-tag-close-icon").length === 0, "the box to empty");
    await page.unmount();
  }, 30_000);

  it("pastes into a comment the text copied from Excel or Word, not the picture of it that comes along", async () => {
    routes({});
    const names = uploads();
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!page.div.querySelector("textarea"), "the comment box");
    const box = page.div.querySelector("textarea")!;
    // the comment's files (the chips that can be taken away again)
    const chips = () => [...page.div.querySelectorAll(".ant-tag")].filter((t) => t.querySelector(".ant-tag-close-icon")).map((t) => t.textContent!);

    // cells copied in Excel, a paragraph copied in Word: the text, its HTML and a picture of it the browser calls
    // «image.png» — the text is the box's (the browser pastes it), nothing is uploaded
    const cells = await paste(box, [screenshot()], { "text/plain": "مبلغ\tسررسید\n120000000\t1405/10/01", "text/html": "<table><tr><td>مبلغ</td></tr></table>" });
    expect(cells.defaultPrevented).toBe(false);
    const paragraph = await paste(box, [screenshot()], { "text/plain": "پیش‌نویس نامه به شعبه", "text/html": "<p>پیش‌نویس نامه به شعبه</p>" });
    expect(paragraph.defaultPrevented).toBe(false);
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); });
    expect(names).toEqual([]);
    expect(chips()).toEqual([]);

    // a picture copied from a page carries HTML and no text, a selection of only blank text none worth pasting: attached
    const picture = await paste(box, [screenshot()], { "text/html": "<img src=\"https://intranet/chart.png\">" });
    expect(picture.defaultPrevented).toBe(true);
    await waitFor(() => names.length === 1, "the copied picture");
    expect(names[0]).toMatch(/^تصویر .+\.png$/);
    expect((await paste(box, [screenshot()], { "text/plain": " \r\n" })).defaultPrevented).toBe(true);
    await waitFor(() => names.length === 2, "the picture with blank text");
    // files copied in the file manager, their names as text beside them (as some systems copy them): attached
    const copied = await paste(box, [new File(["%PDF"], "قرارداد.pdf", { type: "application/pdf" })], { "text/plain": "قرارداد.pdf" });
    expect(copied.defaultPrevented).toBe(true);
    await waitFor(() => chips().some((t) => t.includes("قرارداد.pdf")), "the copied file");
    expect(names.slice(2)).toEqual(["قرارداد.pdf"]);
    await page.unmount();
  }, 30_000);

  it("shows a comment's pictures and files, and the record's files attached in its history", async () => {
    routes({
      [`GET ${R}/comments`]: () => [{
        id: "c5", authorId: "u2", authorName: "سارا کریمی", body: "", createdAt: "2026-11-02T10:00:00Z", mine: true, editableUntil: new Date(Date.now() + 30 * 60_000).toISOString(),
        mentions: [], attachments: [
          { id: "a5", blobId: "b5", name: "screen.png", size: 900, contentType: "image/png" },
          { id: "a6", blobId: "b6", name: "نامه.pdf", size: 3000, contentType: "application/pdf" },
        ],
      }],
      [`GET ${R}/history`]: () => [{
        id: 9, version: 3, action: "attach", changedByName: "مریم", changedAt: "2026-11-02T09:00:00Z",
        changes: { $attachments: { label: "پیوست‌ها", type: "files", from: null, to: [{ id: "b7", name: "قرارداد.pdf", size: 10, contentType: "application/pdf" }], masked: false } },
      }],
    });
    const page = await renderRoutes([{ path: "/r", element: <ActivityStream formId="f1" recordId="r1" view={view()} /> }], "/r");
    await waitFor(() => !!page.div.querySelector("#activity-comment\\:c5 img"), "the comment's picture");
    const row = page.div.querySelector("#activity-comment\\:c5")!;
    const img = row.querySelector("img")!;
    expect(img.getAttribute("src")).toBe("/api/files/b5");
    expect(img.getAttribute("alt")).toBe("screen.png");
    expect([...row.querySelectorAll("a")].find((a) => a.textContent!.includes("نامه.pdf"))?.getAttribute("href")).toBe("/api/files/b6");
    expect(row.querySelector(".comment-markdown")).toBeNull(); // no text, no empty paragraph

    // its text may be emptied, since it carries files
    await click(row.querySelector<HTMLButtonElement>("button[aria-label='ویرایش نظر']")!);
    expect(button(page.div, "ذخیرهٔ ویرایش").disabled).toBe(false);

    const history = page.div.querySelector("#activity-history\\:9")!;
    expect(history.textContent).toContain("پیوست فایل");
    expect(history.textContent).toContain("مریم");
    expect(history.textContent).toContain("«قرارداد.pdf»");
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
    // a link to a record the person cannot read is not theirs to take away (the server's canRemove)
    expect(page.div.querySelectorAll(".anticon-disconnect")).toHaveLength(0);
    await page.unmount();
  }, 30_000);

  it("offers no removal of a link whose other end is the record of a case about the person, though they edit this record", async () => {
    fakeApi({
      [`GET ${R}/links`]: () => ({
        canEdit: true,
        items: [
          { id: "l3", kind: "relates", label: "مرتبط با", createdAt: "2026-11-03T08:00:00Z", createdByName: "مدیر منابع انسانی", canRemove: false, confidential: false,
            record: { id: "r3", formId: "f3", formTitle: "تسویه‌حساب", number: "TS-4", title: "تسویه‌حساب کارمند", status: "submitted", deleted: false } },
          { id: "l4", kind: "duplicates", label: "تکراریِ", createdAt: "2026-11-03T09:00:00Z", createdByName: "علی", canRemove: true, confidential: false,
            record: { id: "r4", formId: "f1", formTitle: "وام‌ها", number: "LN-9", title: "وام شرکت ب", status: "submitted", deleted: false } },
        ],
      }),
    });
    const page = await renderRoutes([{ path: "/r", element: <LinksPanel formId="f1" recordId="r1" /> }], "/r");
    await waitFor(() => page.div.textContent!.includes("تسویه‌حساب کارمند"), "the links");
    const items = [...page.div.querySelectorAll(".ant-list-item")];
    const of = (title: string) => items.find((i) => i.textContent!.includes(title))!;
    expect(of("تسویه‌حساب کارمند").querySelector(".anticon-disconnect")).toBeNull();
    expect(of("وام شرکت ب").querySelector(".anticon-disconnect")).not.toBeNull();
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
