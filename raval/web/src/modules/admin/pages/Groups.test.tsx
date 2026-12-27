// A group's members (گروه‌ها ← اعضا): a member's expiry is saved once it is chosen — the calendar closed or focus gone —
// not each whole date typed on the way (each was saved, and the list read back after it wrote that date over the text
// still being typed); a save the server refuses leaves the saved date in the field, and text the field refuses (a day
// its month lacks) saves nothing — not the whole date typed on the way to it. A day picked in the calendar after such
// text, or after half a date, is saved, once. A save refused right after typing (a day picked with the keyboard, Enter)
// shows the saved date at once, to someone still in the field. A save answered late, once the person has typed the next
// date — refused, or taken and the list read back with the date it saved — leaves that date in the field, and Enter or
// Tab saves it (it was written over, and nothing more was saved). A membership's saves go one at a time whichever field
// the date is chosen in: the field shown again (the group's drawer closed and opened again, the list searched or paged)
// while a save is on its way waits for it and shows the date the membership is to end with.
// Run: npx vitest run src/modules/admin/pages/Groups.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { recordsKept } from "@/components/JalaliDateInput";
import { faDigits } from "@/lib/persian";
import { click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import GroupsPage, { GroupMembers } from "./Groups";

// the groups page's drawer asks what the person may do: here, see the members (no other tab)
vi.mock("@/app/auth", () => ({ useAuth: () => ({ can: () => false, canAny: () => false }) }));

const group = { id: "g1", name: "تأییدکنندگان", kind: "local" };

/** Types into the input as keystrokes do, one character at a time. */
async function type(input: HTMLInputElement, text: string) {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
}
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });

const realSetTimeout = globalThis.setTimeout;                      // the timers' own, whatever spies on them later
let endPause = () => {};
/**
 * Holds the date picker's pause after each keystroke — while it lasts the picker shows no date it is given — until the
 * test ends it: what must happen within the pause is seen within it however slow the machine, not raced against 700 ms.
 * Only the picker's own timer is held (700 ms, the one that ends its typing); every other runs. Returns the end of it.
 */
function holdTypingPause() {
  const held: Array<() => void> = [];
  const spy = vi.spyOn(globalThis, "setTimeout").mockImplementation(((fn: any, ms?: number, ...args: any[]) => {
    if (ms === 700 && typeof fn === "function" && String(fn).includes("isTyping")) {
      held.push(() => fn(...args));
      return 0;
    }
    return realSetTimeout(fn, ms, ...args);
  }) as any);
  endPause = () => {
    spy.mockRestore();
    held.splice(0).forEach((end) => end());
    endPause = () => {};
  };
  return () => endPause();
}

