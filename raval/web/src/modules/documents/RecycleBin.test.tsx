// Deleting a library and the workspace's recycle bin (the second stage, SharePoint style): a library is deleted only by
// the workspace's administrators («مدیریت فضای کاری»), who type its name, and waits in the workspace's bin with what the
// libraries' own bins emptied, for them to restore or delete for good. Run: npx vitest run src/modules/documents
import { act } from "react";
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { LibrariesTab, LibrarySettingsDrawer } from "./Libraries";
import type { Library } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => true }) }));

const library = (permissions: string[]): Library => ({
  id: "l1", workspaceId: "w1", securableId: "s1", key: "archive", name: "بایگانی کل", createdAt: "2026-01-01T00:00:00Z", permissions,
  settings: { versioning: "none", maxVersions: 0, requireCheckout: false, contentApproval: false, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns: [], allowedExtensions: [] },
});

const workspace = (permissions: string[]): Workspace => ({ id: "w1", securableId: "ws1", key: "legal", name: "حقوقی", permissions });

beforeEach(() => {
  for (const kind of ["success", "error", "warning"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const hasButton = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].some((b) => b.textContent?.trim() === text);

describe("deleting a library", () => {
  it("is offered to the workspace's administrators only", async () => {
    fakeApi({});
    const page = await renderRoutes([{ path: "/x", element: <LibrarySettingsDrawer library={library(["view", "edit", "manage_lists"])} open onClose={() => {}} /> }], "/x");
    await waitFor(() => hasButton(document.body, "نمایه‌سازی دوباره"), "the drawer");
    expect(hasButton(document.body, "حذف کتابخانه")).toBe(false);
    await page.unmount();
  });

  it("asks for the library's name, typed on either keyboard", async () => {
    const calls = fakeApi({ "DELETE /libraries/l1": () => ({ ok: true }) });
    const page = await renderRoutes([
      { path: "/x", element: <LibrarySettingsDrawer library={library(["view", "manage_lists", "manage_workspace"])} open onClose={() => {}} /> },
      { path: "/workspaces/:id", element: <div>فضای کاری</div> },
    ], "/x");
    await waitFor(() => hasButton(document.body, "حذف کتابخانه"), "the delete button");
    await click(button(document.body, "حذف کتابخانه"));
    const dialog = () => [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) => m.textContent!.includes("«بایگانی کل»"))!;
    await waitFor(() => !!dialog(), "the dialog");
    const ok = () => button(dialog(), "حذف");
    expect(ok().disabled).toBe(true);
    const input = dialog().querySelector<HTMLInputElement>("input")!;
    await act(async () => typeInto(input, "بایگانی"));
    expect(ok().disabled).toBe(true);
    // «ي» of an Arabic keyboard is the same letter as the Persian «ی»
    await act(async () => typeInto(input, " بايگاني کل "));
    await waitFor(() => !ok().disabled, "the name to match");
    await click(ok());
    await waitFor(() => calls.some((c) => c.method === "DELETE"), "the delete");
    expect(calls.find((c) => c.method === "DELETE")!.query.get("confirm")).toBe(" بايگاني کل ");
    await waitFor(() => page.router.state.location.pathname === "/workspaces/w1", "the workspace page");
    expect(message.success).toHaveBeenCalledWith("کتابخانه به سطل بازیافت فضای کاری رفت");
    await page.unmount();
  });
});

describe("the workspace's recycle bin", () => {
  const entries = [
    { type: "library", id: "l9", name: "بایگانی ۱۴۰۲", deletedAt: "2026-11-20T08:00:00Z", deletedByName: "مدیر", documents: 12, size: 2048, purging: false },
    { type: "library", id: "l8", name: "قدیمی", deletedAt: "2026-11-01T08:00:00Z", deletedByName: "مدیر", documents: 3, purging: true },
    {
      type: "document", id: "d1", name: "قرارداد.pdf", deletedAt: "2026-11-25T08:00:00Z", deletedByName: "مریم", purgedAt: "2026-11-26T08:00:00Z",
      purgedByName: "علی", size: 4096, library: { id: "l1", name: "قراردادها" },
    },
  ];

  it("is the administrators' and restores what they choose", async () => {
    const calls = fakeApi({
      "GET /libraries": () => [],
      "GET /libraries/recycle-bin": () => entries,
      "POST /libraries/recycle-bin/restore": () => ({ ok: true }),
      "POST /libraries/recycle-bin/purge": () => ({ ok: true }),
    });
    const page = await renderRoutes([{ path: "/w", element: <LibrariesTab ws={workspace(["view", "manage_lists", "manage_workspace"])} /> }], "/w");
    await waitFor(() => hasButton(page.div, "سطل بازیافت"), "the bin button");
    await click(button(page.div, "سطل بازیافت"));
    const drawer = () => document.querySelector<HTMLElement>(".ant-drawer")!;
    await waitFor(() => !!drawer()?.textContent?.includes("قرارداد.pdf"), "the entries");
    expect(calls.find((c) => c.path === "/libraries/recycle-bin")!.query.get("workspaceId")).toBe("w1");
    const row = (name: string) => [...drawer().querySelectorAll<HTMLElement>("tbody tr")].find((r) => r.textContent!.includes(name))!;
    expect(row("قرارداد.pdf").textContent).toContain("قراردادها");
    expect(row("بایگانی ۱۴۰۲").textContent).toContain("۱۲ سند");
    // a library already being deleted for good cannot be chosen
    expect(row("قدیمی").textContent).toContain("در حال حذف");
    expect(row("قدیمی").querySelector<HTMLInputElement>("input[type=checkbox]")!.disabled).toBe(true);

    for (const name of ["بایگانی ۱۴۰۲", "قرارداد.pdf"]) await click(row(name).querySelector<HTMLInputElement>("input[type=checkbox]")!);
    await click(button(drawer(), "بازگرداندن"));
    await waitFor(() => calls.some((c) => c.path === "/libraries/recycle-bin/restore"), "the restore");
    expect(calls.find((c) => c.path === "/libraries/recycle-bin/restore")!.body).toEqual({
      items: [{ type: "library", id: "l9" }, { type: "document", id: "d1" }],
    });
    await waitFor(() => vi.mocked(message.success).mock.calls.length > 0, "the message");
    expect(message.success).toHaveBeenCalledWith("بازگردانده شد");
    // the workspace's libraries are read again (a restored library is back in the list)
    await waitFor(() => calls.filter((c) => c.method === "GET" && c.path === "/libraries").length >= 2, "the libraries again");
    await page.unmount();
  }, 30_000);

  it("is not shown to the other people of the workspace", async () => {
    fakeApi({ "GET /libraries": () => [] });
    const page = await renderRoutes([{ path: "/w", element: <LibrariesTab ws={workspace(["view", "manage_lists"])} /> }], "/w");
    await waitFor(() => hasButton(page.div, "کتابخانهٔ جدید"), "the tab");
    expect(hasButton(page.div, "سطل بازیافت")).toBe(false);
    await page.unmount();
  });
});
