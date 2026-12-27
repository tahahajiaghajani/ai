// bpmn-js wrappers: a modeler for the designer and a viewer for case pages. The raval moddle extension keeps
// each element's settings as JSON in <raval:config> (read by the server's BpmnParser). The bpmn.io watermark
// stays visible as its licence requires. Both open a diagram at a size its labels can be read (readableViewbox) and
// carry zoom buttons; a drag moves the canvas, Ctrl with the wheel zooms. Both draw with the diagrams' look (look.ts,
// renderer.ts, diagram.css): each kind of element in its colours over a dotted grid, a case's diagram in the quiet
// status tone under its highlights.
import { forwardRef, useEffect, useImperativeHandle, useRef, type CSSProperties, type RefObject } from "react";
import { Button, Tooltip } from "antd";
import { CompressOutlined, ZoomInOutlined, ZoomOutOutlined } from "@ant-design/icons";
import BpmnModeler from "bpmn-js/lib/Modeler";
import NavigatedViewer from "bpmn-js/lib/NavigatedViewer";
import "bpmn-js/dist/assets/diagram-js.css";
import "bpmn-js/dist/assets/bpmn-js.css";
import "bpmn-js/dist/assets/bpmn-font/css/bpmn.css";
import "./diagram.css";
import { faNum } from "@/lib/persian";
import { lookVars, TEXT, type Tone } from "./look";
import { lookModule } from "./renderer";
import ravalModdle from "./ravalModdle.json";

export type BpmnElement = any;

/** The raval config of a business object (empty object when absent). */
export function readConfig(bo: any): Record<string, any> {
  const ext = bo?.extensionElements?.values?.find((v: any) => v.$type === "raval:Config");
  if (!ext?.value) return {};
  try {
    const v = JSON.parse(ext.value);
    return v && typeof v === "object" ? v : {};
  } catch {
    return {};
  }
}

const isEmptyValue = (v: unknown) =>
  v === undefined || v === null || v === "" || (Array.isArray(v) && v.length === 0) || (typeof v === "object" && !Array.isArray(v) && Object.keys(v as object).length === 0);

/** Drops empty values so the XML stays small and readable. */
export function cleanConfig(cfg: Record<string, any>): Record<string, any> {
  const out: Record<string, any> = {};
  for (const [k, v] of Object.entries(cfg)) {
    if (v && typeof v === "object" && !Array.isArray(v)) {
      const inner = cleanConfig(v);
      if (!isEmptyValue(inner)) out[k] = inner;
    } else if (!isEmptyValue(v)) out[k] = v;
  }
  return out;
}

/** Writes the raval config of an element through the command stack (undo/redo work). */
export function writeConfig(modeler: any, element: BpmnElement, cfg: Record<string, any>) {
  const modeling = modeler.get("modeling");
  const moddle = modeler.get("moddle");
  const bo = element.businessObject;
  const others = (bo.extensionElements?.values ?? []).filter((v: any) => v.$type !== "raval:Config");
  const clean = cleanConfig(cfg);
  const values = Object.keys(clean).length ? [...others, moddle.create("raval:Config", { value: JSON.stringify(clean) })] : others;
  const ext = values.length ? moddle.create("bpmn:ExtensionElements", { values }) : undefined;
  modeling.updateProperties(element, { extensionElements: ext });
}

export function formalExpression(modeler: any, body: string | undefined | null) {
  if (!body || !body.trim()) return undefined;
  return modeler.get("moddle").create("bpmn:FormalExpression", { body: body.trim() });
}

/**
 * Why bpmn-js could not open a diagram, in Persian: its own messages are the XML parser's English («unparsable content …
 * nested error: missing start tag»). The parser counts lines and columns from zero.
 */
export function importErrorMessage(e: unknown): string {
  const raw = String((e as any)?.message ?? e ?? "");
  if (raw.includes("failed to parse document as <bpmn:Definitions>")) return "این فایل یک نمودار BPMN 2.0 نیست.";
  if (raw.includes("no diagram to display")) return "این فایل نمودار قابل نمایشی ندارد (بخش BPMN DI در آن نیست).";
  if (raw.includes("unparsable content")) {
    const at = /line: (\d+)\s+column: (\d+)/.exec(raw);
    return `فایل XML خوانا نیست یا ناقص است${at ? ` (سطر ${faNum(+at[1] + 1)}، ستون ${faNum(+at[2] + 1)})` : ""}.`;
  }
  return "فایل BPMN درست نیست.";
}

