// The form designer's Ctrl+S saves what the field being edited settles to, as its «ذخیره» does. A field's default date
// with text the field refuses (a day its month lacks) is saved as the date it had: the draft got the date typed on the way
// to that text («۱۴۰۵/۱۲/۳» before «۱۴۰۵/۱۲/۳۰»), and once the field was left it gave its date back, which the designer
// then showed as an unsaved change. A whole new date is saved as typed; the key's place works on the Persian layout too.
// The person stays in the field after the save (keys typed next went to the page, «/» to the header's search), and
// Ctrl+S twice, or held down, saves one after the other with the revision each got: two at once sent the same one, the
// second refused as someone else's save («ذخیرهٔ هم‌زمان»). A change made while a save is on its way stays unsaved after it.
// Run: npx vitest run src/modules/forms/designer/designer.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { faDigits } from "@/lib/persian";
import { FakeReply, button, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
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

  /**
   * The designer of a form whose draft the server keeps by revision (a save with another is refused: 409), its PUT taking
   * <slow> ms; with hold.on the next PUT is answered only once the test calls hold.release() (on its way for as long as the
   * test needs, however slow the machine).
   */
  async function open(slow = 0) {
    let draft: any = { components: [{ key: "due", type: "date", label: "سررسید", default: "2026-12-03" }] };
    let rev = 1;
    const saved: any[] = [];
    const revs: number[] = [];
    const hold = { on: false, release: () => {} };
    fakeApi({
      "GET /forms/f1": () => ({ form, draftSchema: draft, draftRev: rev, schema: null, settings: {}, versions: 0, draftChanged: false }),
      "PUT /forms/f1": async (body) => {
        revs.push(body.rev);
        if (slow) await new Promise((r) => setTimeout(r, slow));
        if (hold.on) {
          hold.on = false;
          await new Promise<void>((r) => { hold.release = r; });
        }
        if (body.rev !== rev) return new FakeReply(409, { status: 409, code: "conflict", title: "ذخیرهٔ هم‌زمان" });
        saved.push(body.schema);
        draft = body.schema;
        return { rev: ++rev };
      },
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
    return { page, input, saved, revs, unsaved, ctrlS, hold };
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
      expect(document.activeElement, "focus in the field after the save").toBe(input());
      await pause(900);                                            // and nothing becomes unsaved afterwards
      expect(unsaved()).toBe(false);
      expect(saved).toHaveLength(round + 1);
      expect(document.activeElement).toBe(input());
    }
    await page.unmount();
  });

  it("keeps the person in the field after the save: a title typed on goes on in it", async () => {
    const { page, saved, unsaved, ctrlS } = await open();
    const title = () => page.div.querySelector<HTMLInputElement>("input[value='سررسید']")!;
    await act(async () => { title().focus(); });
    const field = title();
    await type(field, "سررسید پرداخت");
    await ctrlS();
    await waitFor(() => saved.length === 1, "the save");
    expect(saved[0].components[0].label).toBe("سررسید پرداخت");
    await waitFor(() => !unsaved(), "nothing unsaved after the save");
    expect(document.activeElement, "focus in the title after the save").toBe(field);
    // «/» is the header search's key outside a field: in the title it is a letter of the title
    await type(field, "سررسید پرداخت/");
    expect(field.value).toBe("سررسید پرداخت/");
    expect(document.activeElement).toBe(field);
    await page.unmount();
  });

  it("saves one after the other for Ctrl+S twice or held down, each with the revision the one before got", async () => {
    const { page, input, saved, revs, unsaved, ctrlS } = await open(150);
    await act(async () => { input().focus(); });
    await type(input(), "1405/11/28");
    await ctrlS();
    await ctrlS({ key: "s", code: "KeyS", repeat: true });          // the key held down
    await pause(40);
    await ctrlS();                                                 // and pressed again while the save is on its way
    await waitFor(() => saved.length === 2, "the two saves");
    await pause(400);
    expect(revs).toEqual([1, 2]);                                  // never the same revision twice
    expect(saved.map((x) => x.components[0].default)).toEqual(["2027-02-17", "2027-02-17"]);
    expect(document.body.textContent).not.toContain("ذخیرهٔ هم‌زمان");
    expect(unsaved()).toBe(false);
    expect(document.activeElement).toBe(input());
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

  it("keeps a change made while «ذخیره» saves unsaved after it; Ctrl+S meanwhile sends nothing beside it, and after it saves the change", async () => {
    const { page, saved, revs, unsaved, ctrlS, hold } = await open();
    const title = () => page.div.querySelector<HTMLInputElement>("input[value^='سررسید']")!;
    await act(async () => { title().focus(); });
    const field = title();
    await type(field, "سررسید پرداخت");
    hold.on = true;                                                // the button's save stays on its way until released
    await act(async () => { button(page.div, "ذخیره").click(); });
    await waitFor(() => revs.length === 1, "the save sent");
    await act(async () => { typeInto(field, "سررسید پرداخت نهایی"); });   // while the save is on its way
    await ctrlS();
    await pause(100);
    expect(revs).toEqual([1]);                                     // nothing sent beside it with the same revision
    expect(saved).toHaveLength(0);
    await act(async () => { hold.release(); });
    await waitFor(() => saved.length === 1, "the save");
    await pause(200);
    expect(revs).toEqual([1]);                                     // nor after it: the shortcut asked for nothing
    expect(document.body.textContent).not.toContain("ذخیرهٔ هم‌زمان");
    expect(saved[0].components[0].label).toBe("سررسید پرداخت");
    expect(unsaved(), "the change made meanwhile is not saved").toBe(true);
    expect(button(page.div, "ذخیره").disabled).toBe(false);
    await ctrlS();
    await waitFor(() => saved.length === 2, "the next save");
    expect(revs).toEqual([1, 2]);
    expect(saved[1].components[0].label).toBe("سررسید پرداخت نهایی");
    await waitFor(() => !unsaved(), "nothing unsaved");
    expect(document.activeElement).toBe(field);
    await page.unmount();
  });
});
