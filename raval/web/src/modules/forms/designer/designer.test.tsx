// The form designer's Ctrl+S saves what the field being edited settles to, as its «ذخیره» does. A field's default date
// with text the field refuses (a day its month lacks) is saved as the date it had: the draft got the date typed on the way
// to that text («۱۴۰۵/۱۲/۳» before «۱۴۰۵/۱۲/۳۰»), and once the field was left it gave its date back, which the designer
// then showed as an unsaved change. A whole new date is saved as typed; the key's place works on the Persian layout too.
// Run: npx vitest run src/modules/forms/designer/designer.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { faDigits } from "@/lib/persian";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { DesignerPage } from "./Designer";

const form = {
  id: "f1", key: "loan", title: "درخواست وام", kind: "form", status: "draft", currentVersion: null, workspaceId: "w1", securableId: "s1",
  createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", permissions: ["view", "manage_lists"],
};

/** Types into the input as keystrokes do, one character at a time. */
async function type(input: HTMLInputElement, text: string) {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (let i = 1; i <= text.length; i++)
    await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
}
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });

describe("the form designer's Ctrl+S", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  async function open() {
    let draft: any = { components: [{ key: "due", type: "date", label: "سررسید", default: "2026-12-03" }] };
    let rev = 1;
    const saved: any[] = [];
    fakeApi({
      "GET /forms/f1": () => ({ form, draftSchema: draft, draftRev: rev, schema: null, settings: {}, versions: 0, draftChanged: false }),
      "PUT /forms/f1": (body) => { saved.push(body.schema); draft = body.schema; return { rev: ++rev }; },
      "POST /forms/lint": () => ({ issues: [] }),
    });
    const page = await renderRoutes([{ path: "/forms/:id/design", element: <DesignerPage /> }], "/forms/f1/design");
    await waitFor(() => !!page.div.querySelector(".ant-card") && page.div.textContent!.includes("سررسید"), "the designer");
    // the field picked on the canvas: its properties, the default value a date input
    const label = [...page.div.querySelectorAll<HTMLElement>("span")].find((s) => s.textContent === "سررسید")!;
    await act(async () => { label.click(); });
    await waitFor(() => page.div.textContent!.includes("مقدار پیش‌فرض"), "the field's properties");
    const input = () => [...page.div.querySelectorAll<HTMLInputElement>("input[role=combobox][aria-haspopup=dialog]")].at(-1)!;
    await waitFor(() => !!input() && input().value === faDigits("1405/09/12"), "the default date");
    const unsaved = () => page.div.textContent!.includes("ذخیره‌نشده");
    const ctrlS = (init: KeyboardEventInit = { key: "s", code: "KeyS" }) =>
      act(async () => { (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent("keydown", { ctrlKey: true, bubbles: true, cancelable: true, ...init })); });
    return { page, input, saved, unsaved, ctrlS };
  }

  it("saves the default date the field had after text it refuses, focus in the input or on a day of its calendar", async () => {
    const { page, input, saved, unsaved, ctrlS } = await open();
    for (const [round, where] of (["the input", "a day of its calendar"] as const).entries()) {
      await act(async () => { input().focus(); });
      await type(input(), "1405/12/30");                           // Esfand 1405 has 29 days; «۱۴۰۵/۱۲/۳» on the way is whole
      expect(unsaved()).toBe(true);                                // the draft has the date on the way
      if (where === "a day of its calendar") {
        await act(async () => { input().dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true, cancelable: true })); });
        await waitFor(() => !!document.activeElement?.classList.contains("rmdp-day"), "focus on a day");
      }
      await ctrlS();
      await waitFor(() => saved.length === round + 1, "the save");
      expect(saved[round].components[0].default, where).toBe("2026-12-03");   // the date the field had, not 2027-02-22
      await waitFor(() => !unsaved(), "nothing unsaved after the save");
      expect(input().value).toBe(faDigits("1405/09/12"));
      expect(document.querySelector(".rmdp-wrapper")).toBeNull();
      await pause(900);                                            // and nothing becomes unsaved afterwards
      expect(unsaved()).toBe(false);
      expect(saved).toHaveLength(round + 1);
    }
    await page.unmount();
  });

  it("saves a whole new default date as typed", async () => {
    const { page, input, saved, unsaved, ctrlS } = await open();
    await act(async () => { input().focus(); });
    await type(input(), "1405/11/28");
    await ctrlS();
    await waitFor(() => saved.length === 1, "the save");
    expect(saved[0].components[0].default).toBe("2027-02-17");
    await waitFor(() => !unsaved(), "nothing unsaved after the save");
    expect(input().value).toBe(faDigits("1405/11/28"));
    await pause(900);
    expect(unsaved()).toBe(false);
    await page.unmount();
  });

  it("saves on the Persian layout too, where the key is «س»: by the key's place", async () => {
    const { page, input, saved, unsaved, ctrlS } = await open();
    await act(async () => { input().focus(); });
    await type(input(), "1405/11/28");
    await ctrlS({ key: "س", code: "KeyS" });
    await waitFor(() => saved.length === 1, "the save");
    expect(saved[0].components[0].default).toBe("2027-02-17");
    await waitFor(() => !unsaved(), "nothing unsaved after the save");
    await page.unmount();
  });
});