export const elementType = (e: BpmnElement): string => (e?.type ?? "").replace(/^bpmn:/, "").replace(/^\w/, (c: string) => c.toLowerCase());

export interface ModelerHandle {
  modeler: () => any;
  saveXml: () => Promise<string>;
  importXml: (xml: string) => Promise<void>;
  select: (id: string) => void;
  mark: (markers: Record<string, string[]>) => void;
}

const MARKERS = ["raval-lint-error", "raval-lint-warning", "raval-done", "raval-active", "raval-incident"];

function applyMarkers(instance: any, markers: Record<string, string[]>) {
  const canvas = instance.get("canvas");
  const registry = instance.get("elementRegistry");
  registry.getAll().forEach((el: any) => MARKERS.forEach((m) => canvas.removeMarker(el.id, m)));
  for (const [marker, ids] of Object.entries(markers))
    for (const id of ids) if (registry.get(id)) canvas.addMarker(id, marker);
}

/** The smallest zoom a diagram opens at: below it its labels cannot be read. */
export const READABLE_ZOOM = 0.8;

interface Size { width: number; height: number }
export interface ViewBox extends Size { x: number; y: number }

/** Room kept between the diagram and the canvas's edges, in pixels. */
const MARGIN_X = 12;
const MARGIN_Y = 24;

/**
 * Where a canvas of `outer` pixels looks at a diagram drawn over `inner` (diagram units), with `room` pixels on its left or
 * right taken by tools (the modeler's palette): the whole diagram in the middle of the free room, at 100% at most — or,
 * when the whole would be smaller than `min` (READABLE_ZOOM), at that zoom from the start of the flow: the side of the
 * diagram its start event is on (the left without one) and, when it is taller than the canvas too, the height of the start
 * event (the top without one). The rest is a drag, a scroll or a zoom away. `min` 0 fits the whole diagram however small.
 */
export function readableViewbox(inner: ViewBox, outer: Size, room: { left?: number; right?: number } = {},
  start?: { x: number; y: number }, min = READABLE_ZOOM): ViewBox {
  const left = room.left ?? 0;
  const right = room.right ?? 0;
  const free = outer.width - left - right;
  const ratio = (space: number, size: number) => (size > 0 ? space / size : Infinity);
  const fit = Math.min(1, ratio(free - 2 * MARGIN_X, inner.width), ratio(outer.height - 2 * MARGIN_Y, inner.height));
  const scale = Math.max(fit, Math.min(1, min), 0.05);
  const width = outer.width / scale;
  const height = outer.height / scale;
  const freeUnits = free / scale;
  let x: number;
  if (inner.width + (2 * MARGIN_X) / scale <= freeUnits + 1e-6) x = inner.x - left / scale - (freeUnits - inner.width) / 2;
  else if (start && start.x > inner.x + inner.width / 2) x = inner.x + inner.width + (MARGIN_X + right) / scale - width;
  else x = inner.x - (MARGIN_X + left) / scale;
  let y: number;
  if (inner.height + (2 * MARGIN_Y) / scale <= height + 1e-6) y = inner.y - (height - inner.height) / 2;
  else {
    const top = inner.y - MARGIN_Y / scale;
    const bottom = inner.y + inner.height + MARGIN_Y / scale - height;
    y = start ? Math.min(Math.max(start.y - height / 2, top), bottom) : top;
  }
  return { x, y, width, height };
}

/** The centre of the flow's start: the leftmost start event outside sub-processes. */
function flowStart(instance: any): { x: number; y: number } | undefined {
  const starts = (instance.get("elementRegistry").filter((e: any) => e.type === "bpmn:StartEvent" && !e.labelTarget && !/SubProcess$/.test(e.parent?.type ?? "")) as any[])
    .sort((a, b) => a.x - b.x);
  const s = starts[0];
  return s ? { x: s.x + s.width / 2, y: s.y + s.height / 2 } : undefined;
}

