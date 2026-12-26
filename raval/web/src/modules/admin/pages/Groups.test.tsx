// A group's members (گروه‌ها ← اعضا): a member's expiry is saved once it is chosen — the calendar closed or focus gone —
// not each whole date typed on the way (each was saved, and the list read back after it wrote that date over the text
// still being typed); a save the server refuses leaves the saved date in the field, and text the field refuses (a day
// its month lacks) saves nothing — not the whole date typed on the way to it. A day picked in the calendar after such
// text, or after half a date, is saved, once. A save refused right after typing (a day picked with the keyboard, Enter)
// shows the saved date at once, to someone still in the field.
// Run: npx vitest run src/modules/admin/pages/Groups.test.tsx
import { act } from "react";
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

describe("a group's members", () => {
  afterEach(() => {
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
      // the saved date, well within the picker's pause, and the person still in the field
      await waitFor(() => expiry().value === faDigits("1405/09/12"), `the saved date back after ${how}`, 500);
      expect(document.activeElement).toBe(expiry());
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
});
