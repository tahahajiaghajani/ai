// The signed-in frame's header: the person's menu opens from their avatar — their initials on the brand's tint, the name
// in its tooltip. Run: npx vitest run src/app/AppShell.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";
import { AppShell } from "./AppShell";
import { appConfig } from "./theme";

vi.mock("./modules", () => ({ allNav: () => [], NAV_GROUPS: [] }));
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
