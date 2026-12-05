// A library's date columns in «مشخصات» of a document use the shared JalaliDateInput: focusing an empty date leaves it
// empty (the old copy of the picker filled in today), typing commits only whole dates (never «1405/09/121405/09/12» →
// year 2304), and Escape closes the calendar, not what is around it. Run: npx vitest run src/modules/documents
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import { setupDom } from "@/modules/process/testing";
import { MetadataEditor } from "./MetadataEditor";
import type { ColumnDef } from "./types";

const columns = [
  { key: "signedOn", label: "تاریخ امضا", type: "date" },
  { key: "receivedAt", label: "زمان دریافت", type: "datetime" },
] as ColumnDef[];

describe("document metadata dates", () => {
  const cleanups: Array<() => Promise<void>> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
    document.body.innerHTML = "";
  });

  async function mount(initial: Record<string, any> = {}) {
    setupDom();
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    const changes: Record<string, any>[] = [];
    function Host() {
      const [value, setValue] = useState<Record<string, any>>(initial);
      return <MetadataEditor columns={columns} value={value} onChange={(v) => { changes.push(v); setValue(v); }} />;
    }
    await act(async () => root.render(<Host />));
    cleanups.push(async () => { await act(async () => root.unmount()); div.remove(); });
    const inputs = [...div.querySelectorAll("input")];
    const type = async (input: HTMLInputElement, text: string) => {
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      for (let i = 1; i <= text.length; i++)
        await act(async () => { set.call(input, text.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
    };
    return { inputs, changes, type };
  }

  it("leaves an empty date empty on focus and takes only whole typed dates", async () => {
    const { inputs, changes, type } = await mount();
    expect(inputs).toHaveLength(2);
    await act(async () => { inputs[0].focus(); });
    expect(changes).toEqual([]);
    expect(inputs[0].value).toBe("");
    await type(inputs[0], "1405/09");
    expect(changes).toEqual([]);
    await type(inputs[0], "1405/09/12");
    expect(changes.at(-1)).toEqual({ signedOn: "2026-12-03" });
    expect(changes.every((c) => c.signedOn === undefined || c.signedOn.startsWith("2026-"))).toBe(true);
    await type(inputs[0], "1405/09/121405/09/12");
    expect(changes.at(-1)).toEqual({ signedOn: "2026-12-03" });
  });

  it("takes a typed date and time as an instant", async () => {
    const { inputs, changes, type } = await mount();
    await act(async () => { inputs[1].focus(); });
    expect(changes).toEqual([]);
    await type(inputs[1], "1405/09/12 14:30");
    // Tehran's wall clock (+03:30), whatever the browser's time zone
    expect(changes.at(-1)).toEqual({ receivedAt: "2026-12-03T11:00:00.000Z" });
  });

  it("closes only the calendar on Escape", async () => {
    const { inputs } = await mount({ signedOn: "2026-12-03" });
    let reached = 0;
    const spy = (e: KeyboardEvent) => { if (e.key === "Escape") reached++; };
    window.addEventListener("keydown", spy);
    try {
      await act(async () => { inputs[0].focus(); });
      await act(async () => { inputs[0].dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true })); });
      expect(reached).toBe(0);
      await act(async () => { inputs[0].dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true })); });
      expect(reached).toBe(1);
    } finally {
      window.removeEventListener("keydown", spy);
    }
  });
});
