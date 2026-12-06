// A document's «فعالیت» tab: offered to those who may audit the document («مشاهدهٔ ممیزی مورد» on it, or the audit log's
// readers), listing who did what in Persian, with the columns a change touched and never their values.
// Run: npx vitest run src/modules/documents
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { DocumentPage } from "./DocumentPage";
import type { ActivityRow, DocDetail } from "./types";

const auth = vi.hoisted(() => ({ global: [] as string[] }));
vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: (p: string) => auth.global.includes(p) }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
  auth.global = [];
});

const detail = (permissions: string[]) => ({
  id: "d1", libraryId: "l1", folderId: null, name: "قرارداد.txt", status: "published", versionLabel: "2.0", metadata: {}, tags: [],
  indexStatus: "indexed", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", seesCurrent: true, visibleVersionId: "v2",
  version: { id: "v2", label: "2.0", status: "published", size: 10, createdAt: "2026-12-01T08:00:00Z", indexStatus: "indexed" },
  library: {
    id: "l1", name: "قراردادها", workspaceId: "w1", securableId: "s1",
    settings: { versioning: "major", maxVersions: 0, requireCheckout: false, contentApproval: false, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns: [], allowedExtensions: [] },
  },
  folderPath: [], permissions, effectiveSecurableId: "s1", preview: "text",
}) as DocDetail;

const rows: ActivityRow[] = [
  { id: 9, at: "2026-12-03T09:00:00Z", actorId: "u2", actorName: "مریم احمدی", action: "documents.viewed", version: "2.0" },
  { id: 8, at: "2026-12-02T09:00:00Z", actorId: "u3", actorName: "علی رضایی", action: "documents.updated", changed: ["طرف قرارداد", "برچسب‌ها"] },
  { id: 7, at: "2026-12-01T09:00:00Z", actorId: "u3", actorName: "علی رضایی", action: "documents.rejected", version: "1.0", comment: "امضا ندارد" },
];

const tabs = (root: ParentNode) => [...root.querySelectorAll(".ant-tabs-tab")].map((t) => t.textContent!.trim());

async function open(permissions: string[]) {
  const calls = fakeApi({
    "GET /documents/d1": () => detail(permissions),
    "GET /documents/d1/preview": () => "متن قرارداد",
    "GET /documents/d1/activity": () => ({ items: rows, total: rows.length, page: 1, pageSize: 50 }),
  });
  const page = await renderRoutes([{ path: "/documents/:id", element: <DocumentPage /> }], "/documents/d1");
  await waitFor(() => tabs(page.div).includes("پیش‌نمایش"), "the document's tabs");
  return { page, calls };
}

describe("a document's activity", () => {
  it("is not offered to its readers", async () => {
    const { page, calls } = await open(["view", "export"]);
    expect(tabs(page.div)).not.toContain("فعالیت");
    expect(calls.some((c) => c.path === "/documents/d1/activity")).toBe(false);
    await page.unmount();
  });

  it("lists who did what for those who may audit the document", async () => {
    const { page, calls } = await open(["view", "audit"]);
    expect(calls.some((c) => c.path === "/documents/d1/activity")).toBe(false); // fetched when the tab opens
    await click([...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((t) => t.textContent === "فعالیت")!);
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 3, "the activity rows");
    const lines = [...page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row")].map((r) => r.textContent!);
    expect(lines[0]).toContain("مریم احمدی");
    expect(lines[0]).toContain("خواندن متن");
    expect(lines[0]).toContain("۲٫۰");
    expect(lines[1]).toContain("ویرایش مشخصات");
    expect(lines[1]).toContain("طرف قرارداد، برچسب‌ها");
    expect(lines[2]).toContain("رد");
    expect(lines[2]).toContain("امضا ندارد");
    expect(lines.join(" ")).not.toContain("documents.");
    await page.unmount();
  });

  it("is offered to the audit log's readers", async () => {
    auth.global = ["audit_log"];
    const { page } = await open(["view"]);
    expect(tabs(page.div)).toContain("فعالیت");
    await page.unmount();
  });
});
