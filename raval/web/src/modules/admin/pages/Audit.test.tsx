// The log's date filters (رویدادنگار): a date searches the log once it is chosen — a day picked, Tab, Enter — not each
// whole date typed on the way («۱۴۰۵/۱۱/۲» before «۱۴۰۵/۱۱/۲۸»: a search, with its count of the whole log, for a date
// nobody chose), and text the field refuses searches nothing; a day picked in the calendar after such text, or after half
// a date, searches with that day.
// Run: npx vitest run src/modules/admin/pages/Audit.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { faDigits } from "@/lib/persian";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import AuditPage from "./Audit";

/** Types into the input as keystrokes do, one character at a time. */
async function type(input: HTMLInputElement, text: string) {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
}
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });

describe("the log's date filters", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("search with the date chosen, not each date typed on the way, and not for text the field refuses", async () => {
    const calls = fakeApi({
      "GET /admin/audit/search": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
      "GET /admin/audit/actions": () => [],
      "GET /admin/audit/chain/history": () => ({ total: 0, unsealed: 0, verifications: [], checkpoints: [], keyed: true, keyId: "0123456789abcdef", switch: null, heads: [], blocked: null }),
    });
    const page = await renderRoutes([{ path: "/", element: <AuditPage /> }], "/");
    const searches = () => calls.filter((c) => c.path === "/admin/audit/search");
    await waitFor(() => searches().length > 0, "the first search");
    const field = (placeholder: string) => page.div.querySelector<HTMLInputElement>(`input[placeholder='${placeholder}']`)!;
    const from = () => field("از تاریخ");
    const before = searches().length;

    await act(async () => { from().focus(); });
    await type(from(), "1405/11/28");
    await pause(100);
    expect(searches()).toHaveLength(before);                       // nothing for «۱۴۰۵/۱۱/۲» on the way, nor yet
    const enter = new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true });
    await act(async () => { from().dispatchEvent(enter); });       // Enter: chosen
    await waitFor(() => searches().length > before, "the search with the date");
    expect(searches().slice(before).map((c) => c.query.get("from"))).toEqual(["2027-02-17"]);

    const chosen = searches().length;
    await type(from(), "1405/12/30");                              // Esfand 1405 has 29 days; «۱۴۰۵/۱۲/۳» on the way
    await act(async () => { field("جستجو در همه‌چیز").focus(); }); // Tab
    await pause(300);
    expect(searches()).toHaveLength(chosen);
    expect(from().value).toBe(faDigits("1405/11/28"));

    await act(async () => { field("تا تاریخ").focus(); });
    await type(field("تا تاریخ"), "1405/12/15");
    await act(async () => { field("جستجو در همه‌چیز").focus(); });
    await waitFor(() => searches().length > chosen, "the search with both dates");
    expect(searches().slice(chosen).map((c) => [c.query.get("from"), c.query.get("to")])).toEqual([["2027-02-17", "2027-03-06"]]);
    await page.unmount();
  });

  it("search with a day picked in the calendar after half a date or text the field refuses, once", async () => {
    // The picker takes the day and closes the calendar in one click, before the input shows the day: the field showed
    // the day and searched nothing (half a date), or searched nothing and emptied (refused text).
    const calls = fakeApi({
      "GET /admin/audit/search": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
      "GET /admin/audit/actions": () => [],
      "GET /admin/audit/chain/history": () => ({ total: 0, unsealed: 0, verifications: [], checkpoints: [], keyed: true, keyId: "0123456789abcdef", switch: null, heads: [], blocked: null }),
    });
    const page = await renderRoutes([{ path: "/", element: <AuditPage /> }], "/");
    const searches = () => calls.filter((c) => c.path === "/admin/audit/search");
    await waitFor(() => searches().length > 0, "the first search");
    const from = () => page.div.querySelector<HTMLInputElement>("input[placeholder='از تاریخ']")!;
    /** A day of the month the calendar shows, pressed as a mouse does (the field keeps focus at the press). */
    const pick = (n: number) => act(async () => {
      const day = [...document.querySelectorAll<HTMLElement>(".rmdp-wrapper [data-active='true'] .rmdp-day:not(.rmdp-day-hidden)")]
        .find((d) => d.textContent === faDigits(n))!;
      day.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      day.click();
    });

    await act(async () => { from().focus(); });
    await type(from(), "1405/11/28");
    await act(async () => { from().dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true })); });
    await waitFor(() => searches().some((c) => c.query.get("from") === "2027-02-17"), "the search with the date");
    const typed = searches().length;

    await type(from(), "1405/1");                                  // half a date: the calendar stays on Bahman 1405
    await pick(20);
    await waitFor(() => searches().length > typed, "the search with the day picked");
    expect(searches().slice(typed).map((c) => c.query.get("from"))).toEqual(["2027-02-09"]);
    expect(from().value).toBe(faDigits("1405/11/20"));

    const picked = searches().length;
    await act(async () => { from().focus(); });
    await type(from(), "1405/12/30");                              // «۱۴۰۵/۱۲/۳» on the way; the calendar on ۱۴۰۶/۰۱/۰۱
    await pick(20);
    await waitFor(() => searches().length > picked, "the search with the second day picked");
    expect(searches().slice(picked).map((c) => c.query.get("from"))).toEqual(["2027-04-09"]);
    expect(from().value).toBe(faDigits("1406/01/20"));
    await pause(300);
    expect(searches()).toHaveLength(picked + 1);
    await page.unmount();
  });
});
