// The signed-in frame's header: the person's menu opens from their avatar — their initials on the brand's tint, the name
// in its tooltip; and the side menu, headed by the brand's mark, a drawer on a phone.
// Run: npx vitest run src/app/AppShell.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";
import { AppShell, MENU_DRAWER_ID } from "./AppShell";
import { MARK_GLYPH } from "./Brand";
import { appConfig } from "./theme";

vi.mock("./modules", () => ({
  allNav: () => [
    { key: "home", path: "/", label: "خانه", group: "work" },
    { key: "kartable", path: "/kartable", label: "کارتابل", group: "work" },
    { key: "users", path: "/admin/users", label: "کاربران", group: "admin" },
  ],
  NAV_GROUPS: [{ key: "work", label: "کار من" }, { key: "admin", label: "مدیریت" }],
}));
vi.mock("./live", () => ({ useLiveEvent: () => {} }));
vi.mock("./GlobalSearch", () => ({ GlobalSearch: ({ compact }: { compact?: boolean }) => <div className="search-stub" data-compact={String(!!compact)} /> }));
vi.mock("./auth", () => ({
  useAuth: () => ({
    me: { user: { id: "u-ceo", username: "ceo", displayName: "دکتر کامران رستگار" }, org: { name: "بانک نمونه" }, app: { name: "روال" } },
    can: () => true,
    canAny: () => true,
    logout: () => {},
  }),
}));

/** The shell inside the app's ConfigProvider (its theme), as App.tsx renders it. */
const shell = [{ path: "*", element: <ConfigProvider {...appConfig}><AppShell /></ConfigProvider> }];
const header = () => document.querySelector<HTMLElement>(".ant-layout-header")!;

/** A window this wide, as AntD's breakpoints ask it (matchMedia). */
function screenWidth(width: number) {
  vi.stubGlobal("matchMedia", (media: string) => {
    const min = /min-width:\s*(\d+)px/.exec(media);
    const max = /max-width:\s*(\d+(?:\.\d+)?)px/.exec(media);
    const matches = (!min || width >= Number(min[1])) && (!max || width <= Number(max[1]));
    return { matches, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false };
  });
}

const demo = {
  notice: null,
  accounts: [{ id: "u-ceo", username: "ceo", displayName: "دکتر کامران رستگار", title: null, unit: null, roles: [], color: "#3b5bdb", hints: [], admin: false }],
};
const api = () => fakeApi({ "GET /notifications": () => ({ items: [], unread: 2 }), "GET /auth/demo": () => demo });

describe("the header", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("shows the person's initials, honorifics left out, on the brand's tint, with the name in a tooltip", async () => {
    screenWidth(1440);
    fakeApi({ "GET /notifications": () => ({ items: [], unread: 0 }), "GET /auth/demo": () => problem(404, "not_found", "نسخهٔ نمایشی روشن نیست.") });
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!header()?.querySelector(".raval-person-avatar"), "the avatar");
    const avatar = header().querySelector<HTMLElement>(".raval-person-avatar")!;
    expect(avatar.textContent).toBe("کر");
    expect(avatar.querySelector(".anticon-user")).toBeNull();
    // the theme's primary on its light tint (colorPrimary, colorPrimaryBg)
    expect(avatar.style.background).toContain("rgb(240, 245, 255)");
    expect(avatar.style.color).toBe("rgb(66, 99, 235)");
    // the name beside it is what a screen reader reads
    expect(avatar.getAttribute("aria-hidden")).toBe("true");

    await act(async () => {
      avatar.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
    });
    await waitFor(() => !!document.querySelector(".ant-tooltip"), "the tooltip");
    expect(document.querySelector(".ant-tooltip")!.textContent).toBe("دکتر کامران رستگار");
    await page.unmount();
  });

  it("on a wide screen shows the organisation, the name and «تغییر کاربر», and opens the person's menu from a button", async () => {
    screenWidth(1440);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!header()?.textContent?.includes("تغییر کاربر"), "the switcher");
    expect(header().textContent).toContain("بانک نمونه");
    expect(header().querySelector(".search-stub")!.getAttribute("data-compact")).toBe("false");
    const account = header().querySelector<HTMLButtonElement>("button.raval-account")!;
    expect(account.textContent).toBe("کردکتر کامران رستگار");
    await click(account);
    await waitFor(() => !!document.querySelector(".ant-dropdown-menu"), "the menu");
    expect(document.querySelector(".ant-dropdown-menu")!.textContent).toContain("حساب من");
    expect(document.querySelector(".ant-dropdown-menu")!.textContent).toContain("خروج");
    await page.unmount();
  });

  it("on a phone keeps the buttons and the search box only, the names in tooltips and for screen readers", async () => {
    screenWidth(390);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!header()?.querySelector(".demo-switch-button"), "the switcher");
    // the organisation's name, the person's name and «تغییر کاربر» would push the buttons off the screen
    expect(header().textContent).not.toContain("بانک نمونه");
    expect(header().textContent).not.toContain("تغییر کاربر");
    expect(header().textContent).not.toContain("دکتر کامران رستگار");
    expect(header().querySelector(".search-stub")!.getAttribute("data-compact")).toBe("true");
    // the switcher an icon of its own: the account's avatar beside it would read as a second one of the same
    const switcher = header().querySelector<HTMLButtonElement>(".demo-switch-button")!;
    expect(switcher.getAttribute("aria-label")).toBe("تغییر کاربر");
    expect(switcher.querySelector(".anticon-user-switch")).not.toBeNull();
    expect(switcher.querySelector(".raval-person-avatar")).toBeNull();
    const account = header().querySelector<HTMLButtonElement>("button.raval-account")!;
    expect(account.getAttribute("aria-label")).toBe("دکتر کامران رستگار");
    expect(account.textContent).toBe("کر");
    expect(header().querySelector("[aria-label='اعلان‌ها']")).not.toBeNull();
    // its list, nearly as wide as the screen, opens under it where AntD keeps it on the screen (bottomLeft runs off it)
    await click(switcher);
    await waitFor(() => !!document.querySelector(".ant-popover .demo-switcher"), "the list of people");
    expect(document.querySelector(".ant-popover")!.className).toContain("ant-popover-placement-bottom");
    expect(document.querySelector(".ant-popover")!.className).not.toContain("ant-popover-placement-bottomLeft");
    await page.unmount();
  });
});

