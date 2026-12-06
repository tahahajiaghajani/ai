// Bulk changes on the records list as people use them: rows chosen one by one (with the versions seen) or every record
// the list matches, the «عملیات گروهی» menu, the operation followed to its end and its report — the Persian reason of
// each failure, and nothing of a record the person can no longer read. Run: npx vitest run src/modules/forms/RecordsPage.bulk
import { act } from "react";
import { createRoot } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter, Route, Routes } from "react-router";
import { afterEach, describe, expect, it, vi } from "vitest";

const calls: { method: string; path: string; body?: any }[] = [];
const state = { total: 120, failedReport: true };

const record = (id: string, version: number, number: string) => ({
  id, formId: "f1", formVersion: 1, number, title: `وام ${id}`, status: "submitted", version, data: { amount: 1000 }, createdAt: "", updatedAt: "",
  uniquePermissions: false,
});

const op = (status: string, extra: Record<string, unknown> = {}) => ({
  id: "b1", formId: "f1", action: "set", status, error: null, total: state.total, processed: status === "queued" ? 0 : state.total,
  succeeded: status === "queued" ? 0 : state.total - 2, unchanged: 0, failed: status === "queued" ? 0 : 2, skipped: 0, cancelRequested: false,
  selection: "query", changes: [{ key: "$status", label: "وضعیت", value: "بایگانی" }], comment: null, createdAt: "2025-11-01T08:00:00Z",
  startedAt: null, finishedAt: null, ...extra,
});

vi.mock("@/app/api", async (importOriginal) => {
  const real: any = await importOriginal();
  const form = {
    id: "f1", key: "loan", title: "وام", kind: "list", status: "published", currentVersion: 1, workspaceId: "w1", securableId: "s1",
    createdAt: "", updatedAt: "", permissions: ["view", "edit", "comment", "export", "delete", "manage_lists"],
  };
  const respond = async (method: string, path: string, body?: any) => {
    calls.push({ method, path, body });
    if (path === "/forms/f1") return { form, schema: { components: [{ type: "currency", key: "amount", label: "مبلغ" }] }, settings: {}, versions: 1, draftChanged: false };
    if (path === "/forms/f1/fields") return [{ key: "amount", label: "مبلغ", type: "currency", sensitive: false, system: false, filterable: true }];
    if (path === "/forms/f1/views") return [];
    if (path === "/forms/f1/records/query")
      return { items: [record("r1", 3, "1405-00001"), record("r2", 1, "1405-00002"), record("r3", 5, "1405-00003")], total: state.total, page: 1, pageSize: 50 };
    if (path === "/forms/f1/records/bulk" && method === "POST") return op("queued");
    if (path === "/forms/f1/records/bulk") return [op("done")];
    if (path === "/forms/f1/records/bulk/b1" || path === "/forms/f1/records/bulk/b9") return op("done", { id: path.endsWith("b9") ? "b9" : "b1" });
    if (path.endsWith("/items"))
      return {
        items: [
          { seq: 4, recordId: "r1", status: "failed", message: "«دلیل» لازم است.", readable: true, number: "1405-00001", title: "وام r1", deleted: false },
          { seq: 9, recordId: "secret-id", status: "failed", message: "رکورد پیدا نشد یا به آن دسترسی ندارید.", readable: false, number: null, title: null, deleted: false },
        ],
        total: 2, page: 1, pageSize: 20,
      };
    return null;
  };
  return {
    ...real,
    api: {
      get: (p: string, q?: any) => respond("GET", p, q),
      post: (p: string, b?: any) => respond("POST", p, b),
      put: (p: string, b?: any) => respond("PUT", p, b),
      patch: (p: string, b?: any) => respond("PATCH", p, b),
      del: (p: string) => respond("DELETE", p),
    },
  };
});
vi.mock("@/components/PermissionsPanel", () => ({ PermissionsPanel: () => null }));
vi.mock("@/components/ConditionBuilder", () => ({ ConditionBuilder: () => null }));
vi.mock("./ImportWizard", () => ({ ImportWizard: () => null }));

afterEach(() => {
  document.body.innerHTML = "";
});

const settle = async (n = 8) => {
  for (let i = 0; i < n; i++) await act(async () => { await new Promise((r) => setTimeout(r, 5)); });
};
async function waitFor(check: () => boolean, what: string, ms = 8000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}
const click = async (el: Element | null | undefined) => {
  if (!el) throw new Error("nothing to click");
  await act(async () => { (el as HTMLElement).click(); });
};
const button = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].find((b) => b.textContent?.includes(text)) as HTMLButtonElement | undefined;
const menuItem = (text: string) => [...document.querySelectorAll(".ant-dropdown-menu-item")].find((i) => i.textContent?.includes(text));
const rowBoxes = (div: HTMLElement) => [...div.querySelectorAll<HTMLInputElement>(".ant-table-tbody tr.ant-table-row .ant-checkbox-input")];
const bulkStarts = () => calls.filter((c) => c.method === "POST" && c.path === "/forms/f1/records/bulk").map((c) => c.body);

