// A group's members (گروه‌ها ← اعضا): a member's expiry is saved once it is chosen — the calendar closed or focus gone —
// not each whole date typed on the way (each was saved, and the list read back after it wrote that date over the text
// still being typed); a save the server refuses leaves the saved date in the field, and text the field refuses (a day
// its month lacks) saves nothing — not the whole date typed on the way to it. A day picked in the calendar after such
// text, or after half a date, is saved, once. A save refused right after typing (a day picked with the keyboard, Enter)
// shows the saved date at once, to someone still in the field. A save answered late, once the person has typed the next
// date — refused, or taken and the list read back with the date it saved — leaves that date in the field, and Enter or
// Tab saves it (it was written over, and nothing more was saved).
// Run: npx vitest run src/modules/admin/pages/Groups.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { faDigits } from "@/lib/persian";
import { fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";
import { GroupMembers } from "./Groups";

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
});
