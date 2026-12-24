// «ورود سریع (نسخهٔ نمایشی)» under the sign-in form (docs/spec/DEMO.md §3): nothing while demo mode is off (the server
// answers 404); on, the demo accounts as cards grouped by the workspaces they show up in, and one click signs in.
// Run: npx vitest run src/app/demo
import { afterEach, describe, expect, it, vi } from "vitest";
import { DemoQuickSignIn } from "./DemoQuickSignIn";
import type { DemoAccount, DemoInfo } from "./demo";
import { click, fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";

const account = (id: string, displayName: string, more: Partial<DemoAccount> = {}): DemoAccount => ({
  id, username: id, displayName, title: null, unit: null, roles: [], color: "#3b5bdb", hints: [], admin: false, ...more,
});

const demo: DemoInfo = {
  notice: "همهٔ نام‌ها و داده‌ها ساختگی‌اند.",
  accounts: [
    account("u-admin", "مدیر سامانه", { admin: true }),
    account("u-hr", "رضا کریمی", { title: "رئیس امور کارکنان", unit: "ادارهٔ امور کارکنان", hints: ["منابع انسانی", "اسناد"], roles: ["کارشناس منابع انسانی"] }),
    account("u-pm", "زهرا موسوی", { title: "مدیر پروژه", unit: "دفتر پروژه‌ها", hints: ["مدیریت پروژه"] }),
  ],
};

const cards = (root: ParentNode, name: string) =>
  [...root.querySelectorAll<HTMLButtonElement>("button.demo-account")].filter((b) => b.textContent?.includes(name));

describe("the quick sign-in of demo mode", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows nothing while demo mode is off", async () => {
    const calls = fakeApi({});
    const onDone = vi.fn();
    const page = await renderRoutes([{ path: "*", element: <DemoQuickSignIn onDone={onDone} /> }], "/");
    await waitFor(() => calls.some((c) => c.method === "GET" && c.path === "/auth/demo"), "the question");
    await waitFor(() => !page.client.isFetching(), "the answer");
    expect(page.div.textContent).toBe("");
    expect(page.div.querySelector("button")).toBeNull();
    await page.unmount();
  });

  it("groups the cards by workspace, the people without one last, and signs in with one click", async () => {
    const calls = fakeApi({ "GET /auth/demo": () => demo, "POST /auth/demo/signin": () => ({ status: "ok" }) });
    const onDone = vi.fn();
    const page = await renderRoutes([{ path: "*", element: <DemoQuickSignIn onDone={onDone} /> }], "/");
    await waitFor(() => !!page.div.querySelector("section"), "the quick sign-in");
    expect(page.div.textContent).toContain("ورود سریع (نسخهٔ نمایشی)");
    expect(page.div.textContent).toContain("همهٔ نام‌ها و داده‌ها ساختگی‌اند.");

    const groups = [...page.div.querySelectorAll<HTMLElement>("[role=group]")];
    expect(groups.map((g) => g.getAttribute("aria-label"))).toEqual(["اسناد", "مدیریت پروژه", "منابع انسانی", "سایر"]);
    // a person shows up in each of their workspaces, with title and unit
    expect(cards(page.div, "رضا کریمی")).toHaveLength(2);
    const hr = cards(groups[2], "رضا کریمی")[0];
    expect(hr.textContent).toContain("رئیس امور کارکنان");
    expect(hr.textContent).toContain("ادارهٔ امور کارکنان");
    expect(hr.getAttribute("title")).toBe("کارشناس منابع انسانی");
    expect(groups[3].textContent).toContain("مدیر سامانه");

    await click(cards(groups[1], "زهرا موسوی")[0]);
    await waitFor(() => onDone.mock.calls.length === 1, "the sign-in");
    expect(calls.filter((c) => c.method === "POST")).toEqual([expect.objectContaining({ path: "/auth/demo/signin", body: { userId: "u-pm" } })]);
    await page.unmount();
  });

  it("waits for one sign-in at a time and says why the server refused it", async () => {
    let answer!: (reply: unknown) => void;
    fakeApi({
      "GET /auth/demo": () => demo,
      "POST /auth/demo/signin": () => new Promise((resolve) => (answer = resolve)),
    });
    const onDone = vi.fn();
    const page = await renderRoutes([{ path: "*", element: <DemoQuickSignIn onDone={onDone} /> }], "/");
    await waitFor(() => !!page.div.querySelector("button.demo-account"), "the cards");

    await click(cards(page.div, "زهرا موسوی")[0]);
    await waitFor(() => answer !== undefined, "the request");
    expect(cards(page.div, "رضا کریمی").every((b) => b.disabled)).toBe(true);
    expect(cards(page.div, "زهرا موسوی")[0].className).toContain("loading");

    answer(problem(403, "network_not_allowed", "ورود از این نشانی شبکه مجاز نیست."));
    await waitFor(() => !!page.div.querySelector(".ant-alert-error"), "the refusal");
    expect(page.div.querySelector(".ant-alert-error")!.textContent).toContain("ورود از این نشانی شبکه مجاز نیست.");
    expect(onDone).not.toHaveBeenCalled();
    // the cards answer again
    expect(cards(page.div, "رضا کریمی").some((b) => b.disabled)).toBe(false);
    await page.unmount();
  });
});
