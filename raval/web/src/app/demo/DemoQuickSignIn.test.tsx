// «ورود سریع (نسخهٔ نمایشی)» under the sign-in form (docs/spec/DEMO.md §3): nothing while demo mode is off (the server
// answers 404); on, the demo accounts as cards — each person once, in the server's order, with tags of the workspaces they
// show up in and filter chips above them —, and one click signs in.
// Run: npx vitest run src/app/demo
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DemoQuickSignIn } from "./DemoQuickSignIn";
import type { DemoAccount, DemoInfo } from "./demo";
import { click, fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";

const account = (id: string, displayName: string, more: Partial<DemoAccount> = {}): DemoAccount => ({
  id, username: id, displayName, title: null, unit: null, roles: [], color: "#3b5bdb", hints: [], admin: false, ...more,
});

// in the server's order (the org chart's: the CEO first), which is not the names' order
const demo: DemoInfo = {
  notice: "نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند.",
  accounts: [
    account("u-ceo", "کامران رستگار", { title: "مدیرعامل", unit: "بانک نمونه", hints: ["منابع انسانی", "مدیریت پروژه"] }),
    account("u-admin", "مدیر سامانه", { admin: true, unit: "بانک نمونه" }),
    account("u-it", "سارا امینی", { admin: true, title: "راهبر فناوری", unit: "بانک نمونه" }),
    account("u-hr", "رضا کریمی", { title: "رئیس امور کارکنان", unit: "ادارهٔ امور کارکنان", hints: ["منابع انسانی", "اسناد"], roles: ["کارشناس منابع انسانی"] }),
    account("u-pm", "زهرا موسوی", { title: "مدیر پروژه", unit: "دفتر پروژه‌ها", hints: ["مدیریت پروژه"] }),
  ],
};

const cards = (root: ParentNode, name?: string) =>
  [...root.querySelectorAll<HTMLButtonElement>("button.demo-account")].filter((b) => !name || b.textContent?.includes(name));
const names = (root: ParentNode) => cards(root).map((b) => b.querySelector(".demo-account-name")!.textContent);
const chips = (root: ParentNode) => [...root.querySelectorAll<HTMLElement>(".demo-workspace-chips [role=radio]")];
const chip = (root: ParentNode, text: string) => chips(root).find((c) => c.textContent === text)!;
/** A key pressed on an element, inside act. */
const press = (el: HTMLElement, key: string) => act(async () => {
  el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true }));
});
const tags = (card: Element) => [...card.querySelectorAll(".demo-workspace-tags .ant-tag")].map((t) => t.textContent);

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

  it("lists each person once in the server's order with their workspaces, filters by a chip, and signs in with one click", async () => {
    const calls = fakeApi({ "GET /auth/demo": () => demo, "POST /auth/demo/signin": () => ({ status: "ok" }) });
    const onDone = vi.fn();
    const page = await renderRoutes([{ path: "*", element: <DemoQuickSignIn onDone={onDone} /> }], "/");
    await waitFor(() => !!page.div.querySelector("section"), "the quick sign-in");
    expect(page.div.textContent).toContain("ورود سریع (نسخهٔ نمایشی)");
    // the notice without the title it starts with
    expect(page.div.textContent).toContain("همهٔ نام‌ها و داده‌ها ساختگی‌اند.");
    expect(page.div.textContent).not.toContain("نسخهٔ نمایشی —");

    // everyone once, as the server ordered them; no groups
    expect(names(page.div)).toEqual(["کامران رستگار", "مدیر سامانه", "سارا امینی", "رضا کریمی", "زهرا موسوی"]);
    // the only group is the chips', a radio group named «فضای کاری»
    expect([...page.div.querySelectorAll("[role=group], [role=radiogroup]")].map((g) => `${g.getAttribute("role")}: ${g.getAttribute("aria-label")}`))
      .toEqual(["radiogroup: فضای کاری"]);
    expect(page.div.querySelector('[role=radiogroup][aria-label="فضای کاری"].demo-workspace-chips')).not.toBeNull();
    expect(page.div.querySelector("[role=checkbox]")).toBeNull();
    const hr = cards(page.div, "رضا کریمی")[0];
    expect(hr.textContent).toContain("رئیس امور کارکنان");
    expect(hr.textContent).toContain("ادارهٔ امور کارکنان");
    expect(hr.getAttribute("title")).toBe("کارشناس منابع انسانی");
    expect(tags(hr)).toEqual(["منابع انسانی", "اسناد"]);
    // a system administrator is tagged so, unless the name says it already
    expect(tags(cards(page.div, "سارا امینی")[0])).toEqual(["مدیر سامانه"]);
    expect(tags(cards(page.div, "مدیر سامانه")[0])).toEqual([]);
    // a workspace's tag keeps its colour on every card
    const colour = (card: Element, text: string) => [...card.querySelectorAll(".demo-workspace-tags .ant-tag")].find((t) => t.textContent === text)!.className;
    expect(colour(hr, "منابع انسانی")).toBe(colour(cards(page.div, "کامران رستگار")[0], "منابع انسانی"));
    expect(colour(hr, "منابع انسانی")).not.toBe(colour(hr, "اسناد"));

    // the chips: «همه» and the workspaces in the order the list brings them, one chosen at a time; one narrows the list,
    // chosen again it stays, «همه» lets go
    expect(chips(page.div).map((c) => c.textContent)).toEqual(["همه", "منابع انسانی", "مدیریت پروژه", "اسناد"]);
    expect(chip(page.div, "همه").getAttribute("aria-checked")).toBe("true");
    await click(chip(page.div, "مدیریت پروژه"));
    expect(names(page.div)).toEqual(["کامران رستگار", "زهرا موسوی"]);
    expect(chips(page.div).map((c) => c.getAttribute("aria-checked"))).toEqual(["false", "false", "true", "false"]);
    await click(chip(page.div, "اسناد"));
    expect(names(page.div)).toEqual(["رضا کریمی"]);
    await click(chip(page.div, "اسناد"));
    expect(names(page.div)).toEqual(["رضا کریمی"]);
    expect(chip(page.div, "اسناد").getAttribute("aria-checked")).toBe("true");
    await click(chip(page.div, "همه"));
    expect(names(page.div)).toHaveLength(5);
    expect(chip(page.div, "همه").getAttribute("aria-checked")).toBe("true");

    // from the keyboard: one tab stop, the chosen chip; Space on the chosen «همه» keeps it, ArrowLeft goes on to the next
    // chip (right to left) and Space chooses it
    expect(chips(page.div).filter((c) => c.tabIndex === 0)).toEqual([chip(page.div, "همه")]);
    await act(async () => chip(page.div, "همه").focus());
    await press(chip(page.div, "همه"), " ");
    expect(chip(page.div, "همه").getAttribute("aria-checked")).toBe("true");
    expect(names(page.div)).toHaveLength(5);
    await press(chip(page.div, "همه"), "ArrowLeft");
    expect(document.activeElement).toBe(chip(page.div, "منابع انسانی"));
    await press(chip(page.div, "منابع انسانی"), " ");
    expect(names(page.div)).toEqual(["کامران رستگار", "رضا کریمی"]);
    await click(chip(page.div, "مدیریت پروژه"));

    await click(cards(page.div, "زهرا موسوی")[0]);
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
