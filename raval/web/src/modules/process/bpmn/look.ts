// The diagrams' look (docs/spec/DEMO.md §5): what each kind of BPMN element is drawn in — a soft fill and a stroke of
// one hue: start events green, end events red, intermediate and boundary events amber, people's work the brand's indigo,
// the system's work violet, calls and sub-processes slate, gateways orange, data and notes neutral — the ink of labels,
// the widths of strokes, and the quiet «status» tone of a case's diagram, where only its done, current and failed steps
// (process.css) carry colour. These are a figure's colours, as a chart's series are (app/palette.test.ts, DATA_COLOURS):
// renderer.ts draws with them and the canvas's tools (diagram.css) read the same through lookVars. A colour a person gave
// an element in the model (bioc or color DI) is the element's own and wins; none of these is ever written into the XML.
import { BRAND, FONT, theme } from "@/app/theme";

/** How a diagram is drawn: by kind (the designer, a version, a preview), or quiet for a case's progress. */
export type Tone = "kinds" | "status";

export type Kind =
  | "start" | "end" | "event" | "human" | "system" | "call" | "gateway" | "data" | "note" | "pool" | "flow" | "message" | "association";

export interface Colours {
  fill: string;
  stroke: string;
}

/** Each kind's soft fill and stroke. */
export const KINDS: Record<Kind, Colours> = {
  start: { fill: "#e6fcf5", stroke: "#0ca678" },
  end: { fill: "#fff5f5", stroke: theme.token!.colorError! },
  event: { fill: "#fff9db", stroke: "#f08c00" },
  human: { fill: "#edf2ff", stroke: BRAND.primary },
  system: { fill: "#f3f0ff", stroke: "#7048e8" },
  call: { fill: "#f1f5f9", stroke: "#64748b" },
  gateway: { fill: "#fff4e6", stroke: "#f76707" },
  data: { fill: "#ffffff", stroke: "#868e96" },
  note: { fill: "#ffffff", stroke: "#868e96" },
  pool: { fill: "#ffffff", stroke: "#adb5bd" },
  flow: { fill: "#ffffff", stroke: "#64748b" },
  message: { fill: "#ffffff", stroke: "#868e96" },
  association: { fill: "#ffffff", stroke: "#868e96" },
};

/** A case's diagram: every step white with a slate stroke, so that its highlights are the colour on it. */
export const STATUS: Colours = { fill: "#ffffff", stroke: "#94a3b8" };

/** Labels: one dark ink, readable on every fill. */
export const INK = "#1f2937";

/** The shade under steps: a soft band of the side menu's deep indigo along the step's lower edge, barely there. */
export const SHADE = { stroke: "#1b2559", opacity: 0.07, width: 4, drop: 2 };

/** The canvas's dots. */
export const GRID = "#d3d9e6";

const TYPES: Record<string, Kind> = {
  StartEvent: "start",
  EndEvent: "end",
  IntermediateCatchEvent: "event",
  IntermediateThrowEvent: "event",
  BoundaryEvent: "event",
  Task: "human",
  UserTask: "human",
  ManualTask: "human",
  ServiceTask: "system",
  ScriptTask: "system",
  BusinessRuleTask: "system",
  SendTask: "system",
  ReceiveTask: "system",
  CallActivity: "call",
  SubProcess: "call",
  Transaction: "call",
  AdHocSubProcess: "call",
  ExclusiveGateway: "gateway",
  InclusiveGateway: "gateway",
  ParallelGateway: "gateway",
  EventBasedGateway: "gateway",
  ComplexGateway: "gateway",
  DataObjectReference: "data",
  DataStoreReference: "data",
  DataObject: "data",
  DataInput: "data",
  DataOutput: "data",
  TextAnnotation: "note",
  Group: "note",
  Participant: "pool",
  Lane: "pool",
  SequenceFlow: "flow",
  MessageFlow: "message",
  Association: "association",
  DataInputAssociation: "association",
  DataOutputAssociation: "association",
};

/** The kind of a bpmn-js element type («bpmn:UserTask»); none for labels and what BPMN 2.0 process diagrams do not draw. */
export function kindOf(type: string | undefined): Kind | undefined {
  return type?.startsWith("bpmn:") ? TYPES[type.slice(5)] : undefined;
}

/** Kinds that keep their own neutral colours in a case's diagram: they are never a step. */
const QUIET: Kind[] = ["data", "note", "pool"];

/** What a kind is drawn in, in a tone. */
export function colours(kind: Kind, tone: Tone = "kinds"): Colours {
  return tone === "kinds" || QUIET.includes(kind) ? KINDS[kind] : STATUS;
}

/**
 * The width of an element's stroke (its main drawing), where the look changes bpmn-js's: people's and the system's
 * work, gateways, data and sequence flows thinner (1.5), an end event and a call activity a little less heavy (their
 * thick border is BPMN's mark of them). Undefined: bpmn-js's own (events' thin rings, an event sub-process's dots,
 * pools and lanes, notes).
 */
export function strokeWidth(type: string | undefined, eventSubProcess = false): number | undefined {
  const kind = kindOf(type);
  if (type === "bpmn:EndEvent") return 3.5;
  if (type === "bpmn:CallActivity") return 3.5;
  if (type === "bpmn:SubProcess" || type === "bpmn:Transaction" || type === "bpmn:AdHocSubProcess") return eventSubProcess ? undefined : 1.5;
  if (kind === "human" || kind === "system" || kind === "gateway" || kind === "data") return 1.5;
  if (type === "bpmn:SequenceFlow") return 1.5;
  return undefined;
}

/** bpmn-js's labels in the app's font, a size larger than its own and with room between lines for Persian. */
export const TEXT = {
  defaultStyle: { fontFamily: FONT, fontSize: 13, lineHeight: 1.3 },
  externalStyle: { fontSize: 12, lineHeight: 1.3 },
};

/** The CSS variables diagram.css reads (the palette's and the context pad's icons, the dots), set on the diagram's frame. */
export function lookVars(): Record<string, string> {
  const vars: Record<string, string> = { "--bpmn-grid": GRID, "--bpmn-ink": INK };
  for (const [kind, c] of Object.entries(KINDS)) vars[`--bpmn-${kind}`] = c.stroke;
  return vars;
}
