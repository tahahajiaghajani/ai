// PNG of a chart: never asked of the page's chart above its own pixel ratio (ECharts would redraw it outside the page,
// where Persian labels mixing numbers and words come out reversed). Run: npx vitest run src/modules/reports
import { afterEach, describe, expect, it, vi } from "vitest";

const init = vi.fn();
vi.mock("echarts", () => ({ init: (...args: unknown[]) => init(...args) }));

import { chartPng } from "./png";

function pageChart(dpr: number) {
  return {
    getDevicePixelRatio: () => dpr,
    getWidth: () => 600,
    getHeight: () => 300,
    getOption: () => ({ series: [{ type: "bar", data: [1, 2] }] }),
    getDataURL: vi.fn((o: { pixelRatio: number }) => `page@${o.pixelRatio}`),
  };
}

afterEach(() => {
  init.mockReset();
  document.body.innerHTML = "";
});

describe("chart images", () => {
  it("are drawn by a copy in the page at twice the size on a 100% screen", () => {
    const copy = { setOption: vi.fn(), getDataURL: vi.fn((o: { pixelRatio: number }) => `copy@${o.pixelRatio}`), dispose: vi.fn() };
    let host: HTMLElement | undefined;
    init.mockImplementation((el: HTMLElement, _theme: unknown, opts: { devicePixelRatio: number; width: number; height: number }) => {
      host = el;
      expect(el.isConnected).toBe(true); // in the page: its canvases lay text out right to left like the screen's
      expect(opts).toMatchObject({ devicePixelRatio: 2, width: 600, height: 300 });
      return copy;
    });
    const chart = pageChart(1);
    expect(chartPng(chart as any)).toBe("copy@2");
    expect(chart.getDataURL).not.toHaveBeenCalled();
    expect(copy.setOption).toHaveBeenCalledWith({ series: [{ type: "bar", data: [1, 2] }], animation: false });
    expect(copy.dispose).toHaveBeenCalled();
    expect(host?.isConnected).toBe(false);
  });

  it("use the page's chart on a screen sharp enough", () => {
    const chart = pageChart(2);
    expect(chartPng(chart as any)).toBe("page@2");
    expect(init).not.toHaveBeenCalled();
  });

  it("fall back to the screen's own pixels when no copy can be drawn", () => {
    init.mockImplementation(() => { throw new Error("no canvas"); });
    const chart = pageChart(1);
    expect(chartPng(chart as any)).toBe("page@1");
    expect(document.body.children.length).toBe(0);
  });
});
