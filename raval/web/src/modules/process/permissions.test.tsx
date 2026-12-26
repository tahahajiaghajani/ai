// «دسترسی‌ها» of a process is a visible button (docs/spec/DEMO.md §5): on each row of the list a person manages the
// permissions of, and in the process page's header, its tooltip saying what they decide — and the «…» entry stays. The
// panel names the levels for a process («شروع فرایند»). Run: npx vitest run src/modules/process/permissions.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ProcessDetail, ProcessSummary } from "./api";
import { button, click, fakeApi, renderRoutes, waitFor } from "./testing";
import { ProcessList, ProcessPage } from "./ProcessesPage";

vi.mock("./CasesPage", () => ({ CasesPage: () => <p className="cases">پرونده‌ها</p> }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const summary = (over: Partial<ProcessSummary>): ProcessSummary => ({
  id: "p1", workspaceId: "w1", securableId: "s1", key: "leave", name: "درخواست مرخصی", status: "published", currentVersion: 1,
  updatedAt: "2026-12-01T08:00:00Z", permissions: ["browse", "start", "manage_permissions"], activeInstances: 2, ...over,
});

const detail = (over: Partial<ProcessDetail> = {}): ProcessDetail => ({
  ...summary({}), settings: {}, createdAt: "2026-11-01T08:00:00Z", versions: [], ...over,
});

/** The process's permissions: the panel's answers (a group starts it, a unit monitors its cases). */
const panelRoutes = {
  "GET /securables/s1/permissions": () => ({
    securable: { id: "s1", type: "process", inherits: false, title: "درخواست مرخصی", sensitivity: "internal" },
    effectiveSensitivity: "internal",
    canManage: true,
    mine: ["browse", "manage_permissions"],
    assignments: [
      { id: "a1", principal: { type: "group", id: "g1", name: "کارکنان" }, levelId: "l7", levelCode: "submit", levelName: "ثبت و شروع", effect: "allow",
        includeDescendants: false, grantedAt: "2026-11-01T10:00:00Z", grantedByName: "مدیر" },
      { id: "a2", principal: { type: "org_unit", id: "u1", name: "منابع انسانی" }, levelId: "l9", levelCode: "monitor", levelName: "ناظر", effect: "allow",
        includeDescendants: true, grantedAt: "2026-11-01T10:00:00Z", grantedByName: "مدیر" },
    ],
  }),
  "GET /permission-levels": () => [],
  "GET /permission-levels/catalog": () => [],
};

/** Hovers an element as a pointer does (AntD's tooltips and dropdowns open on mouseover). */
const hover = (el: Element) => act(async () => { el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
const tooltip = () => [...document.querySelectorAll<HTMLElement>(".ant-tooltip:not(.ant-tooltip-hidden)")].map((t) => t.textContent).join(" ");
const drawerTitle = () => document.querySelector(".ant-drawer-title")?.textContent;
const visibleButtons = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].filter((b) => b.textContent?.trim() === text);

describe("a process's permissions", () => {
  it("are a button on the rows whose permissions the person manages, saying what they decide", async () => {
    const calls = fakeApi({
      "GET /processes": () => [summary({}), summary({ id: "p2", securableId: "s2", key: "loan", name: "تسهیلات", permissions: ["browse", "start"] })],
      "GET /workspaces": () => [],
      ...panelRoutes,
    });
    const page = await renderRoutes([{ path: "/processes", element: <ProcessList /> }], "/processes");
    await waitFor(() => !!page.div.querySelector('tr[data-row-key="p2"]'), "the list");
    const row = (id: string) => page.div.querySelector<HTMLElement>(`tr[data-row-key="${id}"]`)!;
    expect(visibleButtons(row("p1"), "دسترسی‌ها")).toHaveLength(1);
    expect(visibleButtons(row("p2"), "دسترسی‌ها")).toHaveLength(0);

    await hover(button(row("p1"), "دسترسی‌ها"));
    await waitFor(() => tooltip().includes("چه کسانی این فرایند را ببینند، شروع کنند یا مدیریت کنند"), "the tooltip");

    await click(button(row("p1"), "دسترسی‌ها"));
    await waitFor(() => !!document.querySelector('.ant-drawer tr[data-row-key="a1"]'), "the permissions panel");
    expect(drawerTitle()).toBe("دسترسی‌های «درخواست مرخصی»");
    expect(calls.some((c) => c.path === "/securables/s1/permissions")).toBe(true);
    // the levels as a process names them, each with its own name
    expect(document.querySelector('.ant-drawer tr[data-row-key="a1"]')!.textContent).toContain("شروع فرایند (ثبت و شروع)");
    expect(document.querySelector('.ant-drawer tr[data-row-key="a2"]')!.textContent).toContain("نظارت بر پرونده‌ها (ناظر)");
    await page.unmount();
  });

  it("are a button in the process page's header, and still an entry of its «…» menu", async () => {
    fakeApi({ "GET /processes/p1": () => detail(), ...panelRoutes });
    const page = await renderRoutes([{ path: "/processes/:id", element: <ProcessPage /> }], "/processes/p1");
    await waitFor(() => !!page.div.querySelector(".cases"), "the process page");
    const header = page.div.querySelector<HTMLElement>(".raval-page-header")!;
    expect(visibleButtons(header, "دسترسی‌ها")).toHaveLength(1);

    await hover(header.querySelector(".anticon-more")!.closest("button")!);
    await waitFor(() => document.querySelectorAll(".ant-dropdown-menu-item").length > 0, "the «…» menu");
    expect([...document.querySelectorAll(".ant-dropdown-menu-item")].map((i) => i.textContent!.trim())).toContain("دسترسی‌ها");

    await click(button(header, "دسترسی‌ها"));
    await waitFor(() => !!document.querySelector('.ant-drawer tr[data-row-key="a1"]'), "the permissions panel");
    expect(drawerTitle()).toBe("دسترسی‌های «درخواست مرخصی»");
    await page.unmount();
  });

  it("are no button for someone who does not manage them (the «…» menu offers a request instead)", async () => {
    fakeApi({ "GET /processes/p1": () => detail({ permissions: ["browse", "start"] }) });
    const page = await renderRoutes([{ path: "/processes/:id", element: <ProcessPage /> }], "/processes/p1");
    await waitFor(() => !!page.div.querySelector(".cases"), "the process page");
    expect(visibleButtons(page.div, "دسترسی‌ها")).toHaveLength(0);
    await hover(page.div.querySelector(".raval-page-header .anticon-more")!.closest("button")!);
    await waitFor(() => document.querySelectorAll(".ant-dropdown-menu-item").length > 0, "the «…» menu");
    expect([...document.querySelectorAll(".ant-dropdown-menu-item")].map((i) => i.textContent!.trim())).toContain("درخواست دسترسی");
    await page.unmount();
  });
});
