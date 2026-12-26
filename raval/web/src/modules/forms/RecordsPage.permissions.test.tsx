// «دسترسی‌ها» of a form or list is a visible button (docs/spec/DEMO.md §5): in the records page's header and on each row of
// the workspace's forms, for whoever manages or shares its permissions, its tooltip saying what they decide — and the «…»
// entry stays. The panel names the levels for a form («ثبت فرم»). Run: npx vitest run src/modules/forms/RecordsPage.permissions
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { FormSummary } from "./api";
import { WorkspaceForms } from "./MyForms";
import { RecordsPage } from "./RecordsPage";

vi.mock("./ImportWizard", () => ({ ImportWizard: () => null }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const MANAGER = ["browse", "view", "add", "edit", "export", "manage_lists", "manage_permissions"];

const form = (over: Partial<FormSummary> = {}): FormSummary => ({
  id: "f1", key: "loan", title: "درخواست وام", kind: "form", status: "published", currentVersion: 1, workspaceId: "w1", workspaceName: "اعتبارات",
  securableId: "s1", createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-01T08:00:00Z", permissions: MANAGER, ...over,
});

const level = (id: string, code: string, name: string, isBuiltin = true) => ({ id, code, name, scope: "object", isBuiltin, permissions: [] });

/** The records page's and the permissions panel's answers for this form. */
const server = (f: FormSummary) => ({
  "GET /forms/f1": () => ({ form: f, schema: { components: [{ type: "text", key: "name", label: "نام" }] }, settings: {}, versions: 1, draftChanged: false }),
  "GET /forms/f1/fields": () => [{ key: "name", label: "نام", type: "text", sensitive: false, system: false, filterable: true }],
  "GET /forms/f1/views": () => [],
  "POST /forms/f1/records/query": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
  "GET /securables/s1/permissions": () => ({
    securable: { id: "s1", type: "form", inherits: false, title: f.title, sensitivity: "internal" },
    effectiveSensitivity: "internal",
    canManage: true,
    mine: ["browse", "manage_permissions"],
    assignments: [{
      id: "a1", principal: { type: "everyone", id: null, name: "همهٔ کاربران" }, levelId: "l7", levelCode: "submit", levelName: "ثبت و شروع",
      effect: "allow", includeDescendants: false, grantedAt: "2026-11-01T10:00:00Z", grantedByName: "مدیر",
    }],
  }),
  "GET /permission-levels": () => [level("l2", "design", "طراحی"), level("l6", "read", "خواندن"), level("l7", "submit", "ثبت و شروع"), level("l50", "branch_clerks", "کارمندان شعبه", false)],
  "GET /permission-levels/catalog": () => [],
});

const hover = (el: Element) => act(async () => { el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
const tooltip = () => [...document.querySelectorAll<HTMLElement>(".ant-tooltip:not(.ant-tooltip-hidden)")].map((t) => t.textContent).join(" ");
const header = (root: ParentNode) => root.querySelector<HTMLElement>(".raval-page-header")!;
const permissionButtons = (root: ParentNode) => [...root.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "دسترسی‌ها");
const drawer = (title: string) => [...document.querySelectorAll<HTMLElement>(".ant-drawer")].find((d) => d.querySelector(".ant-drawer-title")?.textContent === title);

async function openRecords(f: FormSummary) {
  const calls = fakeApi(server(f));
  const page = await renderRoutes([{ path: "/forms/:id/records", element: <RecordsPage /> }], "/forms/f1/records");
  await waitFor(() => !!page.div.querySelector(".raval-page-header h4")?.textContent?.includes(f.title), "the records page");
  return { ...page, calls };
}

describe("a form's permissions on its records page", () => {
  it("are a button in the header for its manager, saying what they decide; the levels are named for a form", async () => {
    const page = await openRecords(form());
    expect(permissionButtons(header(page.div))).toHaveLength(1);
    await hover(permissionButtons(header(page.div))[0]);
    await waitFor(() => tooltip().includes("چه کسانی این فرم را ببینند، ثبت کنند یا مدیریت کنند"), "the tooltip");

    // the «…» menu keeps its entry
    await hover(header(page.div).querySelector(".anticon-more")!.closest("button")!);
    await waitFor(() => document.querySelectorAll(".ant-dropdown-menu-item").length > 0, "the «…» menu");
    expect([...document.querySelectorAll(".ant-dropdown-menu-item")].map((i) => i.textContent!.trim())).toContain("دسترسی‌ها");

    await click(permissionButtons(header(page.div))[0]);
    await waitFor(() => !!drawer("دسترسی‌های «درخواست وام»")?.querySelector('tr[data-row-key="a1"]'), "the permissions panel");
    expect(drawer("دسترسی‌های «درخواست وام»")!.querySelector('tr[data-row-key="a1"]')!.textContent).toContain("ثبت فرم (ثبت و شروع)");

    // adding a grant offers the same levels, named for a form; an administrator's own level keeps its name
    await click(button(drawer("دسترسی‌های «درخواست وام»")!, "افزودن دسترسی"));
    await waitFor(() => !!drawer("افزودن دسترسی")?.querySelector("form"), "the add form");
    const levelSelect = [...drawer("افزودن دسترسی")!.querySelectorAll(".ant-form-item")].find((i) => i.querySelector("label")?.textContent === "سطح دسترسی")!;
    await act(async () => { levelSelect.querySelector(".ant-select")!.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
    const options = () => [...document.querySelectorAll(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")].map((o) => o.textContent);
    await waitFor(() => options().length === 4, "the levels");
    expect(options()).toEqual(["طراحی فرم (طراحی)", "خواندن رکوردها (خواندن)", "ثبت فرم (ثبت و شروع)", "کارمندان شعبه"]);
    await page.unmount();
  });

  it("are a button for whoever may share the list too, and none for someone who only reads it", async () => {
    const sharer = await openRecords(form({ kind: "list", permissions: ["browse", "view", "share"] }));
    expect(permissionButtons(header(sharer.div))).toHaveLength(1);
    await hover(permissionButtons(header(sharer.div))[0]);
    await waitFor(() => tooltip().includes("چه کسانی این فهرست را ببینند، در آن ثبت کنند یا مدیریت کنند"), "the list's tooltip");
    await sharer.unmount();
    document.body.innerHTML = "";

    const reader = await openRecords(form({ permissions: ["browse", "view"] }));
    expect(permissionButtons(reader.div)).toHaveLength(0);
    await reader.unmount();
  });
});

describe("the workspace's forms list", () => {
  it("has the button on the rows whose permissions the person manages, opening the form's panel", async () => {
    const ws: Workspace = { id: "w1", securableId: "ws1", key: "credit", name: "اعتبارات", permissions: ["browse", "view"] };
    const calls = fakeApi({
      "GET /forms": () => [form(), form({ id: "f2", key: "guarantee", title: "ضمانت‌نامه", securableId: "s2", permissions: ["browse", "view", "add"] })],
      ...server(form()),
    });
    const page = await renderRoutes([{ path: "/", element: <WorkspaceForms ws={ws} /> }], "/");
    await waitFor(() => !!page.div.querySelector('tr[data-row-key="f2"]'), "the forms");
    const row = (id: string) => page.div.querySelector<HTMLElement>(`tr[data-row-key="${id}"]`)!;
    expect(permissionButtons(row("f1"))).toHaveLength(1);
    expect(permissionButtons(row("f2"))).toHaveLength(0);

    await click(permissionButtons(row("f1"))[0]);
    await waitFor(() => !!drawer("دسترسی‌های «درخواست وام»")?.querySelector('tr[data-row-key="a1"]'), "the permissions panel");
    // its fields are read for the row filters of a grant, as on the records page
    expect(calls.some((c) => c.path === "/forms/f1/fields")).toBe(true);
    await page.unmount();
  });
});
