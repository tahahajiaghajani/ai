// «گروه‌های من» (دسترسی و جانشینی): the groups a person owns, a tab each, over the members of the group chosen. Someone
// who is a direct member of two of them has a row in each, and the date chosen for one group's membership is saved to
// that group: a date waiting for the save before it, as the owner went to the other group's tab, was saved to the other
// group's membership (the tab's list took the first one's place, the person's row and its field kept), and a date chosen
// in the other tab waited behind the first group's save — dropped if it was the same date.
// Run: npx vitest run src/modules/admin/pages/OwnedGroups.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { faDigits } from "@/lib/persian";
import { fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";
import { OwnedGroups } from "./MyAccess";

/** Types into the input as keystrokes do, one character at a time. */
async function type(input: HTMLInputElement, text: string) {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
}
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });
const key = async (el: Element, k: string) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true })); });
const day = (n: number) => [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
  .find((d) => d.textContent === faDigits(n))!;

describe("a group owner's groups", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  /**
   * «تیم مالی» (g1) and «کمیتهٔ ریسک» (g2), both with سارا احمدی as a direct member (expiry ۱۴۰۵/۰۹/۱۲ and ۱۴۰۵/۱۲/۱۰).
   * The saves are held until the test answers them (true: taken, false: refused), the server applying a save as it is
   * answered. The second group's members are read first (kept by the page), then the first group's tab is chosen.
   */
  async function open() {
    const expiry: Record<string, string | null> = { g1: "2026-12-03T00:00:00Z", g2: "2027-03-01T00:00:00Z" };
    const saves: string[] = [];
    const answers: Array<(ok: boolean) => void> = [];
    const members = (g: string) => () => ({
      items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt: expiry[g], expired: false }],
      total: 1,
    });
    const save = (g: string) => async (body: any) => {
      saves.push(`${g} ${body.expiresAt}`);
      if (!(await new Promise<boolean>((r) => answers.push(r)))) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
      expiry[g] = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
      return {};
    };
    fakeApi({
      "GET /admin/groups/g1/members": members("g1"),
      "GET /admin/groups/g2/members": members("g2"),
      "PUT /admin/groups/g1/members/u2": save("g1"),
      "PUT /admin/groups/g2/members/u2": save("g2"),
    });
    const groups = [{ id: "g1", name: "تیم مالی", kind: "local" }, { id: "g2", name: "کمیتهٔ ریسک", kind: "local" }];
    const page = await renderRoutes([{ path: "/", element: <OwnedGroups groups={groups} /> }], "/");
    const expiryField = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']");
    const field = () => expiryField()!;
    const shows = (jalali: string) => waitFor(() => expiryField()?.value === faDigits(jalali), `the field showing ${jalali}`);
    const tab = async (name: string) => {
      const t = [...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab")].find((x) => x.textContent === name)!;
      await act(async () => { t.querySelector<HTMLElement>(".ant-tabs-tab-btn")!.click(); });
    };
    // the page's message of a refusal
    const refusals = vi.spyOn(message, "error");
    const answer = async (i: number, ok: boolean) => {
      await waitFor(() => answers.length > i, `save ${i + 1} on its way`);
      const before = refusals.mock.calls.length;
      await act(async () => { answers[i](ok); });
      if (!ok) await waitFor(() => refusals.mock.calls.length > before, "the refusal shown");
      await pause(50);
    };
    await shows("1405/09/12");
    await tab("کمیتهٔ ریسک");
    await shows("1405/12/10");
    await tab("تیم مالی");
    await shows("1405/09/12");
    // ۱۴۰۵/۰۹/۲۰ for «تیم مالی», a day picked with the keyboard after half a date: its save on its way
    await act(async () => { field().focus(); });
    await type(field(), "1405/1");
    await key(field(), "ArrowDown");
    await act(async () => { day(20).focus(); });
    await key(day(20), "Enter");
    await waitFor(() => saves.length > 0, "the save");
    expect(saves).toEqual(["g1 2026-12-11"]);
    return { page, field, shows, tab, saves, answer, expiry };
  }

  for (const first of ["taken", "refused"] as const)
    it(`saves a date waiting for the save before it to the group it was chosen for, the owner gone to the other group's tab (${first})`, async () => {
      const f = await open();
      await type(f.field(), "1405/10/25");                           // the next date, waiting for the first save's answer
      await key(f.field(), "Enter");
      await pause(200);
      expect(f.saves).toEqual(["g1 2026-12-11"]);
      await f.tab("کمیتهٔ ریسک");
      await f.shows("1405/12/10");
      await f.answer(0, first === "taken");
      await waitFor(() => f.saves.length > 1, "the waiting date's save");
      expect(f.saves, "saved to «تیم مالی», not to «کمیتهٔ ریسک»").toEqual(["g1 2026-12-11", "g1 2027-01-15"]);
      await f.answer(1, true);
      expect(f.expiry).toEqual({ g1: "2027-01-15T00:00:00Z", g2: "2027-03-01T00:00:00Z" });
      expect(f.field().value).toBe(faDigits("1405/12/10"));
      await f.tab("تیم مالی");
      await f.shows("1405/10/25");
      expect(f.saves).toEqual(["g1 2026-12-11", "g1 2027-01-15"]);
      await f.page.unmount();
    });

  it("saves a date chosen in the other group's tab at once, the first group's save still on its way: the same date too", async () => {
    const f = await open();
    await f.tab("کمیتهٔ ریسک");
    await f.shows("1405/12/10");
    await act(async () => { f.field().focus(); });
    await type(f.field(), "1405/09/20");                             // the date on its way for «تیم مالی»
    await key(f.field(), "Enter");
    await waitFor(() => f.saves.length > 1, "«کمیتهٔ ریسک»'s save");
    expect(f.saves).toEqual(["g1 2026-12-11", "g2 2026-12-11"]);
    await f.answer(1, true);
    await f.answer(0, true);
    expect(f.expiry).toEqual({ g1: "2026-12-11T00:00:00Z", g2: "2026-12-11T00:00:00Z" });
    await f.shows("1405/09/20");
    await f.page.unmount();
  });
});
