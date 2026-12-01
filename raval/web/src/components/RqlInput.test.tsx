// RqlInput mounts, colours the tokens of the text (in the backdrop) and shows the parser's Persian errors under it.
import { act } from "react";
import { createRoot } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { describe, expect, it } from "vitest";
import { RqlInput } from "./RqlInput";
import type { RqlField } from "@/lib/rql";

const fields: RqlField[] = [
  { key: "amount", label: "مبلغ", type: "currency" },
  { key: "branch", label: "شعبه", type: "select", options: [{ value: "thr", label: "تهران" }] },
];

describe("RqlInput", () => {
  it("colours tokens and shows Persian errors", async () => {
    (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
    if (!window.matchMedia)
      (window as any).matchMedia = (media: string) => ({
        matches: false, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
      });
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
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

    await act(async () => root.unmount());
    div.remove();
  });
});
