// The «پیشرفته» (RQL) toggle of the records list: what the visible search box shows is what narrows the list, and a saved
// view keeps the RQL text (its ORDER BY and relative dates included) instead of the compiled condition.
import { act } from "react";
import { createRoot } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter, Route, Routes } from "react-router";
import { describe, expect, it, vi } from "vitest";

const calls: { method: string; path: string; body?: any }[] = [];
let views: any[] = [];

vi.mock("@/app/api", async (importOriginal) => {
  const real: any = await importOriginal();
  const form = {
    id: "f1", key: "loan", title: "وام", kind: "list", status: "published", currentVersion: 1, workspaceId: "w1", securableId: "s1",
    createdAt: "", updatedAt: "", permissions: [],
  };
  const respond = async (method: string, path: string, body?: any) => {
    calls.push({ method, path, body });
    if (path === "/forms/f1") return { form, schema: { components: [{ type: "currency", key: "amount", label: "مبلغ" }] }, settings: {}, versions: 1, draftChanged: false };
    if (path === "/forms/f1/fields") return [{ key: "amount", label: "مبلغ", type: "currency", sensitive: false, system: false, filterable: true }];
    if (path === "/forms/f1/views" && method === "GET") return views;
    if (path === "/forms/f1/views" && method === "POST") return { id: "v1" };
    if (path === "/forms/f1/records/query") return { items: [], total: 0, page: 1, pageSize: 50 };
    if (path === "/query/rql/fields") return [{ key: "amount", label: "مبلغ", type: "currency", filterable: true }];
    if (path === "/query/rql/parse")
      return { condition: { field: "amount", op: "gt", value: 5 }, sort: [{ field: "amount", dir: "desc" }], errors: [], text: body.text, persian: false };
    return null;
  };
  return {
    ...real,
    api: {
      get: (p: string, q?: any) => respond("GET", p, q),
      post: (p: string, b?: any) => respond("POST", p, b),
      put: (p: string, b?: any) => respond("PUT", p, b),
      del: (p: string) => respond("DELETE", p),
    },
  };
});
vi.mock("@/components/PermissionsPanel", () => ({ PermissionsPanel: () => null }));
vi.mock("@/components/ConditionBuilder", () => ({ ConditionBuilder: () => null }));
vi.mock("./ImportWizard", () => ({ ImportWizard: () => null }));

const settle = async () => {
  for (let i = 0; i < 8; i++) await act(async () => { await new Promise((r) => setTimeout(r, 5)); });
};
const type = async (el: HTMLInputElement | HTMLTextAreaElement, value: string) => {
  const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  await act(async () => {
    Object.getOwnPropertyDescriptor(proto, "value")!.set!.call(el, value);
    el.dispatchEvent(new Event("input", { bubbles: true }));
  });
};
const enter = async (el: Element) => act(async () => {
  el.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", keyCode: 13, bubbles: true }));
});
const button = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].find((b) => b.textContent?.includes(text)) as HTMLButtonElement;
const lastQuery = () => [...calls].reverse().find((c) => c.path === "/forms/f1/records/query")!.body;

async function mount(url = "/forms/f1/records") {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!(globalThis as any).ResizeObserver)
    (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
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
  return { div, unmount: async () => { await act(async () => root.unmount()); div.remove(); } };
}

describe("records list: advanced search toggle", () => {
  it("shows the plain search that still narrows the list after «پیشرفته» is turned off", async () => {
    calls.length = 0;
    views = [];
    const { div, unmount } = await mount();
    const search = () => div.querySelector('input[placeholder="جستجو در متن و شماره"]') as HTMLInputElement;
    await type(search(), "علی");
    await enter(search());
    await settle();
    expect(lastQuery().q).toBe("علی");
    await act(async () => button(div, "پیشرفته").click()); // to RQL: the plain search no longer applies …
    await settle();
    expect(lastQuery().q).toBeUndefined();
    await act(async () => button(div, "پیشرفته").click()); // … and back: the box shows what narrows the list
    await settle();
    expect(search().value).toBe("علی");
    expect(lastQuery().q).toBe("علی");
    await unmount();
  }, 30_000);

  it("saves the RQL text, its ORDER BY included, not the compiled condition", async () => {
    calls.length = 0;
    views = [];
    const { div, unmount } = await mount();
    await act(async () => button(div, "پیشرفته").click());
    await settle();
    const area = div.querySelector("textarea") as HTMLTextAreaElement;
    await type(area, "amount > 5 ORDER BY amount DESC");
    await enter(area);
    await settle();
    expect(lastQuery().rql).toBe("amount > 5 ORDER BY amount DESC");
    await act(async () => button(div, "ذخیرهٔ نما").click());
    await settle();
    const modal = document.querySelector(".ant-modal") as HTMLElement;
    await type(modal.querySelector("input#name, input[id$='name']") as HTMLInputElement, "وام‌های بزرگ");
    await act(async () => (modal.querySelector(".ant-modal-footer .ant-btn-primary") as HTMLButtonElement).click());
    await settle();
    const saved = calls.find((c) => c.method === "POST" && c.path === "/forms/f1/views")!.body;
    // the server parses the text for the reader at every query: relative dates stay relative, ORDER BY replaces the sort
    expect(saved.definition.rql).toBe("amount > 5 ORDER BY amount DESC");
    expect(saved.definition.filter).toBeNull();
    await unmount();
  }, 30_000);

  it("brings a saved view's RQL text back into the advanced search box", async () => {
    calls.length = 0;
    views = [{ id: "v2", name: "این ماه", shared: false, isDefault: false, createdAt: "",
      definition: { layout: "table", columns: [], filter: null, rql: "$createdAt >= startOfMonth() ORDER BY amount DESC", sort: [], groupBy: null, pageSize: 50 } }];
    const { div, unmount } = await mount("/forms/f1/records?view=v2");
    expect((div.querySelector("textarea") as HTMLTextAreaElement).value).toBe("$createdAt >= startOfMonth() ORDER BY amount DESC");
    expect(lastQuery()).toMatchObject({ viewId: "v2", rql: "$createdAt >= startOfMonth() ORDER BY amount DESC" });
    await unmount();
  }, 30_000);

  it("opens with a report's drill (?rql=): that text, not the default view", async () => {
    calls.length = 0;
    views = [{ id: "v3", name: "پیش‌فرض", shared: true, isDefault: true, createdAt: "",
      definition: { layout: "table", columns: [], filter: { field: "amount", op: "lt", value: 1 }, rql: null, sort: [], groupBy: null, pageSize: 50 } }];
    const rql = "amount > 5 AND $createdAt >= \"1405-07-01\"";
    const { div, unmount } = await mount(`/forms/f1/records?rql=${encodeURIComponent(rql)}`);
    expect((div.querySelector("textarea") as HTMLTextAreaElement).value).toBe(rql);
    const asked = calls.filter((c) => c.path === "/forms/f1/records/query").map((c) => c.body);
    expect(asked.length).toBeGreaterThan(0);
    for (const q of asked) expect(q).toMatchObject({ viewId: undefined, rql });
    await unmount();
  }, 30_000);
});
