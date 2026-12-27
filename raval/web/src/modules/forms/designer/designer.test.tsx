// The form designer's Ctrl+S saves what the field being edited settles to, as its «ذخیره» does. A field's default date
// with text the field refuses (a day its month lacks) is saved as the date it had: the draft got the date typed on the way
// to that text («۱۴۰۵/۱۲/۳» before «۱۴۰۵/۱۲/۳۰»), and once the field was left it gave its date back, which the designer
// then showed as an unsaved change. A whole new date is saved as typed; the key's place works on the Persian layout too.
// The person stays in the field after the save (keys typed next went to the page, «/» to the header's search), and
// Ctrl+S twice, or held down, saves one after the other with the revision each got: two at once sent the same one, the
// second refused as someone else's save («ذخیرهٔ هم‌زمان»). A change made while a save is on its way stays unsaved after it.
// A key the key field refuses (not a key's form, reserved, taken) is not thrown away by Ctrl+S: the text, its error and
// the focus stay, and the save goes without it (leaving the field to save gave the old key back, unseen). Publishing
// waits for a save on its way: its own save beside it carried the same revision, and one of the two was refused.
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

describe("the form designer's saves: Ctrl+S, «ذخیره» and publishing", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  /**
   * The designer of a form whose draft the server keeps by revision (a save with another is refused: 409), its PUT taking
   * <slow> ms; with hold.on the next PUT is answered only once the test calls hold.release() (on its way for as long as the
   * test needs, however slow the machine).
   */
  async function open(slow = 0, more: any[] = []) {
    let draft: any = { components: [{ key: "due", type: "date", label: "سررسید", default: "2026-12-03" }, ...more] };
    let rev = 1;
    const saved: any[] = [];
    const revs: number[] = [];
    const published: number[] = [];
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
      "POST /forms/f1/publish": () => { published.push(rev); return { version: published.length }; },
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
    return { page, input, saved, revs, published, unsaved, ctrlS, hold };
  }

  /** The input after a label of the properties (or of the column drawer, in the page's portal). */
  const labelled = (text: string) =>
    [...document.querySelectorAll<HTMLElement>("div.muted")].find((l) => l.textContent === text)?.nextElementSibling as HTMLInputElement;
  /** A field picked on the canvas by its label. */
  const pick = async (root: ParentNode, label: string) => {
    const span = [...root.querySelectorAll<HTMLElement>("span")].find((x) => x.textContent === label)!;
    await act(async () => { span.click(); });
  };
  const errorOf = (input: HTMLInputElement) => input.nextElementSibling?.classList.contains("ant-typography-danger") ? input.nextElementSibling.textContent : null;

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

  const refusals = [
    ["Due", "با حرف کوچک لاتین شروع شود؛ فقط حرف و عدد لاتین"],       // not a key's form
    ["today", "این نام رزرو شده است"],
    ["note", "این کلید تکراری است"],                                    // another field's
  ] as const;

  it("keeps a field key the field refuses, its error and the focus, and saves the rest without it; a key it takes is saved", async () => {
    const { page, saved, unsaved, ctrlS } = await open(0, [{ key: "note", type: "text", label: "یادداشت" }]);
    const title = page.div.querySelector<HTMLInputElement>("input[value='سررسید']")!;
    const key = labelled("کلید (لاتین)");
    expect(key.value).toBe("due");
    for (const [round, [text, error]] of refusals.entries()) {
      await act(async () => { title.focus(); });
      await type(title, `سررسید ${round + 1}`);                       // a change the save has to carry
      await act(async () => { key.focus(); });
      await type(key, text);
      expect(errorOf(key)).toBe(error);
      await ctrlS();
      await waitFor(() => saved.length === round + 1, `the save, with «${text}» in the key`);
      expect(saved[round].components.map((c: any) => c.key), text).toEqual(["due", "note"]);   // without the key refused
      expect(saved[round].components[0].label).toBe(`سررسید ${round + 1}`);
      await waitFor(() => !unsaved(), "nothing unsaved after the save");
      await pause(100);
      expect(key.value, "the key typed, not given back").toBe(text);
      expect(errorOf(key)).toBe(error);
      expect(key.classList.contains("ant-input-status-error")).toBe(true);
      expect(document.activeElement, "focus in the key").toBe(key);
      // leaving the field gives the key it had back, as before
      await act(async () => { title.focus(); });
      expect(key.value).toBe("due");
      expect(errorOf(key)).toBeNull();
    }
    // a key it takes: renamed, and saved with it, the person still in the field
    await act(async () => { key.focus(); });
    await type(key, "dueDate");
    await ctrlS();
    await waitFor(() => saved.length === 4, "the save of the new key");
    expect(saved[3].components.map((c: any) => c.key)).toEqual(["dueDate", "note"]);
    await waitFor(() => !unsaved(), "nothing unsaved after the save");
    expect(key.value).toBe("dueDate");
    expect(document.activeElement).toBe(key);
    await page.unmount();
  });

  it("keeps a grid column key the column's key field refuses on Ctrl+S, in its drawer; a key it takes is saved", async () => {
    const items = { key: "items", type: "grid", label: "اقلام", components: [{ key: "qty", type: "number", label: "تعداد" }, { key: "price", type: "number", label: "قیمت" }] };
    const { page, saved, unsaved, ctrlS } = await open(0, [items]);
    await pick(page.div, "اقلام");
    const tab = [...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((t) => t.textContent === "ستون‌ها")!;
    await act(async () => { tab.click(); });
    await waitFor(() => !!page.div.querySelector(".ant-table-row .anticon-edit"), "the grid's columns");
    await act(async () => { page.div.querySelector(".ant-table-row .anticon-edit")!.closest("button")!.click(); });
    await waitFor(() => !!labelled("کلید ستون"), "the column's drawer");
    const key = labelled("کلید ستون");
    expect(key.value).toBe("qty");
    const columns = (round: number) => saved[round].components[1].components.map((c: any) => c.key);
    for (const [round, [text, error]] of [["Qty", refusals[0][1]], ["sum", refusals[1][1]], ["price", refusals[2][1]]].entries()) {
      await act(async () => { key.focus(); });
      await type(key, text);
      expect(errorOf(key)).toBe(error);
      await ctrlS();
      await waitFor(() => saved.length === round + 1, `the save, with «${text}» in the column's key`);
      expect(columns(round), text).toEqual(["qty", "price"]);
      await pause(100);
      expect(key.value, "the key typed, not given back").toBe(text);
      expect(errorOf(key)).toBe(error);
      expect(document.activeElement, "focus in the column's key").toBe(key);
      expect(document.querySelector(".ant-drawer-open"), "the drawer still open").not.toBeNull();
      await act(async () => { key.blur(); });                         // leaving it gives the key back, as before
      expect(key.value).toBe("qty");
    }
    await act(async () => { key.focus(); });
    await type(key, "amount");
    await ctrlS();
    await waitFor(() => saved.length === 4, "the save of the new column key");
    expect(columns(3)).toEqual(["amount", "price"]);
    await waitFor(() => !unsaved(), "nothing unsaved after the save");
    expect(key.value).toBe("amount");
    expect(document.activeElement).toBe(key);
    await page.unmount();
  });

  it("does not publish beside a save on its way: «انتشار» waits for it, then publishes what it saved", async () => {
    const { page, saved, revs, published, unsaved, hold } = await open();
    const title = page.div.querySelector<HTMLInputElement>("input[value='سررسید']")!;
    await act(async () => { title.focus(); });
    await type(title, "سررسید پرداخت");
    hold.on = true;                                                // «ذخیره»'s save stays on its way until released
    await act(async () => { button(page.div, "ذخیره").click(); });
    await waitFor(() => revs.length === 1, "the save sent");
    await act(async () => { button(page.div, "انتشار").click(); });
    await waitFor(() => !!document.querySelector(".ant-modal"), "the publish dialog");
    const ok = () => button(document.querySelector(".ant-modal")!, "انتشار");
    expect(ok().classList.contains("ant-btn-loading"), "«انتشار» off while the save is on its way").toBe(true);
    await act(async () => { ok().click(); });
    await pause(100);
    expect(revs, "no save beside it, with the same revision").toEqual([1]);
    expect(published).toEqual([]);
    await act(async () => { hold.release(); });
    await waitFor(() => saved.length === 1 && !unsaved(), "the save");
    await waitFor(() => !ok().classList.contains("ant-btn-loading"), "«انتشار» on again");
    await act(async () => { ok().click(); });
    await waitFor(() => published.length === 1, "the publish");
    expect(published).toEqual([2]);                                // what the save made, no save of its own
    expect(revs).toEqual([1]);
    expect(document.body.textContent).not.toContain("ذخیرهٔ هم‌زمان");
    await page.unmount();
  });

  it("publishing after a save, a change made while it was on its way is saved first, with the revision that save got", async () => {
    const { page, saved, revs, published, unsaved, hold } = await open();
    const title = page.div.querySelector<HTMLInputElement>("input[value='سررسید']")!;
    await act(async () => { title.focus(); });
    await type(title, "سررسید پرداخت");
    hold.on = true;
    await act(async () => { button(page.div, "ذخیره").click(); });
    await waitFor(() => revs.length === 1, "the save sent");
    await act(async () => { typeInto(title, "سررسید پرداخت نهایی"); });   // while the save is on its way
    await act(async () => { button(page.div, "انتشار").click(); });
    await waitFor(() => !!document.querySelector(".ant-modal"), "the publish dialog");
    const ok = () => button(document.querySelector(".ant-modal")!, "انتشار");
    await act(async () => { ok().click(); });
    await pause(100);
    expect(revs).toEqual([1]);
    await act(async () => { hold.release(); });
    await waitFor(() => saved.length === 1, "the save");
    expect(unsaved(), "the change made meanwhile is not saved yet").toBe(true);
    await waitFor(() => !ok().classList.contains("ant-btn-loading"), "«انتشار» on again");
    await act(async () => { ok().click(); });
    await waitFor(() => published.length === 1, "the publish");
    expect(revs).toEqual([1, 2]);
    expect(saved.map((x) => x.components[0].label)).toEqual(["سررسید پرداخت", "سررسید پرداخت نهایی"]);
    expect(published).toEqual([3]);
    expect(document.body.textContent).not.toContain("ذخیرهٔ هم‌زمان");
    await page.unmount();
  });
});
