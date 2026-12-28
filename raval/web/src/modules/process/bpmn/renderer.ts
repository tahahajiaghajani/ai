// The diagrams' look (look.ts) drawn: a diagram-js renderer above bpmn-js's own that hands it each element's colours —
// unless the model gives the element colours of its own (bioc or color DI), which bpmn-js then draws as before —, and
// after it sets the label ink, the stroke widths and a soft shade under each step. Only the drawing changes: nothing
// here touches the model, so a saved diagram has none of these colours. The drawing is done once per change of an
// element (bpmn-js redraws only what changed); panning and zooming draw nothing.
import BaseRenderer from "diagram-js/lib/draw/BaseRenderer";
import { isEventSubProcess, isExpanded } from "bpmn-js/lib/util/DiUtil";
import { colours, INK, kindOf, SHADE, strokeWidth, type Tone } from "./look";

const SVG = "http://www.w3.org/2000/svg";

/** Above bpmn-js's BpmnRenderer (1000), which draws what this one hands it. */
const PRIORITY = 1500;

/** bpmn-js's corner radius of activities. */
const RADIUS = 10;

/** The width bpmn-js sizes its arrowheads for: a thinner line keeps arrowheads of the same size. */
const ARROW_LINE = 2;

export interface LookConfig {
  tone?: Tone;
}

const diGet = (di: any, key: string): string | undefined => di?.get?.(key) || undefined;
/** The fill and stroke the model gives an element (bpmn-js's getFillColor and getStrokeColor read the same). */
const ownFill = (di: any) => diGet(di, "color:background-color") ?? diGet(di, "bioc:fill");
const ownStroke = (di: any) => diGet(di, "color:border-color") ?? diGet(di, "bioc:stroke");
const ownLabel = (di: any) => diGet(di?.get?.("label"), "color:color");

/** Kinds that are steps: they get the shade (not data, notes, pools or areas). */
const STEPS = ["start", "end", "event", "human", "system", "call", "gateway"];

function svg(tag: string, attrs: Record<string, string | number>): SVGElement {
  const node = document.createElementNS(SVG, tag) as SVGElement;
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, String(v));
  return node;
}

export class LookRenderer extends BaseRenderer {
  static $inject = ["eventBus", "bpmnRenderer", "config.ravalLook"];

  private bpmn: any;
  private tone: Tone;

  constructor(eventBus: any, bpmnRenderer: any, config?: LookConfig) {
    super(eventBus, PRIORITY);
    this.bpmn = bpmnRenderer;
    this.tone = config?.tone ?? "kinds";
  }

  canRender(element: any): boolean {
    return this.bpmn.canRender(element);
  }

  /** What the look hands bpmn-js for an element: a kind's colours where the model has none of its own. */
  private theme(element: any): Record<string, string> {
    const di = element.di;
    if (element.type === "label") return ownStroke(di) ? {} : { stroke: INK };
    const kind = kindOf(element.type);
    if (!kind) return {};
    const c = colours(kind, this.tone);
    const theme: Record<string, string> = {};
    if (!ownFill(di)) theme.fill = c.fill;
    if (!ownStroke(di)) theme.stroke = c.stroke;
    return theme;
  }

  drawShape(parentGfx: SVGElement, element: any, attrs: Record<string, any> = {}): SVGElement {
    const theme = this.theme(element);
    const main: SVGElement = this.bpmn.drawShape(parentGfx, element, { ...theme, ...attrs });
    // bpmn-js writes a label in the stroke it was handed: the look's labels are ink, or the model's own label colour
    if (theme.stroke && attrs.stroke === undefined) {
      const ink = ownLabel(element.di) ?? INK;
      for (const node of Array.from(parentGfx.children))
        if (node.tagName.toLowerCase() === "text" && node.classList.contains("djs-label")) (node as SVGElement).style.setProperty("fill", ink);
    }
    if (element.type === "label" || !main) return main;
    const width = strokeWidth(element.type, isEventSubProcess(element));
    if (width !== undefined) main.style.setProperty("stroke-width", `${width}px`);
    this.shade(parentGfx, element, main);
    return main;
  }

  /** A step's shade: its outline once more under it, a little lower, as a wide stroke in a barely visible ink — what
   *  shows of it is a soft band along the lower edge (diagram.css hides it while the step is dragged or is a drop or
   *  connect target; process.css makes it the halo of a case's current or failed step). No filter: it costs nothing
   *  when the canvas moves. */
  private shade(parentGfx: SVGElement, element: any, main: SVGElement) {
    const kind = kindOf(element.type);
    if (!kind || !STEPS.includes(kind) || element.type === "bpmn:BoundaryEvent") return;
    if (kind === "call" && isExpanded(element)) return;
    if (parentGfx.firstChild !== main) return;
    const { width: w, height: h } = element;
    const node =
      kind === "gateway" ? svg("polygon", { points: `${w / 2},0 ${w},${h / 2} ${w / 2},${h} 0,${h / 2}` })
      : kind === "human" || kind === "system" || kind === "call" ? svg("rect", { x: 0, y: 0, width: w, height: h, rx: RADIUS, ry: RADIUS })
      : svg("circle", { cx: w / 2, cy: h / 2, r: Math.round((w + h) / 4) });
    node.setAttribute("class", "raval-shadow");
    node.setAttribute("transform", `translate(0 ${SHADE.drop})`);
    node.style.setProperty("fill", "none");
    node.style.setProperty("stroke", SHADE.stroke);
    node.style.setProperty("stroke-width", `${SHADE.width}px`);
    node.style.setProperty("stroke-opacity", String(SHADE.opacity));
    node.style.setProperty("stroke-linejoin", "round");
    parentGfx.insertBefore(node, main);
  }

  drawConnection(parentGfx: SVGElement, element: any, attrs: Record<string, any> = {}): SVGElement {
    const line: SVGElement = this.bpmn.drawConnection(parentGfx, element, { ...this.theme(element), ...attrs });
    const width = strokeWidth(element.type);
    if (line && width !== undefined) {
      line.style.setProperty("stroke-width", `${width}px`);
      // a marker is sized in the line's widths (bpmn-js keeps each connection's markers in its own visual)
      for (const marker of Array.from(parentGfx.querySelectorAll("marker")))
        for (const key of ["markerWidth", "markerHeight"]) {
          const size = parseFloat(marker.getAttribute(key) ?? "");
          if (size > 0) marker.setAttribute(key, String((size * ARROW_LINE) / width));
        }
    }
    return line;
  }

  getShapePath(shape: any): string {
    return this.bpmn.getShapePath(shape);
  }

  getConnectionPath(connection: any): string {
    return this.bpmn.getConnectionPath(connection);
  }
}

/** The diagram-js module of the look; its tone is the instance's `ravalLook` option. */
export const lookModule = {
  __init__: ["ravalLookRenderer"],
  ravalLookRenderer: ["type", LookRenderer],
};
