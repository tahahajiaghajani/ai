// RqlInput mounts, colours the tokens of the text (in the backdrop) and shows the parser's Persian errors under it; Enter
// runs a finished text as typed and completes only a word the text cannot do without.
import { act, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { describe, expect, it } from "vitest";
import { RqlInput } from "./RqlInput";
import type { RqlField } from "@/lib/rql";

const fields: RqlField[] = [
  { key: "amount", label: "مبلغ", type: "currency" },
  { key: "branch", label: "شعبه", type: "select", options: [{ value: "thr", label: "تهران" }] },
  { key: "fullName", label: "نام", type: "text" },
  { key: "dueDate", label: "سررسید", type: "date" },
];

function setup() {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!window.matchMedia)
    (window as any).matchMedia = (media: string) => ({
      matches: false, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
    });
  const div = document.createElement("div");
  document.body.appendChild(div);
  return { div, root: createRoot(div) };
}

async function teardown(div: HTMLElement, root: Root) {
  await act(async () => root.unmount());
  div.remove();
}

/** Types the text (the caret at its end), presses the keys and returns the text and what ran. */
async function keys(text: string, pressed: string[]) {
  const { div, root } = setup();
  const submitted: string[] = [];
  let current = "";
  function Host() {
    const [value, setValue] = useState("");
    current = value;
    return <RqlInput value={value} onChange={setValue} fields={fields} onSubmit={(t) => submitted.push(t)} />;
  }
  await act(async () => root.render(<QueryClientProvider client={new QueryClient()}><Host /></QueryClientProvider>));
  const area = div.querySelector("textarea")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(area, text);
    area.dispatchEvent(new Event("input", { bubbles: true }));
  });
  for (const key of pressed) await act(async () => { area.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true })); });
  await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
  await teardown(div, root);
  return { text: current, submitted };
}

describe("RqlInput", () => {
  it("colours tokens and shows Persian errors", async () => {
    const { div, root } = setup();
    const client = new QueryClient();
    const show = (value: string) => root.render(
      <QueryClientProvider client={client}><RqlInput value={value} onChange={() => {}} fields={fields} /></QueryClientProvider>,
    );

    await act(async () => show("مبلع > 5"));
    expect(div.textContent).toContain("فیلد «مبلع» شناخته نیست؛ منظورتان «مبلغ» است؟");
    expect(div.querySelector("textarea")?.getAttribute("aria-invalid")).toBe("true");

    await act(async () => show("مبلغ > 5 و شعبه = «تهران»"));
    const backdrop = div.querySelector("[aria-hidden]")!;
    expect([...backdrop.querySelectorAll("span")].map((s) => s.textContent).filter((t) => t?.trim())).toEqual(["مبلغ", ">", "5", "و", "شعبه", "=", "«تهران»"]);
    expect(div.querySelector("textarea")?.getAttribute("aria-invalid")).toBe("false");
    expect(div.querySelector("textarea")?.getAttribute("dir")).toBe("rtl");

    await teardown(div, root);
  });

  for (const text of [
    "fullName IS EMPTY", "fullName IS NOT EMPTY", "مبلغ > 5 و شعبه خالی است", "مبلغ > 5 و نام خالی نیست",
    "سررسید >= -7d", "مبلغ > 5 ORDER BY مبلغ DESC", "مبلغ > 5 مرتب بر اساس مبلغ نزولی",
  ])
    it(`Enter runs «${text}» as typed`, async () => {
      expect(await keys(text, ["Enter"])).toEqual({ text, submitted: [text] });
    }, 30_000);

  it("Enter completes a word the text cannot run without, and takes a suggestion picked with the arrows", async () => {
    expect(await keys("مبلغ > 5 و شعب", ["Enter"])).toEqual({ text: "مبلغ > 5 و شعبه ", submitted: [] });
    expect(await keys("fullName IS NO", ["Enter"])).toEqual({ text: "fullName IS NOT EMPTY ", submitted: [] });
    expect(await keys("مبلغ > 5 ORDER BY مبلغ D", ["Enter"])).toEqual({ text: "مبلغ > 5 ORDER BY مبلغ DESC ", submitted: [] });
    // «startOf…»: ArrowDown moves to the second date function and Enter takes it
    expect(await keys("سررسید >= startOf", ["ArrowDown", "Enter"])).toEqual({ text: "سررسید >= startOfMonth() ", submitted: [] });
  }, 30_000);
});
