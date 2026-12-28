// «تغییر کاربر» in the header (docs/spec/DEMO.md §3): nothing while demo mode is off; on, the current person's avatar
// opens the list of the demo accounts — each person once, in the server's order, with their workspaces' tags —, narrowed
// by a search box and filter chips, and one click switches and starts the app over at "/".
// Run: npx vitest run src/app/demo
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DemoSwitcher } from "./DemoSwitcher";
import { demoNavigation, type DemoAccount, type DemoInfo } from "./demo";
import { click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

vi.mock("@/app/auth", () => ({
  useAuth: () => ({ me: { user: { id: "u-hr", username: "u-hr", displayName: "رضا کریمی" } } }),
}));

const account = (id: string, displayName: string, more: Partial<DemoAccount> = {}): DemoAccount => ({
  id, username: id, displayName, title: null, unit: null, roles: [], color: "#099268", hints: [], admin: false, ...more,
});

const demo: DemoInfo = {
  notice: null,
  accounts: [
    account("u-hr", "رضا کریمی", { title: "رئیس امور کارکنان", unit: "ادارهٔ امور کارکنان", hints: ["منابع انسانی"], color: "#c2255c" }),
    account("u-boss", "علی رئیسی", { title: "مسئول بایگانی", unit: "ادارهٔ اسناد", hints: ["اسناد"] }),
    account("u-pm", "زهرا موسوی", { title: "مدیر پروژه", unit: "دفتر پروژه‌ها", hints: ["مدیریت پروژه", "اسناد"] }),
  ],
};

/** Types into the search box inside act, so the list it filters is applied before the test looks. */
const search = (text: string) => act(async () => typeInto(document.querySelector<HTMLInputElement>(".demo-switcher input")!, text));

const chip = (text: string) => [...document.querySelectorAll<HTMLElement>(".demo-switcher .demo-workspace-chips [role=radio]")].find((c) => c.textContent === text)!;
const names = () => rows().map((b) => b.querySelector(".demo-account-name")!.firstChild!.textContent);

const opener = (root: ParentNode) => [...root.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent?.includes("تغییر کاربر"));
const rows = (name?: string) =>
  [...document.querySelectorAll<HTMLButtonElement>(".demo-switcher button.demo-account")].filter((b) => !name || b.textContent?.includes(name));

describe("switching between demo accounts", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows nothing while demo mode is off", async () => {
    const calls = fakeApi({});
    const page = await renderRoutes([{ path: "*", element: <DemoSwitcher /> }], "/");
    await waitFor(() => calls.some((c) => c.path === "/auth/demo"), "the question");
    await waitFor(() => !page.client.isFetching(), "the answer");
    expect(opener(page.div)).toBeUndefined();
    expect(page.div.textContent).toBe("");
    await page.unmount();
  });

  it("lists each person once, finds them however written or by workspace, and switches with one click", async () => {
    const startOver = vi.spyOn(demoNavigation, "startOver").mockImplementation(() => {});
    const calls = fakeApi({ "GET /auth/demo": () => demo, "POST /auth/demo/switch": () => ({ status: "ok" }) });
    const page = await renderRoutes([{ path: "*", element: <DemoSwitcher /> }], "/");
    await waitFor(() => !!opener(page.div), "the button");
    // the current person's avatar, as the app shows people everywhere (components/PersonAvatar): the brand's tint, not
    // the demo account's colour, and the name in its tooltip
    const avatar = opener(page.div)!.querySelector<HTMLElement>(".ant-avatar")!;
    expect(avatar.textContent).toBe("رک");
    expect(avatar.classList).toContain("raval-person-avatar");
    expect(avatar.style.background).not.toContain("rgb(194, 37, 92)");
    await act(async () => {
      avatar.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
    });
    await waitFor(() => !!document.querySelector(".ant-tooltip"), "the tooltip");
    expect(document.querySelector(".ant-tooltip")!.textContent).toBe("رضا کریمی");

    await click(opener(page.div)!);
    await waitFor(() => rows().length > 0, "the list");
    // everyone once, in the server's order; no groups
    expect(names()).toEqual(["رضا کریمی", "علی رئیسی", "زهرا موسوی"]);
    // the only group is the chips', a radio group named «فضای کاری»
    expect([...document.querySelectorAll(".demo-switcher [role=group], .demo-switcher [role=radiogroup]")].map((g) => `${g.getAttribute("role")}: ${g.getAttribute("aria-label")}`))
      .toEqual(["radiogroup: فضای کاری"]);
    expect(document.querySelector('.demo-switcher [role=radiogroup][aria-label="فضای کاری"].demo-workspace-chips')).not.toBeNull();
    expect(rows("علی رئیسی")[0].textContent).toContain("مسئول بایگانی · ادارهٔ اسناد");
    // her workspaces in the chips' order
    expect([...rows("زهرا موسوی")[0].querySelectorAll(".demo-workspace-tags .ant-tag")].map((t) => t.textContent)).toEqual(["اسناد", "مدیریت پروژه"]);
    // the current person is marked and cannot be chosen
    expect(rows("رضا کریمی")[0].textContent).toContain("شما");
    expect(rows("رضا کریمی")[0].disabled).toBe(true);

    // «مسؤول» finds «مسئول», by title; a unit finds its people
    await search("مسؤول");
    await waitFor(() => rows().length === 1, "the search");
    expect(rows()[0].textContent).toContain("علی رئیسی");
    await search("کسی دیگر");
    await waitFor(() => rows().length === 0, "no one");
    expect(document.querySelector(".demo-switcher")!.textContent).toContain("کسی پیدا نشد.");
    await search("پروژه");
    await waitFor(() => rows().length === 1, "the project people");
    expect(names()).toEqual(["زهرا موسوی"]);

    // the chips beside the search: a workspace narrows the list, and the search still applies within it
    await search("");
    await waitFor(() => rows().length === 3, "everyone again");
    expect([...document.querySelectorAll(".demo-switcher .demo-workspace-chips [role=radio]")].map((c) => c.textContent))
      .toEqual(["همه", "منابع انسانی", "اسناد", "مدیریت پروژه"]);
    await click(chip("اسناد"));
    expect(names()).toEqual(["علی رئیسی", "زهرا موسوی"]);
    // chosen again, it stays chosen
    await click(chip("اسناد"));
    expect(chip("اسناد").getAttribute("aria-checked")).toBe("true");
    expect(names()).toEqual(["علی رئیسی", "زهرا موسوی"]);
    await search("زهرا");
    await waitFor(() => rows().length === 1, "the search within the workspace");
    await search("رضا");
    await waitFor(() => rows().length === 0, "no one of that workspace");
    await search("");
    await click(chip("همه"));
    await waitFor(() => rows().length === 3, "everyone");

    await click(rows("زهرا موسوی")[0]);
    await waitFor(() => startOver.mock.calls.length === 1, "the new start");
    expect(calls.filter((c) => c.method === "POST")).toEqual([expect.objectContaining({ path: "/auth/demo/switch", body: { userId: "u-pm" } })]);
    await page.unmount();
  });

  it("stays as it is when the server refuses the switch, and says why", async () => {
    const startOver = vi.spyOn(demoNavigation, "startOver").mockImplementation(() => {});
    fakeApi({ "GET /auth/demo": () => demo, "POST /auth/demo/switch": () => problem(404, "not_found", "حساب نمایشی پیدا نشد.") });
    const page = await renderRoutes([{ path: "*", element: <DemoSwitcher /> }], "/");
    await waitFor(() => !!opener(page.div), "the button");
    await click(opener(page.div)!);
    await waitFor(() => rows().length > 0, "the list");
    await click(rows("علی رئیسی")[0]);
    await waitFor(() => !!document.querySelector(".demo-switcher .ant-alert-error"), "the refusal");
    expect(document.querySelector(".demo-switcher .ant-alert-error")!.textContent).toContain("حساب نمایشی پیدا نشد.");
    expect(startOver).not.toHaveBeenCalled();
    expect(rows("علی رئیسی")[0].disabled).toBe(false);
    await page.unmount();
  });
});
