// bpmn-js wrappers: a modeler for the designer and a viewer for case pages. The raval moddle extension keeps
// each element's settings as JSON in <raval:config> (read by the server's BpmnParser). The bpmn.io watermark
// stays visible as its licence requires.
import { forwardRef, useEffect, useImperativeHandle, useRef } from "react";
import BpmnModeler from "bpmn-js/lib/Modeler";
import NavigatedViewer from "bpmn-js/lib/NavigatedViewer";
import "bpmn-js/dist/assets/diagram-js.css";
import "bpmn-js/dist/assets/bpmn-js.css";
import "bpmn-js/dist/assets/bpmn-font/css/bpmn.css";
import { faNum } from "@/lib/persian";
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

/** The designer's canvas. */
/**
 * The diagram fitted to the canvas beside bpmn-js's palette, in the middle of the room the palette leaves: "fit-viewport"
 * alone uses the whole canvas, and the palette over its side then hides the start of a wide process. Never above 100%,
 * as "fit-viewport"; without a palette or a laid-out canvas (a hidden tab) the plain fit stays.
 */
function fitBesidePalette(m: any) {
  const canvas = m.get("canvas");
  canvas.zoom("fit-viewport", "auto");
  const container: HTMLElement | undefined = canvas.getContainer?.();
  const palette = container?.querySelector<HTMLElement>(".djs-palette");
  const { inner, outer } = canvas.viewbox();
  if (!container || !palette || !inner?.width || !inner?.height || !outer?.width || !outer?.height) return;
  const box = container.getBoundingClientRect();
  const p = palette.getBoundingClientRect();
  if (!p.width) return;
  const onLeft = p.left - box.left <= box.right - p.right;
  const reserved = (onLeft ? p.right - box.left : box.right - p.left) + 16;
  const scale = Math.min(1, (outer.width - reserved - 24) / inner.width, (outer.height - 48) / inner.height);
  if (!(scale > 0)) return;
  const free = (outer.width - reserved) / scale;
  const height = outer.height / scale;
  canvas.viewbox({
    x: inner.x - (onLeft ? reserved / scale : 0) - (free - inner.width) / 2,
    y: inner.y - (height - inner.height) / 2,
    width: outer.width / scale,
    height,
  });
}

export const BpmnModelerView = forwardRef<ModelerHandle, { xml: string; onSelect?: (e: BpmnElement | null) => void; onChange?: () => void; onError?: (msg: string) => void }>(
  function BpmnModelerView({ xml, onSelect, onChange, onError }, ref) {
    const host = useRef<HTMLDivElement>(null);
    const modeler = useRef<any>(null);
    const callbacks = useRef({ onSelect, onChange, onError });
    callbacks.current = { onSelect, onChange, onError };

    useEffect(() => {
      const m = new BpmnModeler({ container: host.current!, moddleExtensions: { raval: ravalModdle } });
      modeler.current = m;
      m.on("selection.changed", (e: any) => callbacks.current.onSelect?.(e.newSelection?.[0] ?? null));
      m.on("commandStack.changed", () => callbacks.current.onChange?.());
      return () => m.destroy();
    }, []);

    useEffect(() => {
      const m = modeler.current;
      if (!m || !xml) return;
      m.importXML(xml)
        .then(() => fitBesidePalette(m))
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
        fitBesidePalette(modeler.current);
      },
      select: (id: string) => {
        const el = modeler.current.get("elementRegistry").get(id);
        if (!el) return;
        modeler.current.get("selection").select(el);
        try { modeler.current.get("canvas").scrollToElement(el); } catch { /* not every element scrolls */ }
      },
      mark: (markers) => applyMarkers(modeler.current, markers),
    }));

    return <div ref={host} className="bpmn-host" />;
  },
);

/** Read-only diagram of a case with highlighted steps (done, active, incident). */
export function BpmnViewerView({ xml, done = [], active = [], incident = [], onClick, height = 460 }: {
  xml: string;
  done?: string[];
  active?: string[];
  incident?: string[];
  onClick?: (id: string) => void;
  height?: number;
}) {
  const host = useRef<HTMLDivElement>(null);
  const viewer = useRef<any>(null);
  const click = useRef(onClick);
  click.current = onClick;

  useEffect(() => {
    const v = new NavigatedViewer({ container: host.current!, moddleExtensions: { raval: ravalModdle } });
    viewer.current = v;
    v.on("element.click", (e: any) => click.current?.(e.element.id));
    return () => v.destroy();
  }, []);

  useEffect(() => {
    const v = viewer.current;
    if (!v || !xml) return;
    v.importXML(xml)
      .then(() => {
        v.get("canvas").zoom("fit-viewport", "auto");
        applyMarkers(v, { "raval-done": done.filter((x) => !active.includes(x)), "raval-active": active, "raval-incident": incident });
      })
      .catch(() => { /* a broken diagram leaves the area empty; the timeline still shows the case */ });
  }, [xml, done.join(), active.join(), incident.join()]);

  return <div ref={host} className="bpmn-host" style={{ height, minHeight: height }} />;
}