/** The canvas's side the modeler's palette takes (none in the viewer, or before the canvas is laid out). */
function paletteRoom(container: HTMLElement | undefined): { left?: number; right?: number } {
  const palette = container?.querySelector<HTMLElement>(".djs-palette");
  if (!container || !palette) return {};
  const box = container.getBoundingClientRect();
  const p = palette.getBoundingClientRect();
  if (!p.width) return {};
  return p.left - box.left <= box.right - p.right ? { left: p.right - box.left + 16 } : { right: box.right - p.left + 16 };
}

/** Shows the diagram as readableViewbox decides (`min` 0: the whole of it). A canvas not laid out (a hidden tab) keeps
 *  bpmn-js's own fit. */
function showDiagram(instance: any, min = READABLE_ZOOM) {
  const canvas = instance.get("canvas");
  canvas.zoom("fit-viewport", "auto");
  const { inner, outer } = canvas.viewbox();
  if (!inner || !(outer?.width > 0) || !(outer?.height > 0)) return;
  canvas.viewbox(readableViewbox(inner, outer, paletteRoom(canvas.getContainer?.()), flowStart(instance), min));
}

/** What a modeler or viewer is made with besides its container: the raval moddle extension and the look in a tone. */
export function diagramOptions(tone: Tone) {
  return { moddleExtensions: { raval: ravalModdle }, additionalModules: [lookModule], textRenderer: TEXT, ravalLook: { tone } };
}

/** Grid spacing in diagram units (twice bpmn-js's snapping), and the closest its dots come on the screen. */
const GRID = 20;
const GRID_MIN_PX = 12;

/**
 * The dotted grid (diagram.css) under the diagram moves and scales with it: each change of the view box sets the dots'
 * spacing and offset on the canvas's element — a background, not a drawing, so a large diagram costs nothing more. The
 * spacing doubles while the dots would be closer than GRID_MIN_PX.
 */
export function followGrid(instance: any, canvas: HTMLElement | null) {
  const bus = instance?.get?.("eventBus", false);
  if (!bus || !canvas) return;
  bus.on("canvas.viewbox.changed", ({ viewbox }: { viewbox: ViewBox & { scale: number } }) => {
    if (!(viewbox?.scale > 0)) return;
    let size = GRID * viewbox.scale;
    while (size < GRID_MIN_PX) size *= 2;
    const offset = (units: number) => ((((-units * viewbox.scale - size / 2) % size) + size) % size).toFixed(2);
    canvas.style.setProperty("--bpmn-grid-size", `${size.toFixed(2)}px`);
    canvas.style.setProperty("--bpmn-grid-x", `${offset(viewbox.x)}px`);
    canvas.style.setProperty("--bpmn-grid-y", `${offset(viewbox.y)}px`);
  });
}

/** Zoom in, zoom out and the whole diagram, at the canvas's top right (the palette is at its left, bpmn.io's mark at its
 *  bottom right). */
function ZoomButtons({ instance }: { instance: () => any }) {
  const run = (f: (i: any) => void) => () => {
    const i = instance();
    if (!i) return;
    try {
      f(i);
    } catch {
      /* nothing imported yet */
    }
  };
  const buttons = [
    { title: "بزرگ‌نمایی", icon: <ZoomInOutlined />, onClick: run((i) => i.get("zoomScroll").stepZoom(1)) },
    { title: "کوچک‌نمایی", icon: <ZoomOutOutlined />, onClick: run((i) => i.get("zoomScroll").stepZoom(-1)) },
    { title: "نمایش کل نمودار", icon: <CompressOutlined />, onClick: run((i) => showDiagram(i, 0)) },
  ];
  return (
    <div className="raval-zoom">
      {buttons.map((b) => (
        <Tooltip key={b.title} title={b.title} placement="left">
          <Button type="text" icon={b.icon} aria-label={b.title} onClick={b.onClick} />
        </Tooltip>
      ))}
    </div>
  );
}

/** The frame of a diagram: bpmn-js draws into its own element, the zoom buttons float over it; the look's colours are
 *  CSS variables on it (diagram.css). */
