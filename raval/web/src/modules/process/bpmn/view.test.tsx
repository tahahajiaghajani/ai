// How the designer and the case pages open a diagram: whole when that is readable, else at a readable zoom from the start
// of the flow (a wide process fitted whole was too small to read), with zoom buttons over the canvas.
// Run: npx vitest run src/modules/process/bpmn
import { afterEach, describe, expect, it, vi } from "vitest";
import { createRef } from "react";
import { BpmnModelerView, BpmnViewerView, READABLE_ZOOM, readableViewbox, type ModelerHandle, type ViewBox } from "./bpmn";
import { click, renderRoutes, waitFor } from "../testing";

/** bpmn-js stands in: a canvas that records the view it is given, a registry with one start event. */
const fake = vi.hoisted(() => {
  const state = {
    inner: { x: 0, y: 0, width: 2400, height: 300 },
    outer: { width: 800, height: 460 },
    start: { type: "bpmn:StartEvent", x: 18, y: 132, width: 36, height: 36, parent: { type: "bpmn:Process" } } as any,
    views: [] as any[],
    steps: [] as number[],
  };
  class Diagram {
    container: HTMLElement;
    constructor(options: { container: HTMLElement }, palette = false) {
      const djs = document.createElement("div");
      djs.className = "djs-container";
      djs.getBoundingClientRect = () => ({ left: 0, right: state.outer.width, top: 0, bottom: state.outer.height, width: state.outer.width, height: state.outer.height }) as DOMRect;
      if (palette) {
        const p = document.createElement("div");
        p.className = "djs-palette";
        p.getBoundingClientRect = () => ({ left: 10, right: 58, top: 10, bottom: 300, width: 48, height: 290 }) as DOMRect;
        djs.appendChild(p);
      }
      options.container.appendChild(djs);
      this.container = djs;
    }
    on() {}
    destroy() {}
    async importXML() {}
    get(name: string) {
      if (name === "canvas")
        return {
          zoom: () => {},
          viewbox: (box?: ViewBox) => (box ? void state.views.push(box) : { inner: state.inner, outer: state.outer }),
          getContainer: () => this.container,
          addMarker: () => {},
          removeMarker: () => {},
        };
      if (name === "elementRegistry")
        return { filter: (f: (e: any) => boolean) => [state.start, { type: "label", labelTarget: state.start }].filter(f), getAll: () => [], get: () => undefined };
      if (name === "zoomScroll") return { stepZoom: (d: number) => void state.steps.push(d) };
      return undefined;
    }
  }
  class Modeler extends Diagram {
    constructor(options: { container: HTMLElement }) {
      super(options, true);
    }
  }
  return { state, Diagram, Modeler };
});

vi.mock("bpmn-js/lib/NavigatedViewer", () => ({ default: fake.Diagram }));
vi.mock("bpmn-js/lib/Modeler", () => ({ default: fake.Modeler }));

afterEach(() => {
  fake.state.views.length = 0;
  fake.state.steps.length = 0;
  document.body.innerHTML = "";
});

const zoomOf = (box: ViewBox, outer = { width: 800, height: 460 }) => outer.width / box.width;

