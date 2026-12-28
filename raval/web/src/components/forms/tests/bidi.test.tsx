// Record numbers inside Persian text stay whole («1405-00001», not «00001-1405»): isolated in markup and in plain text.
import { act } from "react";
import { createRoot } from "react-dom/client";
import { describe, expect, it } from "vitest";
import { isolateCode, WithCode } from "@/components/forms/Bidi";

describe("record numbers in Persian text", () => {
  it("isolates every occurrence in plain text", () => {
    expect(isolateCode("دسترسی‌های «1405-00001»", "1405-00001")).toBe("دسترسی‌های «⁦1405-00001⁩»");
    expect(isolateCode("وام علی", "1405-00001")).toBe("وام علی");
    expect(isolateCode("وام علی", null)).toBe("وام علی");
  });

  it("wraps the code in a left-to-right bdi in markup", async () => {
    (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
    const div = document.createElement("div");
    const root = createRoot(div);
    await act(async () => root.render(<WithCode text="پرونده 1405-00007 — علی" code="1405-00007" />));
    const bdi = div.querySelector("bdi");
    expect(bdi?.getAttribute("dir")).toBe("ltr");
    expect(bdi?.textContent).toBe("1405-00007");
    expect(div.textContent).toBe("پرونده 1405-00007 — علی");
    await act(async () => root.render(<WithCode text="بدون شماره" code="1405-00007" />));
    expect(div.querySelector("bdi")).toBeNull();
    await act(async () => root.unmount());
  });
});