function Frame({ canvas, instance, style }: { canvas: RefObject<HTMLDivElement | null>; instance: () => any; style?: CSSProperties }) {
  return (
    <div className="bpmn-host" style={{ position: "relative", ...(lookVars() as CSSProperties), ...style }}>
      <div ref={canvas} className="bpmn-canvas" style={{ position: "absolute", inset: 0 }} />
      <ZoomButtons instance={instance} />
    </div>
  );
}

/** The designer's canvas. */
export const BpmnModelerView = forwardRef<ModelerHandle, { xml: string; onSelect?: (e: BpmnElement | null) => void; onChange?: () => void; onError?: (msg: string) => void }>(
  function BpmnModelerView({ xml, onSelect, onChange, onError }, ref) {
    const host = useRef<HTMLDivElement>(null);
    const modeler = useRef<any>(null);
    const callbacks = useRef({ onSelect, onChange, onError });
    callbacks.current = { onSelect, onChange, onError };

    useEffect(() => {
      const m = new BpmnModeler({ container: host.current!, ...diagramOptions("kinds") });
      modeler.current = m;
      followGrid(m, host.current);
      m.on("selection.changed", (e: any) => callbacks.current.onSelect?.(e.newSelection?.[0] ?? null));
      m.on("commandStack.changed", () => callbacks.current.onChange?.());
      return () => m.destroy();
    }, []);

    useEffect(() => {
      const m = modeler.current;
      if (!m || !xml) return;
      m.importXML(xml)
        .then(() => showDiagram(m))
        .catch((e: any) => {
          console.warn("bpmn import:", e); // the parser's own text, for support
          callbacks.current.onError?.(`نمودار باز نشد: ${importErrorMessage(e)}`);
        });
    }, [xml]);

    useImperativeHandle(ref, () => ({
      modeler: () => modeler.current,
      saveXml: async () => {
        // a label still being edited on the canvas belongs to the diagram that is saved
        const editing = modeler.current.get("directEditing", false);
        if (editing?.isActive()) editing.complete();
        return (await modeler.current.saveXML({ format: true })).xml;
      },
      importXml: async (x: string) => {
        await modeler.current.importXML(x);
        showDiagram(modeler.current);
      },
      select: (id: string) => {
        const el = modeler.current.get("elementRegistry").get(id);
        if (!el) return;
        modeler.current.get("selection").select(el);
        try { modeler.current.get("canvas").scrollToElement(el); } catch { /* not every element scrolls */ }
      },
      mark: (markers) => applyMarkers(modeler.current, markers),
    }));

    return <Frame canvas={host} instance={() => modeler.current} />;
  },
);

/**
 * Read-only diagram, opened as the designer opens it: a version or a preview in the colours of its kinds, a case's
 * diagram (done, active or incident given) in the quiet status tone, so that its highlighted steps are what stands out.
 */
export function BpmnViewerView({ xml, done: doneIds, active: activeIds, incident: incidentIds, onClick, height = 460, tone }: {
  xml: string;
  done?: string[];
  active?: string[];
  incident?: string[];
  onClick?: (id: string) => void;
  height?: number;
  tone?: Tone;
}) {
  const host = useRef<HTMLDivElement>(null);
  const viewer = useRef<any>(null);
  const click = useRef(onClick);
  click.current = onClick;
  const look = useRef<Tone>(tone ?? (doneIds || activeIds || incidentIds ? "status" : "kinds"));
  const done = doneIds ?? [];
  const active = activeIds ?? [];
  const incident = incidentIds ?? [];

  useEffect(() => {
    const v = new NavigatedViewer({ container: host.current!, ...diagramOptions(look.current) });
    viewer.current = v;
    followGrid(v, host.current);
    v.on("element.click", (e: any) => click.current?.(e.element.id));
    return () => v.destroy();
  }, []);

  useEffect(() => {
    const v = viewer.current;
    if (!v || !xml) return;
    v.importXML(xml)
      .then(() => {
        showDiagram(v);
        applyMarkers(v, { "raval-done": done.filter((x) => !active.includes(x)), "raval-active": active, "raval-incident": incident });
      })
      .catch(() => { /* a broken diagram leaves the area empty; the timeline still shows the case */ });
  }, [xml, done.join(), active.join(), incident.join()]);

  return <Frame canvas={host} instance={() => viewer.current} style={{ height, minHeight: height }} />;
}
