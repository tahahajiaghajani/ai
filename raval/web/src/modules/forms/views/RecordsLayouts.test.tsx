// The records page's layout switch: a saved board view comes back as a board with its RQL text in the advanced search,
// an old view (saved before layouts) loads as a table. Run: npx vitest run src/modules/forms/views
import { act } from "react";
import { createRoot } from "react-dom/client";
import { App as AntApp, ConfigProvider } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createMemoryRouter, RouterProvider } from "react-router";
import { afterEach, describe, expect, it, vi } from "vitest";
import { RecordsPage } from "../RecordsPage";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

interface Call { method: string; path: string; body?: any }

const schema = {
  components: [
    { type: "text", key: "customer", label: "مشتری" },
    { type: "currency", key: "amount", label: "مبلغ" },
    { type: "select", key: "status", label: "وضعیت وام", options: [{ value: "new", label: "ثبت‌شده" }, { value: "review", label: "در حال بررسی" }] },
  ],
};
const definition = { columns: ["$number", "customer"], filter: null, sort: [], groupBy: null, pageSize: 50 };
const views = [
  { id: "v-board", name: "بورد وام‌ها", shared: true, isDefault: true, createdAt: "2025-11-01T08:00:00Z",
    definition: { ...definition, layout: "board", rql: "amount > 10", board: { field: "status", cardFields: ["amount"] } } },
  // saved before layouts existed: the server adds layout "table" (ViewStore.Normalize); an old client shape without it loads the same
  { id: "v-old", name: "نمای قدیمی", shared: true, isDefault: false, createdAt: "2025-01-01T08:00:00Z", definition },
];
const loan = { id: "r1", formId: "f1", formVersion: 1, number: "LN-1", title: "وام نخست", status: "submitted", version: 1, data: { customer: "مشتری نخست", amount: 500, status: "new" },
  createdAt: "2025-11-01T08:00:00Z", updatedAt: "2025-11-01T08:00:00Z", uniquePermissions: false, editable: true };

function fakeApi(record: typeof loan & { processInstanceId?: string } = loan): Call[] {
  const calls: Call[] = [];
  const routes: Record<string, (body: any) => unknown> = {
    "GET /forms/f1": () => ({
      form: { id: "f1", key: "loans", title: "وام‌ها", kind: "list", status: "published", currentVersion: 1, workspaceId: "w1", securableId: "s1",
        createdAt: "2025-01-01T08:00:00Z", updatedAt: "2025-01-01T08:00:00Z", permissions: ["browse", "view", "add", "edit"] },
      schema, settings: {}, versions: 1, draftChanged: false,
    }),
    "GET /forms/f1/fields": () => [],
    "GET /forms/f1/views": () => views,
    "GET /query/rql/fields": () => [],
    "POST /forms/f1/records/query": (body) => body.group
      ? { groups: [{ value: "new", label: "ثبت‌شده", lane: null, laneLabel: null, count: 1, records: [record] }], total: 1, field: "status", limit: 20, offset: 0 }
      : { items: [record], total: 1, page: 1, pageSize: 50 },
  };
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    const path = url.pathname.replace(/^\/api/, "");
    const method = init?.method ?? "GET";
    const body = typeof init?.body === "string" ? JSON.parse(init.body) : undefined;
    calls.push({ method, path, body });
    const handler = routes[`${method} ${path}`] as ((body: any) => unknown) | undefined;
    const status = handler ? 200 : 404;
    const data = handler ? handler(body) : { status: 404, code: "not_found", title: "پیدا نشد." };
    return { ok: status < 400, status, text: async () => JSON.stringify(data) };
  }));
  return calls;
}

async function open(path: string) {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!window.matchMedia)
    (window as any).matchMedia = () => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false });
  if (!(globalThis as any).ResizeObserver) (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  const router = createMemoryRouter([{ path: "/forms/:id/records", element: <RecordsPage /> }], { initialEntries: [path] });
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => {
    root.render(<ConfigProvider direction="rtl"><AntApp><QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider></AntApp></ConfigProvider>);
  });
  return { div, unmount: () => act(async () => root.unmount()) };
}

async function waitFor(check: () => boolean, what: string, ms = 10_000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}

const selectedLayout = (div: HTMLElement) => div.querySelector(".ant-segmented-item-selected")?.textContent;

describe("layouts of saved views", () => {
  it("a board view opens as a board, its RQL text back in the advanced search and sent along", async () => {
    const calls = fakeApi();
    const page = await open("/forms/f1/records");
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 1, "the board");
    expect(selectedLayout(page.div)).toBe("بورد");
    const board = calls.filter((c) => c.path === "/forms/f1/records/query" && c.body.group);
    expect(board.at(-1)!.body).toMatchObject({ viewId: "v-board", rql: "amount > 10", group: { field: "status" } });
    const inputs = [...page.div.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>("input, textarea")].map((i) => i.value);
    expect(inputs).toContain("amount > 10");
    // the table's own controls give way to the board
    expect(page.div.textContent).not.toContain("ستون‌ها");
    expect(page.div.querySelector(".ant-table")).toBeNull();
    await page.unmount();
  }, 30_000);

  it("an old view without a layout loads as a table", async () => {
    const calls = fakeApi();
    const page = await open("/forms/f1/records?view=v-old");
    await waitFor(() => !!page.div.querySelector(".ant-table") && page.div.textContent!.includes("مشتری نخست"), "the table");
    expect(selectedLayout(page.div)).toBe("جدول");
    const asked = calls.filter((c) => c.path === "/forms/f1/records/query");
    expect(asked.some((c) => c.body.viewId === "v-old" && !c.body.group && !c.body.window)).toBe(true);
    expect(asked.some((c) => c.body.viewId === "v-old" && c.body.group)).toBe(false);
    expect(page.div.querySelector(".rv-card")).toBeNull();
    await page.unmount();
  }, 30_000);
});

describe("a case's record", () => {
  // the record a case made carries the case's number (RecordStore.NumberFor): its card and the table's «شماره» name it by that number
  const ofACase = { ...loan, number: "RK-1405-0005", title: "تأخیر تأمین‌کننده", processInstanceId: "i1" };

  it("goes by its case's number on its board card", async () => {
    fakeApi(ofACase);
    const page = await open("/forms/f1/records");
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 1, "the board");
    const number = page.div.querySelector(".rv-card .rv-card-number");
    expect(number?.textContent).toBe("RK-1405-0005");
    expect(number?.getAttribute("dir")).toBe("ltr");
    await page.unmount();
  }, 30_000);

  it("goes by its case's number in the table's number column", async () => {
    fakeApi(ofACase);
    const page = await open("/forms/f1/records?view=v-old");
    await waitFor(() => !!page.div.querySelector(".ant-table") && page.div.textContent!.includes("مشتری نخست"), "the table");
    const cells = [...page.div.querySelectorAll(".ant-table-tbody td")].map((td) => td.textContent?.trim());
    expect(cells).toContain("RK-1405-0005");
    expect(page.div.querySelector(".ant-table-tbody td .ltr")?.textContent).toBe("RK-1405-0005");
    await page.unmount();
  }, 30_000);
});