async function mount(url = "/forms/f1/records") {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!(globalThis as any).ResizeObserver) (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  if (!window.matchMedia)
    (window as any).matchMedia = (media: string) => ({
      matches: false, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
    });
  const { RecordsPage } = await import("./RecordsPage");
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => root.render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[url]}>
        <Routes><Route path="/forms/:id/records" element={<RecordsPage />} /></Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  ));
  await settle();
  await waitFor(() => rowBoxes(div).length === 3, "the rows");
  return { div, unmount: async () => { await act(async () => root.unmount()); div.remove(); } };
}

describe("records list: bulk changes", () => {
  it("sends the rows chosen one by one with the versions the person saw", async () => {
    calls.length = 0;
    state.total = 120;
    const { div, unmount } = await mount();
    await click(rowBoxes(div)[0]);
    await click(rowBoxes(div)[2]);
    expect(div.textContent).toContain("۲ رکورد انتخاب شده است.");
    // the whole page is not chosen: every matching record is not offered yet
    expect(button(div, "انتخاب همهٔ")).toBeUndefined();

    await click(button(div, "عملیات گروهی"));
    await click(menuItem("دنبال کردن"));
    await waitFor(() => bulkStarts().length === 1, "the operation");
    expect(bulkStarts()[0]).toEqual({ action: "watch", records: [{ id: "r1", version: 3 }, { id: "r3", version: 5 }] });
    // the choice is spent: the page follows the operation instead
    await waitFor(() => !!document.querySelector(".ant-modal"), "the operation's progress");
    expect(div.textContent).not.toContain("رکورد انتخاب شده است.");
    await unmount();
  }, 30_000);

  it("chooses every record the list matches, runs one change on them and reports each failure in Persian", async () => {
    calls.length = 0;
    state.total = 120;
    const { div, unmount } = await mount();
    await click(div.querySelector(".ant-table-thead .ant-table-selection-column .ant-checkbox-input"));
    expect(div.textContent).toContain("۳ رکورد انتخاب شده است.");
    await click(button(div, "انتخاب همهٔ ۱۲۰ رکورد منطبق"));
    expect(div.textContent).toContain("همهٔ ۱۲۰ رکورد منطبق انتخاب شده است.");

    await click(button(div, "عملیات گروهی"));
    await click(menuItem("تغییر وضعیت"));
    const dialog = [...document.querySelectorAll(".ant-modal")].find((m) => m.textContent?.includes("تغییر وضعیت — ۱۲۰ رکورد"))!;
    expect(dialog).toBeDefined();
    const queries = () => calls.filter((c) => c.path === "/forms/f1/records/query").length;
    const before = queries();
    await click(dialog.querySelector(".ant-modal-footer .ant-btn-primary"));
    await waitFor(() => bulkStarts().length === 1, "the operation");
    // the list's own query goes along (the server resolves it, security-trimmed), not the ids of one page
    expect(bulkStarts()[0]).toEqual({ action: "set", query: { filter: null }, set: { $status: "submitted" } });

    // the operation ends: its report opens on what failed
    await waitFor(() => document.body.textContent!.includes("«دلیل» لازم است."), "the report");
    const report = [...document.querySelectorAll(".ant-modal")].find((m) => m.textContent?.includes("عملیات گروهی"))!;
    expect(report.textContent).toContain("۱۱۸ رکورد انجام شد، ۲ ناموفق.");
    expect(report.textContent).toContain("1405-00001");
    expect(report.textContent).toContain("رکورد پیدا نشد یا به آن دسترسی ندارید.");
    expect(report.innerHTML).not.toContain("secret-id");
    expect(calls.find((c) => c.path === "/forms/f1/records/bulk/b1/items")!.body).toMatchObject({ status: "failed", page: 1 });
    // the list shows the records as they are once it has ended
    await waitFor(() => queries() > before, "the list loaded again");
    await click(button(report, "بستن"));
    await waitFor(() => !document.body.textContent!.includes("«دلیل» لازم است."), "the report closed");
    await unmount();
  }, 30_000);

  it("does not offer every matching record past the cap, and a new search starts a new choice", async () => {
    calls.length = 0;
    state.total = 6000;
    const { div, unmount } = await mount();
    await click(div.querySelector(".ant-table-thead .ant-table-selection-column .ant-checkbox-input"));
    expect(button(div, "انتخاب همهٔ")).toBeUndefined();
    expect(div.textContent).toContain("بیش از ۵٬۰۰۰ رکورد منطبق است");

    const search = div.querySelector('input[placeholder="جستجو در متن و شماره"]') as HTMLInputElement;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(search, "علی");
      search.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await act(async () => { search.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", keyCode: 13, bubbles: true })); });
    await settle();
    expect(div.textContent).not.toContain("رکورد انتخاب شده است.");
    expect(rowBoxes(div).some((b) => b.checked)).toBe(false);
    await unmount();
  }, 30_000);

  it("opens the report of an operation from the link of its notification", async () => {
    calls.length = 0;
    state.total = 120;
    const { unmount } = await mount("/forms/f1/records?bulk=b9");
    await waitFor(() => document.body.textContent!.includes("«دلیل» لازم است."), "the report");
    expect(calls.some((c) => c.method === "GET" && c.path === "/forms/f1/records/bulk/b9")).toBe(true);
    await unmount();
  }, 30_000);
});