describe("readableViewbox", () => {
  const outer = { width: 800, height: 460 };

  it("shows a diagram that fits whole, in the middle and at 100% at most", () => {
    const box = readableViewbox({ x: 100, y: 50, width: 400, height: 200 }, outer);
    expect(box).toEqual({ x: -100, y: -80, width: 800, height: 460 });
    // a little wider than the canvas: smaller than 100% but readable, still whole and in the middle
    const medium = readableViewbox({ x: 0, y: 0, width: 900, height: 300 }, outer);
    expect(zoomOf(medium)).toBeCloseTo(776 / 900);
    expect(medium.x).toBeLessThan(0);
    expect(medium.x + medium.width).toBeGreaterThan(900);
  });

  it("opens a wide process at a readable zoom from its start, the rest a drag away", () => {
    const inner = { x: 0, y: 0, width: 2400, height: 300 };
    const box = readableViewbox(inner, outer, {}, { x: 36, y: 150 });
    expect(zoomOf(box)).toBeCloseTo(READABLE_ZOOM);
    expect(box.x).toBeCloseTo(-15); // its left edge, a margin in
    expect(box.y).toBeCloseTo(-137.5); // its height fits: in the middle
    // drawn from the right: its right edge
    const fromRight = readableViewbox(inner, outer, {}, { x: 2380, y: 150 });
    expect(fromRight.x + fromRight.width).toBeCloseTo(2415);
    // beside the palette
    expect(readableViewbox(inner, outer, { left: 74 }, { x: 36, y: 150 }).x).toBeCloseTo(-(12 + 74) / READABLE_ZOOM);
    // asked for the whole: as small as it takes, in the middle
    const whole = readableViewbox(inner, outer, {}, { x: 36, y: 150 }, 0);
    expect(zoomOf(whole)).toBeCloseTo(776 / 2400);
  });

  it("follows the start event down a tall diagram", () => {
    const box = readableViewbox({ x: 0, y: 0, width: 600, height: 2000 }, outer, {}, { x: 300, y: 1500 });
    expect(zoomOf(box)).toBeCloseTo(READABLE_ZOOM);
    expect(box.x).toBeCloseTo(-200);
    expect(box.y).toBeCloseTo(1500 - 287.5);
    // without a start event: its top
    expect(readableViewbox({ x: 0, y: 0, width: 600, height: 2000 }, outer).y).toBeCloseTo(-30);
  });

  it("never opens below the readable zoom nor above 100%", () => {
    for (const width of [10, 300, 800, 1200, 5000])
      for (const height of [10, 200, 460, 3000]) {
        const z = zoomOf(readableViewbox({ x: 0, y: 0, width, height }, outer));
        expect(z).toBeGreaterThanOrEqual(READABLE_ZOOM - 1e-9);
        expect(z).toBeLessThanOrEqual(1);
      }
  });
});

describe("the diagram views", () => {
  it("open a case's wide diagram readable from its start, and zoom with the buttons", async () => {
    const page = await renderRoutes([{ path: "*", element: <BpmnViewerView xml="<definitions/>" height={460} /> }], "/");
    await waitFor(() => fake.state.views.length === 1, "the view");
    const opened = fake.state.views[0];
    expect(zoomOf(opened)).toBeCloseTo(READABLE_ZOOM);
    expect(opened.x).toBeCloseTo(-15);
    // the canvas inside its frame, the buttons over it
    expect(page.div.querySelector(".bpmn-host > .bpmn-canvas > .djs-container")).not.toBeNull();
    const zoom = (label: string) => page.div.querySelector<HTMLButtonElement>(`.bpmn-host .raval-zoom button[aria-label="${label}"]`)!;
    await click(zoom("بزرگ‌نمایی"));
    await click(zoom("کوچک‌نمایی"));
    expect(fake.state.steps).toEqual([1, -1]);
    await click(zoom("نمایش کل نمودار"));
    expect(fake.state.views).toHaveLength(2);
    expect(zoomOf(fake.state.views[1])).toBeCloseTo(776 / 2400);
    await page.unmount();
  });

  it("open the designer's diagram beside the palette, also after an import", async () => {
    const ref = createRef<ModelerHandle>();
    const page = await renderRoutes([{ path: "*", element: <BpmnModelerView ref={ref} xml="<definitions/>" /> }], "/");
    await waitFor(() => fake.state.views.length === 1, "the view");
    // the palette's right edge (58) and a gap of 16, then the margin
    expect(fake.state.views[0].x).toBeCloseTo(-(12 + 74) / READABLE_ZOOM);
    expect(page.div.querySelectorAll(".raval-zoom button")).toHaveLength(3);
    await ref.current!.importXml("<definitions/>");
    expect(fake.state.views).toHaveLength(2);
    expect(fake.state.views[1]).toEqual(fake.state.views[0]);
    await page.unmount();
  });
});
