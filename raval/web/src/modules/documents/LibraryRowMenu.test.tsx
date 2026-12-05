// The row menu of the library page offers the actions of each document by that document's own rights codes (its list
// row's, decided per document with the row filters as the document page and the server decide them), not by the
// library's: a delete right limited to some documents is offered on those only. Run: npx vitest run src/modules/documents
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { LibraryPage } from "./LibraryPage";
import type { DocItem, Library } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => true }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// the library's codes hold every right somewhere in it (a row-filtered delete included)
const library: Library = {
  id: "l1", workspaceId: "w1", securableId: "s1", key: "letters", name: "نامه‌ها", createdAt: "2026-01-01T00:00:00Z",
  permissions: ["view", "edit", "delete", "export"],
  settings: { versioning: "none", maxVersions: 0, requireCheckout: false, contentApproval: false, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns: [], allowedExtensions: [] },
};

const doc = (id: string, name: string, permissions: string[]): DocItem => ({
  id, libraryId: "l1", folderId: null, name, status: "published", versionLabel: "1.0", metadata: {}, tags: [], indexStatus: "indexed",
  createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", visibleVersionId: id + "-v1", seesCurrent: true, permissions,
});

/** Opens the row menu of the document named so (each row's menu renders a popup of its own) and returns its labels. */
async function menuOf(root: HTMLElement, name: string) {
  const row = [...root.querySelectorAll<HTMLElement>("tbody tr")].find((r) => r.textContent!.includes(name))!;
  const before = new Set(document.querySelectorAll(".ant-dropdown"));
  await click(row.querySelector<HTMLElement>("td:last-child button")!);
  const opened = () => [...document.querySelectorAll(".ant-dropdown")].find((x) => !before.has(x) && x.querySelector(".ant-dropdown-menu-item"));
  await waitFor(() => !!opened(), `the menu of «${name}»`);
  return [...opened()!.querySelectorAll(".ant-dropdown-menu-item")].map((i) => i.textContent!.trim());
}

describe("the library's row menu", () => {
  it("offers each document's actions by its own codes", async () => {
    fakeApi({
      "GET /libraries/l1": () => library,
      "GET /libraries/l1/folders": () => [],
      "GET /documents": () => ({
        items: [doc("d1", "عمومی-نامه.txt", ["view", "delete", "export"]), doc("d2", "محرمانه-نامه.txt", ["view"])], total: 2, page: 1, pageSize: 50,
      }),
    });
    const page = await renderRoutes([{ path: "/libraries/:id", element: <LibraryPage /> }], "/libraries/l1");
    await waitFor(() => page.div.textContent!.includes("محرمانه-نامه.txt"), "the rows");

    const open = await menuOf(page.div, "عمومی-نامه.txt");
    expect(open).toContain("حذف (انتقال به سطل بازیافت)");
    expect(open).toContain("دریافت فایل");
    expect(open).not.toContain("قفل برای ویرایش");

    const closed = await menuOf(page.div, "محرمانه-نامه.txt");
    expect(closed).toEqual(["باز کردن"]);
    await page.unmount();
  }, 30_000);

  it("does not offer the author of a pending version to decide on it (four-eyes rule)", async () => {
    const pending = (id: string, name: string, makerChecker: string | null): DocItem =>
      ({ ...doc(id, name, ["view", "approve"]), status: "pending_approval", makerChecker });
    fakeApi({
      "GET /libraries/l1": () => library,
      "GET /libraries/l1/folders": () => [],
      "GET /documents": () => ({
        items: [pending("d1", "بخشنامهٔ من.txt", "تأییدکننده نمی‌تواند نویسندهٔ همین نسخه باشد (اصل چهار چشم)."), pending("d2", "بخشنامهٔ همکار.txt", null)],
        total: 2, page: 1, pageSize: 50,
      }),
    });
    const page = await renderRoutes([{ path: "/libraries/:id", element: <LibraryPage /> }], "/libraries/l1");
    await waitFor(() => page.div.textContent!.includes("بخشنامهٔ همکار.txt"), "the rows");
    expect(await menuOf(page.div, "بخشنامهٔ من.txt")).toEqual(["باز کردن"]);
    const others = await menuOf(page.div, "بخشنامهٔ همکار.txt");
    expect(others).toContain("تأیید و انتشار");
    expect(others).toContain("رد");
    await page.unmount();
  }, 30_000);
});
