// A library's columns beyond their values: the settings edit each column's help text and default value, and the
// library list changes the same columns and tags on the selected documents at once («ویرایش گروهی»), offered on the
// documents the person may edit and reporting each one the server did not change. Run: npx vitest run src/modules/documents
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, setupDom, typeInto, waitFor } from "@/modules/process/testing";
import { ColumnsEditor } from "./Libraries";
import { LibraryPage } from "./LibraryPage";
import type { ColumnDef, DocItem, Library } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => true }) }));

const columns: ColumnDef[] = [
  { key: "number", label: "شمارهٔ نامه", type: "text", required: true },
  { key: "year", label: "سال", type: "number" },
];

const library: Library = {
  id: "l1", workspaceId: "w1", securableId: "s1", key: "letters", name: "نامه‌ها", createdAt: "2026-01-01T00:00:00Z",
  permissions: ["view", "add", "edit"],
  settings: { versioning: "none", maxVersions: 0, requireCheckout: false, contentApproval: false, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns, allowedExtensions: [] },
};

const doc = (id: string, name: string, permissions: string[]): DocItem => ({
  id, libraryId: "l1", folderId: null, name, status: "published", versionLabel: "1.0", metadata: { number: "۱" }, tags: [], indexStatus: "indexed",
  createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", visibleVersionId: id + "-v1", seesCurrent: true, permissions,
});

beforeEach(() => {
  for (const kind of ["success", "error", "warning"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("library columns", () => {
  it("edits a column's help text and default value", async () => {
    setupDom();
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    const changes: ColumnDef[][] = [];
    function Host() {
      const [value, setValue] = useState<ColumnDef[]>([{ key: "year", label: "سال", type: "number" }]);
      return <ColumnsEditor value={value} onChange={(v) => { changes.push(v); setValue(v); }} />;
    }
    await act(async () => root.render(<Host />));
    await click(div.querySelector<HTMLElement>(".ant-table-row-expand-icon")!);
    await waitFor(() => !!div.querySelector("textarea"), "the column's details");
    await act(async () => typeInto(div.querySelector("textarea")!, "سال ابلاغ به شمسی"));
    const number = div.querySelector<HTMLInputElement>(".ant-table-expanded-row .ant-input-number input")!;
    await act(async () => typeInto(number, "1405"));
    await waitFor(() => changes.at(-1)?.[0].default === 1405, "the default");
    expect(changes.at(-1)![0]).toMatchObject({ key: "year", help: "سال ابلاغ به شمسی", default: 1405 });
    await act(async () => root.unmount());
    div.remove();
  });

  it("changes the selected documents together and reports the ones it did not change", async () => {
    const calls = fakeApi({
      "GET /libraries/l1": () => library,
      "GET /libraries/l1/folders": () => [],
      "GET /documents": () => ({
        items: [doc("d1", "نامهٔ یک.txt", ["view", "edit"]), doc("d2", "نامهٔ دو.txt", ["view", "edit"]), doc("d3", "فقط خواندنی.txt", ["view"])],
        total: 3, page: 1, pageSize: 50,
      }),
      "PATCH /documents/bulk": (body) => body.ids.map((id: string) => (id === "d2"
        ? { id, ok: false, status: 409, error: "این سند در اختیار «مریم» است (قفل برای ویرایش)." }
        : { id, ok: true })),
    });
    const page = await renderRoutes([{ path: "/libraries/:id", element: <LibraryPage /> }], "/libraries/l1");
    await waitFor(() => page.div.textContent!.includes("فقط خواندنی.txt"), "the rows");
    const row = (name: string) => [...page.div.querySelectorAll<HTMLElement>("tbody tr")].find((r) => r.textContent!.includes(name))!;
    // a document the person may not edit is not offered for the bulk change
    expect(row("فقط خواندنی.txt").querySelector<HTMLInputElement>("input[type=checkbox]")!.disabled).toBe(true);
    for (const name of ["نامهٔ یک.txt", "نامهٔ دو.txt"]) await click(row(name).querySelector<HTMLInputElement>("input[type=checkbox]")!);
    await click(button(page.div, "ویرایش گروهی ۲ سند"));
    const dialog = () => document.querySelector<HTMLElement>(".ant-modal")!;
    await waitFor(() => !!dialog()?.textContent?.includes("ویرایش گروهی ۲ سند"), "the dialog");
    // nothing is required here: an empty column is left as it is
    expect(dialog().querySelector(".ant-form-item-required")).toBeNull();
    const year = dialog().querySelector<HTMLInputElement>(".ant-input-number input")!;
    await act(async () => typeInto(year, "1405"));
    await click(button(dialog(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PATCH"), "the bulk change");
    expect(calls.find((c) => c.method === "PATCH")!.body).toEqual({ ids: ["d1", "d2"], metadata: { year: 1405 }, addTags: [], removeTags: [] });
    await waitFor(() => vi.mocked(message.error).mock.calls.length > 0, "the report");
    expect(message.success).toHaveBeenCalledWith("مشخصات ۱ سند ذخیره شد");
    expect(message.error).toHaveBeenCalledWith("نامهٔ دو.txt: این سند در اختیار «مریم» است (قفل برای ویرایش).", 6);
    await page.unmount();
  }, 30_000);
});
