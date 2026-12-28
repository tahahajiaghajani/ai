// Ctrl+S (useSaveShortcut) saves what the field being edited settles to and keeps the person in that field: what they
// type next goes on in it (left on the page, it went nowhere, and «/» put it in the header's search). A date input settles
// in place (its calendar closes, text it refuses gives back the date it had), focus kept. AltGr+S (Ctrl+Alt on Windows)
// types its letter; a key held down saves once; Ctrl+S while a save is on its way saves once more after it, not beside it
// (two at once carried the same revision, the second refused as someone else's save), and not after a save refused.
// Run: npx vitest run src/app/shortcuts.test.tsx
import { act, useState, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { appConfig } from "@/app/theme";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { faDigits } from "@/lib/persian";
import { setupDom, waitFor } from "@/modules/process/testing";
import { useSaveShortcut } from "./shortcuts";

const cleanups: Array<() => Promise<void>> = [];
afterEach(async () => {
  for (const c of cleanups.splice(0)) await c();
  document.body.innerHTML = "";
});
async function render(node: ReactNode) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () => root.render(<ConfigProvider {...appConfig}>{node}</ConfigProvider>));
  cleanups.push(async () => { await act(async () => root.unmount()); div.remove(); });
  return div;
}
/** A keydown where the person is (focus), as the browser sends it; whether its own action was cancelled. */
const key = async (init: KeyboardEventInit) => {
  const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
  await act(async () => { (document.activeElement ?? document.body).dispatchEvent(e); });
  return e.defaultPrevented;
};
const ctrlS = (init: KeyboardEventInit = {}) => key({ key: "s", code: "KeyS", ctrlKey: true, ...init });
const pause = (ms: number) => act(async () => { await new Promise((r) => setTimeout(r, ms)); });
/** Types where the caret is, as a keystroke does (React's onChange sees it). */
const typeAt = async (input: HTMLInputElement, text: string) => {
  const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  for (const ch of text)
    await act(async () => {
      const at = input.selectionStart ?? input.value.length;
      set.call(input, input.value.slice(0, at) + ch + input.value.slice(input.selectionEnd ?? at));
      input.setSelectionRange(at + 1, at + 1);
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
};

/** A field that writes on blur (the designers' names and keys), and a page whose save reads what it wrote. */
function Page({ onSave, leaves = false }: { onSave: (name: string) => unknown; leaves?: boolean }) {
  const [name, setName] = useState("وام");
  const [draft, setDraft] = useState(name);
  useSaveShortcut(() => {
    // a save that leaves the field itself, as the process designer's commits what is typed (flushPendingEdits)
    if (leaves && document.activeElement instanceof HTMLInputElement) document.activeElement.blur();
    return onSave(name);
  });
  return (
    <>
      <input id="name" value={draft} onChange={(e) => setDraft(e.target.value)} onBlur={() => setName(draft)} />
      <span id="saved">{name}</span>
    </>
  );
}

describe("Ctrl+S (useSaveShortcut)", () => {
  for (const leaves of [false, true])
    it(`saves what a field that writes on blur holds and keeps the person in it${leaves ? ", the save leaving it too" : ""}`, async () => {
      const saves: string[] = [];
      const div = await render(<Page leaves={leaves} onSave={(n) => { saves.push(n); }} />);
      const input = div.querySelector<HTMLInputElement>("#name")!;
      await act(async () => { input.focus(); input.setSelectionRange(3, 3); });
      await typeAt(input, " مسکن");
      expect(await ctrlS()).toBe(true);                            // not the browser's «save page»
      await pause(20);
      expect(saves).toEqual(["وام مسکن"]);
      expect(document.activeElement).toBe(input);                  // still in the field, the caret where it was
      await typeAt(input, " ۱");
      expect(input.value).toBe("وام مسکن ۱");
    });

  it("lets AltGr+S (Ctrl+Alt on Windows) type its letter: no save", async () => {
    const saves: string[] = [];
    const div = await render(<Page onSave={(n) => { saves.push(n); }} />);
    const input = div.querySelector<HTMLInputElement>("#name")!;
    await act(async () => { input.focus(); });
    expect(await ctrlS({ altKey: true, key: "ś" })).toBe(false);
    await pause(20);
    expect(saves).toEqual([]);
    expect(document.activeElement).toBe(input);
    expect(await ctrlS({ key: "س" })).toBe(true);                  // the Persian layout's «س»: by the key's place
    await pause(20);
    expect(saves).toEqual(["وام"]);
  });

  it("saves once for a key held down, and once for Ctrl+S twice before the save starts", async () => {
    const saves: string[] = [];
    const div = await render(<Page onSave={(n) => { saves.push(n); }} />);
    await act(async () => { div.querySelector<HTMLInputElement>("#name")!.focus(); });
    await ctrlS();
    for (let i = 0; i < 3; i++) expect(await ctrlS({ repeat: true })).toBe(true);
    await pause(20);
    expect(saves).toHaveLength(1);
    await act(async () => {                                        // two presses at once: the save asked for reads both
      for (let i = 0; i < 2; i++) document.activeElement!.dispatchEvent(new KeyboardEvent("keydown", { key: "s", code: "KeyS", ctrlKey: true, bubbles: true, cancelable: true }));
    });
    await pause(20);
    expect(saves).toHaveLength(2);
  });

  it("saves once more after a save on its way, not beside it, and not after a save refused", async () => {
    const started: string[] = [];
    let finish: (ok: boolean) => void = () => {};
    const div = await render(<Page onSave={(n) => { started.push(n); return new Promise<boolean>((r) => { finish = r; }); }} />);
    const input = div.querySelector<HTMLInputElement>("#name")!;
    await act(async () => { input.focus(); });
    await ctrlS();
    await pause(20);
    expect(started).toEqual(["وام"]);
    await typeAt(input, "ی");                                      // typed while the save is on its way, then Ctrl+S
    await ctrlS();
    await ctrlS();
    await pause(50);
    expect(started).toEqual(["وام"]);                              // not two at once
    await act(async () => { finish(true); });
    await pause(20);
    expect(started).toEqual(["وام", "وامی"]);                      // once more, with what was typed meanwhile
    await act(async () => { finish(true); });
    await pause(20);
    expect(started).toHaveLength(2);

    await ctrlS();
    await pause(20);
    await ctrlS();                                                 // pressed again, then the save is refused
    await act(async () => { finish(false); });
    await pause(50);
    expect(started).toHaveLength(3);
  });

  it("has a date input settle in place: the date it had after text it refuses, the calendar closed, focus kept", async () => {
    const saves: Array<string | null> = [];
    function DatePage() {
      const [v, setV] = useState<string | null>("2026-12-03");           // ۱۴۰۵/۰۹/۱۲
      useSaveShortcut(() => { saves.push(v); });
      return <JalaliDateInput value={v} onChange={setV} />;
    }
    const div = await render(<DatePage />);
    const input = () => div.querySelector<HTMLInputElement>("input")!;
    await act(async () => { input().focus(); });
    await waitFor(() => !!document.querySelector(".rmdp-wrapper"), "the calendar");
    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    for (let i = 1; i <= "1405/12/30".length; i++)                       // Esfand 1405 has 29 days; «۱۴۰۵/۱۲/۳» on the way
      await act(async () => { set.call(input(), "1405/12/30".slice(0, i)); input().dispatchEvent(new Event("input", { bubbles: true })); });
    await ctrlS();
    await pause(20);
    expect(saves).toEqual(["2026-12-03"]);                               // not 2027-02-22, typed on the way
    expect(input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(input());                        // the field's input, a new one
    expect(document.querySelector(".rmdp-wrapper")).toBeNull();
    await pause(900);                                                    // and the picker keeps it past its pause
    expect(input().value).toBe(faDigits("1405/09/12"));
    expect(document.activeElement).toBe(input());
  });
});
