// The signed-in frame's header: the person's menu opens from their avatar — their initials on the brand's tint, the name
// in its tooltip. Run: npx vitest run src/app/AppShell.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";
import { AppShell } from "./AppShell";
import { appConfig } from "./theme";

vi.mock("./modules", () => ({ allNav: () => [], NAV_GROUPS: [] }));
vi.mock("./live", () => ({ useLiveEvent: () => {} }));
vi.mock("./GlobalSearch", () => ({ GlobalSearch: () => <div className="search-stub" /> }));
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

describe("the header", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("shows the person's initials, honorifics left out, on the brand's tint, with the name in a tooltip", async () => {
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
});
