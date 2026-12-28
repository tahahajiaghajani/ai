// «گزارش اجرا»: its date filters read the runs once a date is chosen — a day picked, Tab, Enter — not for each whole date
// typed on the way («۱۴۰۵/۱۱/۲» before «۱۴۰۵/۱۱/۲۸»), and text the field refuses reads nothing.
// Run: npx vitest run src/modules/automation/RunLog.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { tehranInstant } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import { button, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { RunLog } from "./RunLog";

/** Types into the input as keystrokes do, one character at a time. */
async function type(input: HTMLInputElement, text: string) {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
}
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("the run log's date filters", () => {
  it("read the runs with the date chosen, not each date typed on the way, and not for text the field refuses", async () => {
    const calls = fakeApi({ "GET /automation/runs": () => ({ items: [], total: 0, page: 1, pageSize: 30 }) });
    const page = await renderRoutes([{ path: "/", element: <RunLog workspaceId="w1" rules={[]} /> }], "/");
    const reads = () => calls.filter((c) => c.path === "/automation/runs");
    await waitFor(() => reads().length > 0, "the first read");
    const from = () => page.div.querySelector<HTMLInputElement>("input[placeholder='از تاریخ']")!;
    const elsewhere = () => act(async () => { button(page.div, "تازه‌سازی").focus(); });   // Tab
    const before = reads().length;

    await act(async () => { from().focus(); });
    await type(from(), "1405/11/28");
    await pause(100);
    expect(reads()).toHaveLength(before);                          // nothing for «۱۴۰۵/۱۱/۲» on the way, nor yet
    await elsewhere();
    await waitFor(() => reads().length > before, "the read with the date");
    // the start of Tehran's 1405/11/28
    expect(reads().slice(before).map((c) => c.query.get("from"))).toEqual([tehranInstant("2027-02-17", 0)]);

    const chosen = reads().length;
    await act(async () => { from().focus(); });
    await type(from(), "1405/12/30");                              // Esfand 1405 has 29 days; «۱۴۰۵/۱۲/۳» on the way
    await elsewhere();
    await pause(300);
    expect(reads()).toHaveLength(chosen);
    expect(from().value).toBe(faDigits("1405/11/28"));
    await page.unmount();
  });
});