describe("the side menu", () => {
  // jsdom lays nothing out, and AntD's focus trap brings the focus back only to elements it finds laid out (an offset
  // parent or a size): here an element in the document is
  const offsetParent = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "offsetParent")!;
  beforeEach(() => {
    Object.defineProperty(HTMLElement.prototype, "offsetParent", {
      configurable: true,
      get(this: HTMLElement) { return this.isConnected ? this.parentElement : null; },
    });
  });
  afterEach(() => {
    Object.defineProperty(HTMLElement.prototype, "offsetParent", offsetParent);
    vi.unstubAllGlobals();
  });

  const menuButton = () => header().querySelector<HTMLButtonElement>("button[aria-label='منو']")!;
  const drawer = () => document.querySelector<HTMLElement>(".raval-menu-drawer");
  const dialog = () => document.querySelector<HTMLElement>(`#${MENU_DRAWER_ID}`);
  const item = (root: ParentNode, text: string) =>
    [...root.querySelectorAll<HTMLElement>(".ant-menu-item")].find((i) => i.textContent?.trim() === text)!;
  const escape = () => act(async () => {
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", code: "Escape", bubbles: true, cancelable: true }));
  });
  // a Tab as the browser sends it, to the focused element; jsdom moves no focus for it, the page's own handling does
  const tab = (shiftKey = false) => act(async () => {
    (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent("keydown", { key: "Tab", code: "Tab", shiftKey, bubbles: true, cancelable: true }));
  });

  it("on a wide screen stays beside the page, and the header's button narrows it to a rail and back", async () => {
    screenWidth(1440);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!document.querySelector(".ant-layout-sider .ant-menu"), "the side menu");
    const sider = document.querySelector<HTMLElement>(".ant-layout-sider")!;
    expect(sider.className).not.toContain("ant-layout-sider-collapsed");
    expect(sider.textContent).toContain("کارتابل");
    expect(drawer()).toBeNull();
    // the button toggles the rail: no dialog is behind it
    expect(menuButton().getAttribute("aria-expanded")).toBeNull();
    expect(menuButton().getAttribute("aria-haspopup")).toBeNull();
    await click(menuButton());
    expect(sider.className).toContain("ant-layout-sider-collapsed");
    await click(menuButton());
    expect(sider.className).not.toContain("ant-layout-sider-collapsed");
    await click(item(sider, "کارتابل"));
    expect(page.router.state.location.pathname).toBe("/kartable");
    await page.unmount();
  });

  it("heads with the brand's mark beside the app's name — the mark hidden from screen readers, the name read on the rail too", async () => {
    screenWidth(1440);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!document.querySelector(".ant-layout-sider .raval-brand"), "the side menu's head");
    const brand = () => document.querySelector<HTMLElement>(".ant-layout-sider .raval-brand")!;
    const mark = brand().querySelector<HTMLElement>(".raval-logo")!;
    // the drawing of the «و» (Brand.tsx: the master's path), not the name's first letter
    expect(mark.getAttribute("aria-hidden")).toBe("true");
    expect(mark.querySelector("svg path")!.getAttribute("d")).toBe(MARK_GLYPH);
    expect(mark.textContent).toBe("");
    expect(mark.nextElementSibling!.textContent).toBe("روال");
    expect(brand().textContent).toBe("روال");
    // the rail keeps the mark; the name is there for screen readers only
    await click(menuButton());
    expect(document.querySelector(".ant-layout-sider")!.className).toContain("ant-layout-sider-collapsed");
    expect(brand().querySelector(".raval-logo[aria-hidden='true'] svg")).not.toBeNull();
    expect(brand().querySelector(".sr-only")!.textContent).toBe("روال");
    expect(brand().textContent).toBe("روال");
    await page.unmount();
  });

  it("on a tablet is the rail of icons it was", async () => {
    screenWidth(820);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!document.querySelector(".ant-layout-sider-collapsed"), "the rail");
    expect(drawer()).toBeNull();
    expect(menuButton().getAttribute("aria-expanded")).toBeNull();
    await page.unmount();
  });

  it("on a phone is a drawer from the right that keeps the focus, closes with Escape and gives the focus back", async () => {
    screenWidth(390);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!header()?.querySelector(".demo-switch-button"), "the header");
    // no rail taking a fifth of the screen
    expect(document.querySelector(".ant-layout-sider")).toBeNull();
    const button = menuButton();
    expect(button.getAttribute("aria-haspopup")).toBe("dialog");
    expect(button.getAttribute("aria-expanded")).toBe("false");
    expect(drawer()).toBeNull();

    await act(async () => { button.focus(); });
    await click(button);
    await waitFor(() => !!drawer()?.classList.contains("ant-drawer-open"), "the drawer");
    // from the start side of a right-to-left page, named in Persian, with the menu's groups and pages
    expect(drawer()!.className).toContain("ant-drawer-right");
    expect(dialog()!.getAttribute("role")).toBe("dialog");
    expect(dialog()!.getAttribute("aria-label")).toBe("منوی اصلی");
    expect(button.getAttribute("aria-expanded")).toBe("true");
    expect(button.getAttribute("aria-controls")).toBe(MENU_DRAWER_ID);
    expect(dialog()!.textContent).toContain("کار من");
    expect(item(dialog()!, "کارتابل")).toBeTruthy();
    expect(item(dialog()!, "خانه").className).toContain("ant-menu-item-selected");
    expect(dialog()!.querySelector("button[aria-label='بستن منو']")).not.toBeNull();

    // the focus goes to the page it is on, and stays in the drawer: moved outside, it comes back
    await waitFor(() => document.activeElement === item(dialog()!, "خانه"), "the focus on the current page's item");
    const bell = header().querySelector<HTMLButtonElement>("[aria-label='اعلان‌ها']")!;
    await act(async () => { bell.focus(); });
    expect(document.activeElement).not.toBe(bell);
    expect(dialog()!.contains(document.activeElement)).toBe(true);
    // Tab and Shift+Tab go round its two stops, the close button and the page it is on, past its end too (the drawer ends
    // the page: the browser's own Tab would leave it)
    const close = dialog()!.querySelector<HTMLButtonElement>("button[aria-label='بستن منو']")!;
    await act(async () => { item(dialog()!, "کارتابل").focus(); });
    await tab();
    expect(document.activeElement).toBe(close);
    await tab();
    expect(document.activeElement).toBe(item(dialog()!, "خانه"));
    await tab(true);
    expect(document.activeElement).toBe(close);
    await tab(true);
    expect(document.activeElement).toBe(item(dialog()!, "خانه"));

    await escape();
    await waitFor(() => button.getAttribute("aria-expanded") === "false", "the drawer closed");
    await waitFor(() => document.activeElement === button, "the focus back on the button");
    expect(drawer()!.classList.contains("ant-drawer-open")).toBe(false);
    await page.unmount();
  });

  it("on a phone closes when a page is chosen, and with its close button, the focus back on the header's button", async () => {
    screenWidth(390);
    api();
    const page = await renderRoutes(shell, "/");
    await waitFor(() => !!header()?.querySelector(".demo-switch-button"), "the header");
    const button = menuButton();
    // a tap: the button is not focused first
    await click(button);
    await waitFor(() => !!drawer()?.classList.contains("ant-drawer-open"), "the drawer");
    await click(item(dialog()!, "کارتابل"));
    expect(page.router.state.location.pathname).toBe("/kartable");
    await waitFor(() => button.getAttribute("aria-expanded") === "false", "the drawer closed");
    await waitFor(() => document.activeElement === button, "the focus back on the button");

    await click(button);
    await waitFor(() => !!drawer()?.classList.contains("ant-drawer-open"), "the drawer again");
    expect(item(dialog()!, "کارتابل").className).toContain("ant-menu-item-selected");
    await click(dialog()!.querySelector<HTMLButtonElement>("button[aria-label='بستن منو']")!);
    await waitFor(() => button.getAttribute("aria-expanded") === "false", "the drawer closed by its button");
    await waitFor(() => document.activeElement === button, "the focus back on the button");
    expect(page.router.state.location.pathname).toBe("/kartable");
    await page.unmount();
  });
});
