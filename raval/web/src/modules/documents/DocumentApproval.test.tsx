// A version waiting for approval: the document page offers «تأیید»/«رد» to an approver, but not to the author of that
// version under the four-eyes rule (the server refuses them): the page says why instead. Run: npx vitest run src/modules/documents
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { DocumentPage } from "./DocumentPage";
import type { DocDetail } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => true }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const rule = "تأییدکننده نمی‌تواند نویسندهٔ همین نسخه باشد (اصل چهار چشم).";

const pending = (makerChecker: string | null) => ({
  id: "d1", libraryId: "l1", folderId: null, name: "بخشنامه.txt", status: "pending_approval", versionLabel: "1.0", metadata: {}, tags: [],
  indexStatus: "indexed", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", seesCurrent: true, visibleVersionId: "v1",
  version: { id: "v1", label: "1.0", status: "pending_approval", size: 10, createdAt: "2026-12-01T08:00:00Z", indexStatus: "indexed" },
  library: {
    id: "l1", name: "بخشنامه‌ها", workspaceId: "w1", securableId: "s1",
    settings: { versioning: "major", maxVersions: 0, requireCheckout: false, contentApproval: true, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns: [], allowedExtensions: [] },
  },
  folderPath: [], permissions: ["view", "approve"], effectiveSecurableId: "s1", preview: "text", makerChecker,
}) as DocDetail;

async function open(detail: DocDetail) {
  fakeApi({ "GET /documents/d1": () => detail, "GET /documents/d1/preview": () => "متن بخشنامه" });
  const page = await renderRoutes([{ path: "/documents/:id", element: <DocumentPage /> }], "/documents/d1");
  await waitFor(() => page.div.textContent!.includes("در انتظار تأیید است"), "the pending version's notice");
  const buttons = [...page.div.querySelectorAll(".ant-alert button")].map((b) => b.textContent!.trim());
  const text = page.div.querySelector(".ant-alert")!.textContent!;
  await page.unmount();
  return { buttons, text };
}

describe("a version waiting for approval", () => {
  it("is decided by an approver", async () => {
    const { buttons, text } = await open(pending(null));
    expect(buttons).toEqual(["تأیید", "رد"]);
    expect(text).not.toContain("چهار چشم");
  });

  it("is not offered to its own author, who is told why", async () => {
    const { buttons, text } = await open(pending(rule));
    expect(buttons).toEqual([]);
    expect(text).toContain(rule);
  });
});
