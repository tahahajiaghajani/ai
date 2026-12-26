// The record page's header says where a record is once: a submitted record of a form with a workflow by its workflow
// status alone (the demo's help desk read «ثبت‌شده» beside «حل‌شده»), a draft as a draft, a record of a form without a
// workflow as submitted. Run: npx vitest run src/modules/forms/RecordPage.status
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { RecordView } from "./api";
import { RecordPage } from "./RecordPage";

vi.mock("@/app/modules", () => ({ allRecordPanels: () => [] }));
vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => true, canAny: () => true }) }));
vi.mock("@/components/PermissionsPanel", () => ({ PermissionsPanel: () => null }));
vi.mock("./FillPage", () => ({ ExtractModal: () => null }));
vi.mock("./collab", () => ({
  ActivityStream: () => null, AttachmentsPanel: () => null, LinksPanel: () => null, WatchButton: () => null,
  collabKeys: { watchers: (r: string) => ["record-watchers", r], attachments: (r: string) => ["record-attachments", r] },
}));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const R = "/forms/f1/records/r1";
const SCHEMA = {
  components: [
    { type: "text", key: "subject", label: "موضوع" },
    { type: "select", key: "status", label: "وضعیت", options: [{ value: "registered", label: "ثبت‌شده" }, { value: "resolved", label: "حل‌شده" }] },
  ],
};
const WORKFLOW = {
  field: "status", status: "resolved", transitions: [],
  statuses: [{ value: "registered", label: "ثبت‌شده", category: "todo" as const, color: "blue" }, { value: "resolved", label: "حل‌شده", category: "done" as const, color: "green" }],
};

const view = (status: RecordView["record"]["status"], workflow: RecordView["workflow"]): RecordView => ({
  record: {
    id: "r1", formId: "f1", formVersion: 1, number: "IT1405-0006", title: "چاپگر طبقهٔ سوم", status, version: 2,
    data: { subject: "چاپگر طبقهٔ سوم", status: "resolved" }, createdAt: "2026-12-25T04:00:00Z", updatedAt: "2026-12-25T05:00:00Z", uniquePermissions: false,
  },
  form: { id: "f1", key: "helpdesk", title: "درخواست پشتیبانی فناوری اطلاعات", kind: "list", securableId: "s1", currentVersion: 1 },
  schema: SCHEMA as any,
  masked: [],
  fieldAccess: {},
  permissions: { edit: false, delete: false, restore: false, comment: true, history: false, share: false, managePermissions: false, export: false, viewSensitive: false, design: false },
  workflow,
});

async function header(v: RecordView) {
  fakeApi({ [`GET ${R}`]: () => v });
  const page = await renderRoutes([{ path: "/forms/:id/records/:rid", element: <RecordPage /> }], R);
  await waitFor(() => !!page.div.querySelector(".raval-page-header h4")?.textContent?.includes(v.record.title ?? ""), "the record");
  const head = page.div.querySelector(".raval-page-header")!;
  const tags = [...head.querySelectorAll(".ant-tag")].map((t) => ({ text: t.textContent?.trim(), ltr: t.classList.contains("ltr") }));
  await page.unmount();
  return tags;
}

async function headerTags(v: RecordView) {
  return (await header(v)).map((t) => t.text);
}

describe("the record page's status", () => {
  it("of a submitted record of a form with a workflow is its workflow status alone", async () => {
    const tags = await headerTags(view("submitted", WORKFLOW));
    expect(tags).toContain("حل‌شده");
    expect(tags).not.toContain("ثبت‌شده");
  }, 30_000);

  it("of a draft says it is a draft, beside its workflow status", async () => {
    const tags = await headerTags(view("draft", WORKFLOW));
    expect(tags).toContain("پیش‌نویس");
    expect(tags).toContain("حل‌شده");
  }, 30_000);

  it("of a form without a workflow says it is submitted", async () => {
    const tags = await headerTags(view("submitted", null));
    expect(tags).toContain("ثبت‌شده");
  }, 30_000);
});

describe("the record page of a case's record", () => {
  // the record a case made carries the case's number (RecordStore.NumberFor): the header names it by that number, left to right
  it("names it by its case's number, beside «متصل به پرونده»", async () => {
    const v = view("submitted", null);
    const record = { ...v, record: { ...v.record, number: "RK-1405-0005", title: "تأخیر تأمین‌کننده", processInstanceId: "i1" } };
    const tags = await header(record);
    expect(tags).toContainEqual({ text: "RK-1405-0005", ltr: true });
    expect(tags.map((t) => t.text)).toContain("متصل به پرونده");
  }, 30_000);

  // a person an open step of the case is about changes its record outside the steps no more than they manage the case: the
  // page says why, and offers neither an edit nor a request for permissions they could not use until the step is done
  it("says why the person the case's open step is about does not change it", async () => {
    const why = "مرحلهٔ بازی از این پرونده دربارهٔ خودِ شماست؛ تا آن مرحله باز است، پرونده را دیگران مدیریت می‌کنند.";
    const v = view("submitted", null);
    fakeApi({ [`GET ${R}`]: () => ({ ...v, record: { ...v.record, processInstanceId: "i1" }, managedByOthers: why }) });
    const page = await renderRoutes([{ path: "/forms/:id/records/:rid", element: <RecordPage /> }], R);
    await waitFor(() => !!page.div.querySelector(".ant-alert-info"), "the notice");
    expect(page.div.querySelector(".ant-alert-info")!.textContent).toContain(why);
    const head = page.div.querySelector(".raval-page-header")!;
    expect([...head.querySelectorAll("button")].map((b) => b.textContent?.trim())).not.toContain("ویرایش");
    expect(head.querySelector('button[aria-label="درخواست دسترسی"]')).toBeNull();
    await page.unmount();
  }, 30_000);
});
