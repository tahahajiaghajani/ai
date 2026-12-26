import * as echarts from "echarts";
import type { EChartsType } from "echarts";

/**
 * A PNG of a chart as it is drawn on the page, at least twice its size. Asked for a pixel ratio above the screen's,
 * ECharts redraws the chart on a canvas outside the page, whose text direction is left to right: Persian labels that mix
 * numbers and words («۱۸ میلیارد ریال») come out reversed on a 100% office screen. So a copy is drawn hidden in the page
 * at that ratio, and the image is composed from its canvases like the screen's.
 */
export function chartPng(inst: EChartsType, scale = 2): string {
  const opts = { type: "png" as const, backgroundColor: "#fff" };
  const dpr = inst.getDevicePixelRatio();
  if (dpr >= scale) return inst.getDataURL({ ...opts, pixelRatio: dpr });
  const width = inst.getWidth();
  const height = inst.getHeight();
  const host = document.createElement("div");
  host.setAttribute("aria-hidden", "true");
  host.style.cssText = `position:fixed;left:-100000px;top:0;width:${width}px;height:${height}px;pointer-events:none`;
  document.body.appendChild(host);
  let copy: EChartsType | undefined;
  try {
    copy = echarts.init(host, null, { renderer: "canvas", devicePixelRatio: scale, width, height });
    copy.setOption({ ...inst.getOption(), animation: false });
    return copy.getDataURL({ ...opts, pixelRatio: scale });
  } catch {
    return inst.getDataURL({ ...opts, pixelRatio: dpr }); // the screen's own pixels: smaller, still right to left
  } finally {
    copy?.dispose();
    host.remove();
  }
}