describe("a group's members", () => {
  afterEach(() => {
    endPause();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("saves a member's expiry once it is chosen, not each date typed on the way, and keeps the saved one if refused", async () => {
    let expiresAt: string | null = "2026-12-03T00:00:00Z";
    let refuse = false;
    const saves: Array<string | null> = [];
    fakeApi({
      "GET /admin/groups/g1/members": () => ({
        items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt, expired: false }],
        total: 1,
      }),
      "PUT /admin/groups/g1/members/u2": (body) => {
        saves.push(body.expiresAt);
        if (refuse) return problem(400, "invalid", "تاریخ پذیرفته نیست.");
        expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
        return {};
      },
    });
    const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
    const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
    const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
    await waitFor(() => !!expiry(), "the member's row");
    expect(expiry().value).toBe(faDigits("1405/09/12"));

    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/11/28");                            // «۱۴۰۵/۱۱/۲» on the way is a whole date
    await pause(900);
    expect(saves).toEqual([]);
    expect(expiry().value).toBe(faDigits("1405/11/28"));
    await act(async () => { search().focus(); });                  // Tab: done
    await waitFor(() => saves.length > 0, "the save");
    expect(saves).toEqual(["2027-02-17"]);
    await waitFor(() => !!page.div.textContent?.includes(faDigits("1405/11/28")) && expiry().value === faDigits("1405/11/28"), "the list read back");

    refuse = true;
    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/12/05");
    await act(async () => { search().focus(); });
    await waitFor(() => saves.length > 1, "the second save");
    expect(saves).toEqual(["2027-02-17", "2027-02-24"]);
    await waitFor(() => expiry().value === faDigits("1405/11/28"), "the saved date back in the field");
    await page.unmount();
  });

  it("saves nothing for text the field refuses, nor the date typed on the way to it, and shows the saved date", async () => {
    const saves: Array<string | null> = [];
    fakeApi({
      "GET /admin/groups/g1/members": () => ({
        items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt: "2026-12-03T00:00:00Z", expired: false }],
        total: 1,
      }),
      "PUT /admin/groups/g1/members/u2": (body) => { saves.push(body.expiresAt); return {}; },
    });
    const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
    const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
    const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
    await waitFor(() => !!expiry(), "the member's row");

    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/12/30");                            // Esfand 1405 has 29 days; «۱۴۰۵/۱۲/۳» on the way is whole
    await act(async () => { search().focus(); });                  // Tab
    await pause(300);
    expect(saves).toEqual([]);
    expect(expiry().value).toBe(faDigits("1405/09/12"));

    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/07/31");                            // Mehr has 30; «۱۴۰۵/۰۷/۳» on the way
    const enter = new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true });
    await act(async () => { expiry().dispatchEvent(enter); });
    expect(enter.defaultPrevented).toBe(true);
    await pause(300);
    expect(saves).toEqual([]);
    expect(expiry().value).toBe(faDigits("1405/09/12"));
    await page.unmount();
  });

  it("saves a day picked in the calendar after half a date or text the field refuses, once", async () => {
    // The picker takes the day and closes the calendar in one click, before the input shows the day: the text still in
    // it made the field show the day and save nothing (half a date), or save nothing and show the saved date (refused).
    let expiresAt: string | null = "2026-12-03T00:00:00Z";
    const saves: Array<string | null> = [];
    fakeApi({
      "GET /admin/groups/g1/members": () => ({
        items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt, expired: false }],
        total: 1,
      }),
      "PUT /admin/groups/g1/members/u2": (body) => {
        saves.push(body.expiresAt);
        expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
        return {};
      },
    });
    const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
    const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
    const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
    /** A day of the month the calendar shows, pressed as a mouse does (the field keeps focus at the press). */
    const pick = (n: number) => act(async () => {
      const day = [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
        .find((d) => d.textContent === faDigits(n))!;
      day.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      day.click();
    });
    await waitFor(() => !!expiry(), "the member's row");

    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/1");                                // half a date: the calendar stays on Azar 1405
    await pick(20);
    await waitFor(() => saves.length > 0, "the save");
    expect(saves).toEqual(["2026-12-11"]);
    await waitFor(() => expiry().value === faDigits("1405/09/20"), "the list read back");
    await act(async () => { search().focus(); });                  // Tab: nothing more
    await pause(300);
    expect(saves).toEqual(["2026-12-11"]);

    await act(async () => { expiry().focus(); });
    await type(expiry(), "1405/12/30");                            // «۱۴۰۵/۱۲/۳» on the way; the calendar on ۱۴۰۶/۰۱/۰۱
    await pick(20);
    await waitFor(() => saves.length > 1, "the second save");
    expect(saves).toEqual(["2026-12-11", "2027-04-09"]);
    await waitFor(() => expiry().value === faDigits("1406/01/20"), "the list read back");
    await act(async () => { search().focus(); });
    await pause(300);
    expect(saves).toEqual(["2026-12-11", "2027-04-09"]);
    await page.unmount();
  });

  it("shows the saved date at once when a save chosen with the keyboard right after typing is refused, focus kept", async () => {
    // A day picked with Enter or Space, or Enter on a whole date, right after typing: within the pause the picker gives
    // each keystroke it shows no date it is given, and the field, which the person had not left, kept the date refused
    // (the day picked, the date typed) until they left it — as if it had been saved.
    let expiresAt: string | null = "2026-12-03T00:00:00Z";
    let refuse = true;
    const saves: Array<string | null> = [];
    fakeApi({
      "GET /admin/groups/g1/members": () => ({
        items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt, expired: false }],
        total: 1,
      }),
      "PUT /admin/groups/g1/members/u2": (body) => {
        saves.push(body.expiresAt);
        if (refuse) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
        expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
        return {};
      },
    });
    const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
    const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
    const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
    const key = async (el: Element, k: string) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true })); });
    const day = (n: number) => [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
      .find((d) => d.textContent === faDigits(n))!;
    await waitFor(() => !!expiry(), "the member's row");

    const ways: Array<[text: string, how: "Enter" | "Space" | "Enter on the text", chosen: string, shows: string]> = [
      ["1405/1", "Enter", "2026-12-11", "1405/09/20"],               // half a date: the calendar on Azar 1405
      ["1405/12/30", "Space", "2027-04-09", "1406/01/20"],           // refused: the calendar on the picker's ۱۴۰۶/۰۱/۰۱
      ["1405/10/20", "Enter on the text", "2027-01-10", "1405/10/20"],
    ];
    for (const [text, how, chosen] of ways) {
      const before = saves.length;
      const resume = holdTypingPause();
      await act(async () => { expiry().focus(); });
      await type(expiry(), text);
      if (how === "Enter on the text") await key(expiry(), "Enter");
      else {
        await key(expiry(), "ArrowDown");
        await act(async () => { day(20).focus(); });
        await key(day(20), how === "Enter" ? "Enter" : " ");
      }
      await waitFor(() => saves.length > before, "the save");
      expect(saves.slice(before)).toEqual([chosen]);
      // the saved date within the picker's pause (held until now: at once, not once the pause is over), and the person
      // still in the field
      await waitFor(() => expiry().value === faDigits("1405/09/12"), `the saved date back after ${how}, the picker's pause not over`);
      expect(document.activeElement).toBe(expiry());
      resume();
      await pause(800);
      expect(expiry().value).toBe(faDigits("1405/09/12"));
      await act(async () => { search().focus(); });                // leaving saves nothing more
      await pause(200);
      expect(saves.slice(before)).toEqual([chosen]);
    }

    // accepted, the same ways: one save with the date chosen, which the field shows
    refuse = false;
    for (const [text, how, chosen, shows] of ways) {
      const before = saves.length;
      await act(async () => { expiry().focus(); });
      await type(expiry(), text);
      if (how === "Enter on the text") await key(expiry(), "Enter");
      else {
        await key(expiry(), "ArrowDown");
        await act(async () => { day(20).focus(); });
        await key(day(20), how === "Enter" ? "Enter" : " ");
      }
      await waitFor(() => saves.length > before, "the save");
      await waitFor(() => !!page.div.textContent?.includes(faDigits(shows)), "the list read back");
      expect(saves.slice(before)).toEqual([chosen]);
      expect(expiry().value).toBe(faDigits(shows));
      expect(document.activeElement).toBe(expiry());
      await act(async () => { search().focus(); });
      await pause(200);
      expect(saves.slice(before)).toEqual([chosen]);
    }
    await page.unmount();
  });

  // A save answered late: the person picked a date, and typed the next while its save was on its way. A refusal wrote
  // the saved date over the one typed (once the picker's pause was over), and so did the list read back once the save
  // was taken, with the date it saved; Enter or Tab then saved nothing.
  describe("a save answered once the next date is typed", () => {
    async function open(first: "refused" | "taken") {
      let expiresAt: string | null = "2026-12-03T00:00:00Z";
      const saves: Array<string | null> = [];
      const answers: Array<(ok: boolean) => void> = [];
      fakeApi({
        "GET /admin/groups/g1/members": () => ({
          items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt, expired: false }],
          total: 1,
        }),
        "PUT /admin/groups/g1/members/u2": async (body) => {
          saves.push(body.expiresAt);
          if (!(await new Promise<boolean>((r) => answers.push(r)))) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
          expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
          return {};
        },
      });
      const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
      const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
      const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
      const key = async (el: Element, k: string) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true })); });
      const day = (n: number) => [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
        .find((d) => d.textContent === faDigits(n))!;
      // the page's message of a refusal (its static message renders once a file, into the first test's page)
      const refusals = vi.spyOn(message, "error");
      const answer = async (i: number, ok: boolean) => {
        await waitFor(() => answers.length > i, `save ${i + 1} on its way`);
        const before = refusals.mock.calls.length;
        await act(async () => { answers[i](ok); });
        if (!ok) await waitFor(() => refusals.mock.calls.length > before, "the refusal shown");
        await pause(50);
      };
      await waitFor(() => !!expiry(), "the member's row");
      // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard after half a date: its save on its way, the person still in the field
      await act(async () => { expiry().focus(); });
      await type(expiry(), "1405/1");
      await key(expiry(), "ArrowDown");
      await act(async () => { day(20).focus(); });
      await key(day(20), "Enter");
      await waitFor(() => saves.length > 0, "the save");
      expect(saves).toEqual(["2026-12-11"]);
      expect(document.activeElement).toBe(expiry());
      // the next date typed over it, the picker's pause over, then the first save refused — or taken, and the list read
      // back with the date it saved
      await type(expiry(), "1405/10/25");
      await pause(800);
      await answer(0, first === "taken");
      if (first === "taken") await waitFor(() => !!page.div.textContent?.includes(faDigits("1405/09/20")), "the list read back");
      expect(expiry().value, "the date typed, not the saved one written over it").toBe(faDigits("1405/10/25"));
      expect(document.activeElement).toBe(expiry());
      await pause(900);
      expect(expiry().value).toBe(faDigits("1405/10/25"));
      return { page, expiry, search, key, saves, answer };
    }

    for (const first of ["refused", "taken"] as const)
      for (const done of ["Enter", "Tab"] as const)
        it(`keeps the date typed in the field as the save before it is ${first}, and ${done} saves it`, async () => {
          const f = await open(first);
          if (done === "Enter") await f.key(f.expiry(), "Enter");
          else await act(async () => { f.search().focus(); });
          await waitFor(() => f.saves.length > 1, "the second save");
          expect(f.saves).toEqual(["2026-12-11", "2027-01-15"]);
          await f.answer(1, true);
          await waitFor(() => !!f.page.div.textContent?.includes(faDigits("1405/10/25")), "the list read back");
          expect(f.expiry().value).toBe(faDigits("1405/10/25"));
          await act(async () => { f.search().focus(); });              // leaving saves nothing more
          await pause(200);
          expect(f.saves).toEqual(["2026-12-11", "2027-01-15"]);
          await f.page.unmount();
        });

    it("saves the date refused again when it is typed again", async () => {
      const f = await open("refused");
      await type(f.expiry(), "1405/09/20");
      await f.key(f.expiry(), "Enter");
      await waitFor(() => f.saves.length > 1, "the second save");
      expect(f.saves).toEqual(["2026-12-11", "2026-12-11"]);
      await f.answer(1, true);
      await waitFor(() => !!f.page.div.textContent?.includes(faDigits("1405/09/20")), "the list read back");
      expect(f.expiry().value).toBe(faDigits("1405/09/20"));
      await f.page.unmount();
    });
  });

  // One save on its way at a time: a date chosen while the save before is on its way was saved at once too, and the
  // server could apply the two in the other order — keeping the first while the field showed the second. It now waits
  // for the answer, and of the dates chosen meanwhile only the newest is saved. Half a date typed while a save is on its
  // way stays as that save is refused (the saved date was written over it once the picker's pause was over).
  describe("one save on its way at a time", () => {
    async function open() {
      let expiresAt: string | null = "2026-12-03T00:00:00Z";
      const saves: Array<string | null> = [];
      const answers: Array<(ok: boolean) => void> = [];
      fakeApi({
        "GET /admin/groups/g1/members": () => ({
          items: [{ userId: "u2", displayName: "سارا احمدی", username: "s.ahmadi", orgUnitName: "حسابداری", direct: true, source: "local", expiresAt, expired: false }],
          total: 1,
        }),
        // the server applies a save as it answers it, in the order the test answers them
        "PUT /admin/groups/g1/members/u2": async (body) => {
          saves.push(body.expiresAt);
          if (!(await new Promise<boolean>((r) => answers.push(r)))) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
          expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
          return {};
        },
      });
      const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
      const expiry = () => page.div.querySelector<HTMLInputElement>("input[placeholder='تغییر انقضا']")!;
      const search = () => page.div.querySelector<HTMLInputElement>(".ant-input-search input")!;
      const key = async (el: Element, k: string) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true })); });
      const day = (n: number) => [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
        .find((d) => d.textContent === faDigits(n))!;
      const refusals = vi.spyOn(message, "error");
      const answer = async (i: number, ok: boolean) => {
        await waitFor(() => answers.length > i, `save ${i + 1} on its way`);
        const before = refusals.mock.calls.length;
        await act(async () => { answers[i](ok); });
        if (!ok) await waitFor(() => refusals.mock.calls.length > before, "the refusal shown");
        await pause(50);
      };
      const server = () => expiresAt?.slice(0, 10) ?? null;
      const listed = (jalali: string) => waitFor(() => !!page.div.querySelector("tbody")?.textContent?.includes(faDigits(jalali)), `${jalali} listed`);
      await waitFor(() => !!expiry(), "the member's row");
      // ۱۴۰۵/۰۹/۲۰, a day picked with the keyboard after half a date: its save on its way, the person still in the field
      await act(async () => { expiry().focus(); });
      await type(expiry(), "1405/1");
      await key(expiry(), "ArrowDown");
      await act(async () => { day(20).focus(); });
      await key(day(20), "Enter");
      await waitFor(() => saves.length > 0, "the save");
      expect(saves).toEqual(["2026-12-11"]);
      expect(document.activeElement).toBe(expiry());
      return { page, expiry, search, key, saves, answer, server, listed };
    }

    for (const first of ["taken", "refused"] as const)
      it(`saves a date chosen while the save before is on its way once that save is ${first}, only the newest`, async () => {
        const f = await open();
        await type(f.expiry(), "1405/10/25");
        await f.key(f.expiry(), "Enter");
        await type(f.expiry(), "1405/11/05");
        await f.key(f.expiry(), "Enter");
        await pause(300);
        expect(f.saves, "nothing more while the first save is on its way").toEqual(["2026-12-11"]);
        await f.answer(0, first === "taken");
        await waitFor(() => f.saves.length > 1, "the next save");
        expect(f.saves).toEqual(["2026-12-11", "2027-01-25"]);
        expect(f.server()).toBe(first === "taken" ? "2026-12-11" : "2026-12-03");
        expect(f.expiry().value).toBe(faDigits("1405/11/05"));
        await f.answer(1, true);
        await f.listed("1405/11/05");
        expect(f.server()).toBe("2027-01-25");                       // the server and the field agree
        expect(f.expiry().value).toBe(faDigits("1405/11/05"));
        await act(async () => { f.search().focus(); });              // leaving saves nothing more
        await pause(200);
        expect(f.saves).toEqual(["2026-12-11", "2027-01-25"]);
        await f.page.unmount();
      });

    it("keeps half a date typed while the save before is on its way as that save is refused; Enter saves the date completed", async () => {
      const f = await open();
      await type(f.expiry(), "1405/1");
      await pause(800);                                              // the picker's pause over
      await f.answer(0, false);
      expect(f.expiry().value, "half a date, not the saved date written over it").toBe(faDigits("1405/1"));
      await pause(900);
      expect(f.expiry().value).toBe(faDigits("1405/1"));
      expect(document.activeElement).toBe(f.expiry());
      await type(f.expiry(), "1405/10/25");
      await f.key(f.expiry(), "Enter");
      await waitFor(() => f.saves.length > 1, "the second save");
      expect(f.saves).toEqual(["2026-12-11", "2027-01-15"]);
      await f.answer(1, true);
      await f.listed("1405/10/25");
      expect(f.expiry().value).toBe(faDigits("1405/10/25"));
      await f.page.unmount();
    });

    it("keeps half a date typed while the save before is on its way as that save is refused; text the field refuses then gives back the saved date", async () => {
      const f = await open();
      await type(f.expiry(), "1405/1");
      await pause(800);
      await f.answer(0, false);
      expect(f.expiry().value).toBe(faDigits("1405/1"));
      await type(f.expiry(), "1405/12/30");                          // Esfand 1405 has 29 days
      await act(async () => { f.search().focus(); });
      await pause(300);
      expect(f.expiry().value).toBe(faDigits("1405/09/12"));
      expect(f.saves).toEqual(["2026-12-11"]);
      await f.page.unmount();
    });
  });
  // V11-1 and V11-2. A member's row shown again — the group's drawer closed and opened again, the list searched or
  // paged — while a save of the membership is on its way is a new field: a date waiting in the field gone was saved
  // after a newer one chosen in the new field, and with nothing waiting the newer one went at once, beside the save on
  // its way; the server kept whichever it applied last. The membership's saves go one at a time, the newest date last.
  describe("a membership's dates chosen in the field shown again while a save is on its way", () => {
    type Again = "the drawer closed and opened again" | "the list searched" | "the list paged";
    type Order = "in the order they arrived" | "the newest first";
    let serial = 0;
    /**
     * A group's members (a group of its own each test), in its drawer on the groups page or on their own: 60 of them, 50
     * a page (سارا احمدی on the first, رضا کریمی on the second). Her saves are held until the test answers them, the
     * server applying a save as it is answered. A (۱۴۰۵/۰۹/۲۰, a day picked with the keyboard after half a date) is on
     * its way.
     */
    async function open(again: Again) {
      const g = { ...group, id: `gv${++serial}` };
      let expiresAt: string | null = "2026-12-03T00:00:00Z";
      const saves: Array<string | null> = [];
      const answers: Array<(ok: boolean) => void> = [];
      const member = (userId: string, displayName: string, expiry: string | null) =>
        ({ userId, displayName, username: userId, orgUnitName: "حسابداری", direct: true, source: "local", expiresAt: expiry, expired: false });
      fakeApi({
        "GET /admin/groups": () => ({ items: [{ ...g, directMembers: 60, childGroups: 0, parentGroups: 0, grants: 0, owners: "" }], total: 1 }),
        [`GET /admin/groups/${g.id}`]: () => ({ ...g, effectiveMembers: 60 }),
        [`GET /admin/groups/${g.id}/members`]: (_, query) => ({
          items: query.get("page") === "2" ? [member("u3", "رضا کریمی", null)] : [member("u2", "سارا احمدی", expiresAt)],
          total: 60,
        }),
        [`PUT /admin/groups/${g.id}/members/u2`]: async (body) => {
          saves.push(body.expiresAt);
          if (!(await new Promise<boolean>((r) => answers.push(r)))) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
          expiresAt = body.expiresAt ? `${body.expiresAt}T00:00:00Z` : null;
          return {};
        },
      });
      const drawer = again === "the drawer closed and opened again";
      const page = drawer
        ? await renderRoutes([{ path: "/", element: <GroupsPage /> }], `/?group=${g.id}`)
        : await renderRoutes([{ path: "/", element: <GroupMembers group={g} /> }], "/");
      // her field (the drawer is drawn at the end of the page)
      const expiry = () => document.querySelector<HTMLInputElement>("tr[data-row-key='u2'] input[placeholder='تغییر انقضا']");
      const field = () => expiry()!;
      const shows = (jalali: string) => waitFor(() => expiry()?.value === faDigits(jalali), `the field showing ${jalali}`);
      const key = async (el: Element, k: string) => act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true })); });
      const day = (n: number) => [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
        .find((d) => d.textContent === faDigits(n))!;
      const refusals = vi.spyOn(message, "error");
      const answer = async (i: number, ok: boolean) => {
        await waitFor(() => answers.length > i, `save ${i + 1} on its way`);
        const before = refusals.mock.calls.length;
        await act(async () => { answers[i](ok); });
        if (!ok) await waitFor(() => refusals.mock.calls.length > before, "the refusal shown");
        await pause(50);
      };
      /** Answers the saves held as they come, the oldest first or the newest first, taken, until none is left. */
      const answerAll = async (order: Order) => {
        const done = new Set<number>();
        for (;;) {
          await pause(300);
          const held = saves.map((_, i) => i).filter((i) => !done.has(i));
          if (!held.length) return;
          const i = order === "the newest first" ? held.at(-1)! : held[0];
          done.add(i);
          await answer(i, true);
        }
      };
      /** A date typed in her field and Enter. */
      const choose = async (jalali: string) => {
        await act(async () => { field().focus(); });
        await type(field(), jalali);
        await key(field(), "Enter");
        await pause(300);
      };
      /** The person leaves the field, and the page shows her row again: a new field. */
      const showAgain = async () => {
        const before = field();
        await act(async () => { (document.activeElement as HTMLElement)?.blur(); });
        if (drawer) {
          await click(document.querySelector<HTMLElement>(".ant-drawer-close")!);
          await waitFor(() => !expiry(), "the drawer closed");
          await click(page.div.querySelector<HTMLElement>(`tr[data-row-key='${g.id}']`)!);
        } else if (again === "the list searched") {
          await act(async () => { typeInto(document.querySelector<HTMLInputElement>(".ant-input-search input")!, "سارا"); });
          await click(document.querySelector<HTMLElement>(".ant-input-search-btn")!);
        } else {
          await click(document.querySelector<HTMLElement>(".ant-pagination-item-2 a")!);
          await waitFor(() => !!document.querySelector("tr[data-row-key='u3']"), "the second page");
          await click(document.querySelector<HTMLElement>(".ant-pagination-item-1 a")!);
        }
        await waitFor(() => !!expiry() && expiry() !== before, "her field shown again");
        await pause(100);
      };
      await waitFor(() => !!expiry(), "her row");
      expect(field().value).toBe(faDigits("1405/09/12"));
      await act(async () => { field().focus(); });
      await type(field(), "1405/1");
      await key(field(), "ArrowDown");
      await act(async () => { day(20).focus(); });
      await key(day(20), "Enter");
      await waitFor(() => saves.length > 0, "the save");
      expect(saves).toEqual(["2026-12-11"]);
      return { page, field, shows, saves, answer, answerAll, choose, showAgain, server: () => expiresAt?.slice(0, 10) ?? null };
    }

    const waiting: Array<[Again, Order]> = [
      ["the drawer closed and opened again", "in the order they arrived"],
      ["the drawer closed and opened again", "the newest first"],
      ["the list searched", "in the order they arrived"],
      ["the list paged", "the newest first"],
    ];
    for (const [again, order] of waiting)
      it(`${again}: saves C, chosen in the field shown again, in place of B waiting in the field gone, once A is answered (${order})`, async () => {
        const f = await open(again);
        await f.choose("1405/10/25");                                        // B, waiting for A's answer
        expect(f.saves).toEqual(["2026-12-11"]);
        await f.showAgain();
        expect.soft(f.field().value, "B, the date the membership is to end with").toBe(faDigits("1405/10/25"));
        await f.choose("1405/11/05");                                        // C
        expect.soft(f.saves, "C waits for A's answer").toEqual(["2026-12-11"]);
        await f.answerAll(order);
        expect(f.server(), "the server keeps C, the newest date chosen").toBe("2027-01-25");
        expect(f.saves, "B never saved, nothing twice").toEqual(["2026-12-11", "2027-01-25"]);
        await f.shows("1405/11/05");
        expect(recordsKept().saving, "nothing kept once the saves are answered").toEqual([]);
        await f.page.unmount();
        expect(recordsKept()).toEqual({ saving: [], shown: [] });
      });

    const nothingWaiting: Array<[Again, Order]> = [
      ["the drawer closed and opened again", "in the order they arrived"],
      ["the drawer closed and opened again", "the newest first"],
      ["the list searched", "the newest first"],
      ["the list paged", "in the order they arrived"],
    ];
    for (const [again, order] of nothingWaiting)
      it(`${again}: saves C, chosen in the field shown again with nothing waiting, after A's save and not beside it (${order})`, async () => {
        const f = await open(again);
        await f.showAgain();
        expect.soft(f.field().value, "A, being saved").toBe(faDigits("1405/09/20"));
        await f.choose("1405/11/05");                                        // C
        expect.soft(f.saves, "C waits for A's answer").toEqual(["2026-12-11"]);
        await f.answerAll(order);
        expect(f.server(), "the server keeps C").toBe("2027-01-25");
        expect(f.saves).toEqual(["2026-12-11", "2027-01-25"]);
        await f.shows("1405/11/05");
        expect(recordsKept().saving).toEqual([]);
        await f.page.unmount();
      });

    const refused: Array<[Again, "taken" | "refused"]> = [["the drawer closed and opened again", "taken"], ["the list paged", "refused"]];
    for (const [again, second] of refused)
      it(`${again}: saves B, waiting in the field gone, once A is refused; the field shown again shows B, then what the server holds as B is ${second}`, async () => {
        const f = await open(again);
        await f.choose("1405/10/25");                                        // B, waiting for A's answer
        await f.showAgain();
        expect.soft(f.field().value, "B, the date the membership is to end with").toBe(faDigits("1405/10/25"));
        await f.answer(0, false);                                            // A refused: B goes
        await waitFor(() => f.saves.length > 1, "B's save");
        expect(f.saves).toEqual(["2026-12-11", "2027-01-15"]);
        expect.soft(f.field().value, "B, being saved").toBe(faDigits("1405/10/25"));
        await f.answer(1, second === "taken");
        expect(f.server()).toBe(second === "taken" ? "2027-01-15" : "2026-12-03");
        await f.shows(second === "taken" ? "1405/10/25" : "1405/09/12");
        await pause(300);
        expect(f.saves).toHaveLength(2);
        expect(recordsKept().saving).toEqual([]);
        await f.page.unmount();
      });

    it("saves another member's date at once while one member's save is on its way: each membership's saves are its own", async () => {
      const expiry: Record<string, string | null> = { u2: "2026-12-03T00:00:00Z", u4: "2027-03-01T00:00:00Z" };
      const saves: string[] = [];
      const answers: Array<(ok: boolean) => void> = [];
      const put = (u: string) => async (body: any) => {
        saves.push(`${u} ${body.expiresAt}`);
        if (!(await new Promise<boolean>((r) => answers.push(r)))) return problem(409, "conflict", "عضویت در این فاصله تغییر کرده است.");
        expiry[u] = `${body.expiresAt}T00:00:00Z`;
        return {};
      };
      fakeApi({
        "GET /admin/groups/g1/members": () => ({
          items: [["u2", "سارا احمدی"], ["u4", "مریم رضایی"]].map(([userId, displayName]) =>
            ({ userId, displayName, username: userId, orgUnitName: "حسابداری", direct: true, source: "local", expiresAt: expiry[userId], expired: false })),
          total: 2,
        }),
        "PUT /admin/groups/g1/members/u2": put("u2"),
        "PUT /admin/groups/g1/members/u4": put("u4"),
      });
      const page = await renderRoutes([{ path: "/", element: <GroupMembers group={group} /> }], "/");
      const field = (u: string) => page.div.querySelector<HTMLInputElement>(`tr[data-row-key='${u}'] input[placeholder='تغییر انقضا']`)!;
      const enter = async (u: string, jalali: string) => {
        await act(async () => { field(u).focus(); });
        await type(field(u), jalali);
        await act(async () => { field(u).dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true })); });
        await pause(300);
      };
      await waitFor(() => !!field("u2") && !!field("u4"), "the members' rows");
      await enter("u2", "1405/09/20");
      await enter("u4", "1405/12/20");
      expect(saves, "the second membership's save at once").toEqual(["u2 2026-12-11", "u4 2027-03-11"]);
      await act(async () => { answers[1](true); });                          // answered before the first
      await pause(200);
      await act(async () => { answers[0](true); });
      await waitFor(() => field("u2").value === faDigits("1405/09/20") && field("u4").value === faDigits("1405/12/20"), "both read back");
      expect(expiry).toEqual({ u2: "2026-12-11T00:00:00Z", u4: "2027-03-11T00:00:00Z" });
      expect(saves).toHaveLength(2);
      expect(recordsKept().saving).toEqual([]);
      await page.unmount();
    });

    it("another group in the open drawer (its address opened) is another member list: nothing of the one before carries over", async () => {
      const [a, b] = [{ ...group, id: `gv${++serial}` }, { ...group, id: `gv${++serial}`, name: "کمیتهٔ ریسک" }];
      const asked: Array<[string, string]> = [];
      const members = (g: { id: string }, userId: string, displayName: string) => (_: unknown, query: URLSearchParams) => {
        asked.push([g.id, query.get("q") ?? ""]);
        return { items: [{ userId, displayName, username: userId, orgUnitName: "حسابداری", direct: true, source: "local", expiresAt: null, expired: false }], total: 1 };
      };
      fakeApi({
        "GET /admin/groups": () => ({ items: [a, b].map((g) => ({ ...g, directMembers: 1, childGroups: 0, parentGroups: 0, grants: 0, owners: "" })), total: 2 }),
        [`GET /admin/groups/${a.id}`]: () => ({ ...a, effectiveMembers: 1 }),
        [`GET /admin/groups/${b.id}`]: () => ({ ...b, effectiveMembers: 1 }),
        [`GET /admin/groups/${a.id}/members`]: members(a, "u2", "سارا احمدی"),
        [`GET /admin/groups/${b.id}/members`]: members(b, "u5", "علی محمدی"),
      });
      const search = () => document.querySelector<HTMLInputElement>(".ant-drawer .ant-input-search input")!;
      const page = await renderRoutes([{ path: "/", element: <GroupsPage /> }], `/?group=${b.id}`);
      await waitFor(() => !!document.querySelector("tr[data-row-key='u5']"), "the second group's members");
      await act(async () => { await page.router.navigate(`/?group=${a.id}`); });
      await waitFor(() => !!document.querySelector("tr[data-row-key='u2']"), "the first group's members");
      await act(async () => { typeInto(search(), "سارا"); });
      await click(document.querySelector<HTMLElement>(".ant-drawer .ant-input-search-btn")!);
      await waitFor(() => asked.some(([g, q]) => g === a.id && q === "سارا"), "the first group's members searched");
      await act(async () => { await page.router.navigate(`/?group=${b.id}`); }); // the second group's, read before
      await waitFor(() => !!document.querySelector("tr[data-row-key='u5']"), "the second group's members again");
      await pause(200);
      expect(asked.filter(([g]) => g === b.id).map(([, q]) => q), "its members not searched for what was typed for the first").toEqual([""]);
      expect(search().value).toBe("");
      await page.unmount();
    });
  });
});
