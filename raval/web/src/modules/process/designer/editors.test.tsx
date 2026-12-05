// Small editors of the designer's properties panel. Run: npx vitest run src/modules/process/designer
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderRoutes } from "../testing";
import { DurationInput, durationParts } from "./editors";

afterEach(() => { document.body.innerHTML = ""; });

const show = (node: React.ReactNode) => renderRoutes([{ path: "/", element: node }], "/");

describe("DurationInput", () => {
  it("reads one-part durations as number and unit, anything else as text", () => {
    expect(durationParts("P3D")).toEqual({ n: 3, unit: "D" });
    expect(durationParts("PT4H")).toEqual({ n: 4, unit: "H" });
    expect(durationParts("PT30M")).toEqual({ n: 30, unit: "M" });
    expect(durationParts("")).toEqual({ n: null, unit: "D" });
    expect(durationParts(undefined)).toEqual({ n: null, unit: "D" });
    expect(durationParts("P1DT4H")).toBeNull();
    expect(durationParts("PT1H30M")).toBeNull();
    expect(durationParts("P1DT2H30M")).toBeNull();
    expect(durationParts("${followUp}")).toBeNull();
  });

  it("shows a combined duration in full (P1DT4H is not «1 روز»), so editing cannot drop its hours", async () => {
    const onChange = vi.fn();
    const page = await show(<DurationInput value="P1DT4H" onChange={onChange} />);
    expect(page.div.querySelector(".ant-input-number")).toBeNull();
    expect(page.div.querySelector("input")!.value).toBe("P1DT4H");
    await page.unmount();
  });

  it("keeps the number and unit picker for one-part durations", async () => {
    const page = await show(<DurationInput value="PT4H" />);
    expect(page.div.querySelector<HTMLInputElement>(".ant-input-number input")!.value).toBe("4");
    expect(page.div.textContent).toContain("ساعت");
    await page.unmount();
  });
});
