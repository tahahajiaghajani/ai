import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeAll, describe, expect, it } from "vitest";
import BpmnModeler from "bpmn-js/lib/Modeler";
import NavigatedViewer from "bpmn-js/lib/NavigatedViewer";
import { svgGeometry } from "@/test/svg";
import { diagramOptions } from "./bpmn";
import { INK, KINDS, STATUS, type Kind, type Tone } from "./look";
import ravalModdle from "./ravalModdle.json";

// The diagrams' look drawn by a real bpmn-js modeler and viewer (jsdom has no SVG geometry: svgGeometry()).

const shape = (id: string, type: string, x: number, y: number, w: number, h: number, extra = "", di = "", label = "") =>
  ({ id, type, x, y, w, h, extra, di, label });

const SHAPES = [
  shape("start", "startEvent", 100, 100, 36, 36, ` name="شروع"`, "", `<bpmndi:BPMNLabel><dc:Bounds x="90" y="140" width="56" height="14" /></bpmndi:BPMNLabel>`),
  shape("user", "userTask", 180, 78, 100, 80, ` name="تأیید مدیر"`),
  shape("service", "serviceTask", 330, 78, 100, 80, ` name="ثبت در سامانه"`),
  shape("gateway", "exclusiveGateway", 480, 93, 50, 50, "", ` isMarkerVisible="true"`),
  shape("timer", "intermediateCatchEvent", 580, 100, 36, 36),
  shape("end", "endEvent", 680, 100, 36, 36),
  shape("call", "callActivity", 180, 220, 100, 80),
  shape("sub", "subProcess", 330, 220, 100, 80, "", ` isExpanded="false"`),
  shape("boundary", "boundaryEvent", 262, 140, 36, 36, ` attachedToRef="user"`),
  shape("data", "dataObjectReference", 480, 230, 36, 50, ` dataObjectRef="dataObject"`),
  shape("note", "textAnnotation", 580, 220, 100, 30),
  shape("painted", "task", 180, 340, 100, 80, ` name="رنگ خودش"`, ` bioc:stroke="#0d7d59" bioc:fill="#ffd8a8" color:background-color="#ffd8a8" color:border-color="#0d7d59"`),
  shape("tinted", "task", 330, 340, 100, 80, ` name="فقط زمینه"`, ` bioc:fill="#ffec99"`),
  shape("labelled", "manualTask", 480, 340, 100, 80, ` name="برچسب رنگی"`, "", `<bpmndi:BPMNLabel color:color="#c92a2a" />`),
];

const FLOWS = [
  ["f1", "start", "user", "136,118 180,118"],
  ["f2", "user", "service", "280,118 330,118"],
  ["f3", "service", "gateway", "430,118 480,118"],
  ["f4", "gateway", "timer", "530,118 580,118"],
  ["f5", "timer", "end", "616,118 680,118"],
];

function body(s: (typeof SHAPES)[number]): string {
  if (s.id === "timer") return `<bpmn:${s.type} id="${s.id}"><bpmn:timerEventDefinition /></bpmn:${s.type}>`;
  if (s.type === "boundaryEvent") return `<bpmn:boundaryEvent id="${s.id}"${s.extra}><bpmn:timerEventDefinition /></bpmn:boundaryEvent>`;
  if (s.type === "textAnnotation") return `<bpmn:textAnnotation id="${s.id}"><bpmn:text>یادداشت</bpmn:text></bpmn:textAnnotation>`;
  return `<bpmn:${s.type} id="${s.id}"${s.extra} />`;
}

const XML = `<?xml version="1.0" encoding="UTF-8"?>
<bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" xmlns:bpmndi="http://www.omg.org/spec/BPMN/20100524/DI"
  xmlns:dc="http://www.omg.org/spec/DD/20100524/DC" xmlns:di="http://www.omg.org/spec/DD/20100524/DI"
  xmlns:bioc="http://bpmn.io/schema/bpmn/biocolor/1.0" xmlns:color="http://www.omg.org/spec/BPMN/non-normative/color/1.0"
  id="defs" targetNamespace="http://raval.local/test">
  <bpmn:process id="look" isExecutable="true">
    ${SHAPES.map(body).join("\n    ")}
    <bpmn:dataObject id="dataObject" />
    <bpmn:association id="a1" sourceRef="data" targetRef="note" />
    ${FLOWS.map(([id, from, to]) => `<bpmn:sequenceFlow id="${id}" sourceRef="${from}" targetRef="${to}" />`).join("\n    ")}
  </bpmn:process>
  <bpmndi:BPMNDiagram id="diagram">
    <bpmndi:BPMNPlane id="plane" bpmnElement="look">
      ${SHAPES.map((s) => `<bpmndi:BPMNShape id="${s.id}_di" bpmnElement="${s.id}"${s.di}><dc:Bounds x="${s.x}" y="${s.y}" width="${s.w}" height="${s.h}" />${s.label}</bpmndi:BPMNShape>`).join("\n      ")}
      <bpmndi:BPMNEdge id="a1_di" bpmnElement="a1"><di:waypoint x="516" y="255" /><di:waypoint x="580" y="235" /></bpmndi:BPMNEdge>
      ${FLOWS.map(([id, , , pts]) => `<bpmndi:BPMNEdge id="${id}_di" bpmnElement="${id}">${pts.split(" ").map((p) => `<di:waypoint x="${p.split(",")[0]}" y="${p.split(",")[1]}" />`).join("")}</bpmndi:BPMNEdge>`).join("\n      ")}
    </bpmndi:BPMNPlane>
  </bpmndi:BPMNDiagram>
</bpmn:definitions>`;

const KIND_OF: Record<string, Kind> = {
  start: "start", user: "human", service: "system", gateway: "gateway", timer: "event", end: "end", call: "call", sub: "call",
  boundary: "event", data: "data", tinted: "human", labelled: "human",
};

let made: { destroy: () => void; container: HTMLElement }[] = [];

beforeAll(() => svgGeometry());

afterEach(() => {
  for (const m of made) {
    m.destroy();
    m.container.remove();
  }
  made = [];
});

async function open(kind: "modeler" | "viewer" | "plain", tone: Tone = "kinds", xml = XML) {
  const container = document.createElement("div");
  document.body.appendChild(container);
  const options = kind === "plain" ? { moddleExtensions: { raval: ravalModdle } } : diagramOptions(tone);
  const instance: any = kind === "viewer" ? new NavigatedViewer({ container, ...options }) : new BpmnModeler({ container, ...options });
  made.push({ destroy: () => instance.destroy(), container });
  const { warnings } = await instance.importXML(xml);
  expect(warnings.map((w: any) => w.message)).toEqual([]);
  return instance;
}

/** An element's visual (bpmn-js's first child of its graphics). */
const visual = (instance: any, id: string) => instance.get("elementRegistry").getGraphics(id).querySelector(".djs-visual") as SVGGElement;
/** The figure: the first drawing of the visual that is not the shade (nor a connection's markers). */
const figure = (instance: any, id: string) =>
  [...visual(instance, id).children].find((c) => !c.classList.contains("raval-shadow") && c.tagName.toLowerCase() !== "defs") as SVGElement;
const labels = (instance: any, id: string) => [...visual(instance, id).querySelectorAll<SVGElement>("text.djs-label")];

/** A colour as jsdom keeps it, as hex. */
function hex(value: string): string {
  const rgb = /^rgba?\((\d+),\s*(\d+),\s*(\d+)/.exec(value);
  return rgb ? `#${rgb.slice(1, 4).map((n) => (+n).toString(16).padStart(2, "0")).join("")}` : value.toLowerCase();
}
const paint = (node: SVGElement) => ({ fill: hex(node.style.fill), stroke: hex(node.style.stroke) });

describe("the diagrams' look", () => {
  it("draws each kind in its soft fill and stroke", async () => {
    const m = await open("modeler");
    for (const [id, kind] of Object.entries(KIND_OF)) {
      const expected = KINDS[kind];
      const drawn = paint(figure(m, id));
      if (id === "tinted") expect(drawn, id).toEqual({ fill: "#ffec99", stroke: expected.stroke });
      else expect(drawn, id).toEqual(expected);
    }
    // a note is a clear frame with a bracket; the flows
    const bracket = visual(m, "note").querySelector("path")!;
    expect(hex(bracket.style.stroke)).toBe(KINDS.note.stroke);
    expect(hex(figure(m, "f1").style.stroke)).toBe(KINDS.flow.stroke);
    expect(hex(figure(m, "a1").style.stroke)).toBe(KINDS.association.stroke);
  });

  it("leaves the colours a model gives an element alone", async () => {
    const m = await open("modeler");
    expect(paint(figure(m, "painted"))).toEqual({ fill: "#ffd8a8", stroke: "#0d7d59" });
    // its label is drawn in its own stroke, as bpmn-js draws it
    expect(labels(m, "painted").map((t) => hex(t.style.fill))).toEqual(["#0d7d59"]);
    // a label colour of the model's own
    expect(labels(m, "labelled").map((t) => hex(t.style.fill))).toEqual(["#c92a2a"]);
    // the same without the look
    const plain = await open("plain");
    expect(paint(figure(plain, "painted"))).toEqual({ fill: "#ffd8a8", stroke: "#0d7d59" });
    expect(labels(plain, "labelled").map((t) => hex(t.style.fill))).toEqual(["#c92a2a"]);
  });

  it("writes labels in one ink", async () => {
    const m = await open("modeler");
    for (const id of ["user", "service", "call", "tinted"]) expect(labels(m, id).map((t) => hex(t.style.fill)), id).toEqual([INK]);
    // an external label is an element of its own
    expect(labels(m, "start_label").map((t) => hex(t.style.fill))).toEqual([INK]);
  });

  it("puts a soft shade under steps only, and thins lines without shrinking their arrows", async () => {
    const m = await open("modeler");
    for (const id of ["start", "user", "service", "gateway", "timer", "end", "call", "sub", "painted"]) {
      const first = visual(m, id).firstElementChild!;
      expect(first.classList.contains("raval-shadow"), id).toBe(true);
      expect(first.getAttribute("transform"), id).toBe("translate(0 2)");
      expect((first as SVGElement).style.fill, id).toBe("none");
    }
    for (const id of ["boundary", "data", "note", "f1", "start_label"]) expect(visual(m, id).querySelector(".raval-shadow"), id).toBeNull();
    expect(figure(m, "user").style.strokeWidth).toBe("1.5px");
    expect(figure(m, "end").style.strokeWidth).toBe("3.5px");
    expect(figure(m, "call").style.strokeWidth).toBe("3.5px");
    const flow = figure(m, "f1");
    expect(flow.style.strokeWidth).toBe("1.5px");
    // bpmn-js sizes the arrow 10 × 10 units of a 2px line: 13.33 of a 1.5px line is the same size
    const arrow = visual(m, "f1").querySelector("marker")!;
    expect(+arrow.getAttribute("markerWidth")!).toBeCloseTo(13.333, 2);
    const plain = await open("plain");
    expect(+visual(plain, "f1").querySelector("marker")!.getAttribute("markerWidth")!).toBe(10);
  });

  it("draws new elements in the look and saves the model as it was: no colours of the look in the XML", async () => {
    const m = await open("modeler");
    const plain = await open("plain");
    const saved = async (i: any) => (await i.saveXML({ format: true })).xml as string;
    expect(await saved(m)).toBe(await saved(plain));
    // a task added in the designer
    const added = m.get("modeling").appendShape(m.get("elementRegistry").get("end"), { type: "bpmn:UserTask" }, { x: 800, y: 118 });
    expect(paint(figure(m, added.id))).toEqual(KINDS.human);
    const xml = await saved(m);
    expect(xml).toContain(`<bpmn:userTask id="${added.id}"`);
    // only the two coloured tasks of the fixture carry colours
    expect(xml.match(/bioc:fill=/g)).toHaveLength(2);
    expect(xml.match(/bioc:stroke=/g)).toHaveLength(1);
    for (const c of Object.values(KINDS).flatMap((k) => [k.fill, k.stroke]).filter((c) => !["#ffffff"].includes(c)))
      expect(xml.toLowerCase(), c).not.toContain(c);
  });

  it("draws a case's diagram quiet, keeping data, notes and the model's own colours", async () => {
    const v = await open("viewer", "status");
    for (const id of ["start", "user", "service", "gateway", "timer", "end", "call"]) expect(paint(figure(v, id)), id).toEqual(STATUS);
    expect(hex(figure(v, "f1").style.stroke)).toBe(STATUS.stroke);
    expect(paint(figure(v, "data"))).toEqual(KINDS.data);
    expect(paint(figure(v, "painted"))).toEqual({ fill: "#ffd8a8", stroke: "#0d7d59" });
    // a version or a preview: the kinds
    const kinds = await open("viewer", "kinds");
    expect(paint(figure(kinds, "user"))).toEqual(KINDS.human);
  });
});

describe("the highlights over the look", () => {
  const css = readFileSync(join(dirname(fileURLToPath(import.meta.url)), "..", "process.css"), "utf8");
  /** The rules process.css gives a marker on steps' visuals: their selectors and declarations. */
  const rules = (marker: string) =>
    [...css.replace(/\/\*[\s\S]*?\*\//g, "").matchAll(/([^{}]+)\{([^{}]*)\}/g)]
      .map((m) => ({ selectors: m[1].split(",").map((s) => s.trim()), body: m[2] }))
      .filter((r) => r.selectors.every((s) => s.startsWith(`.${marker}:`) && s.includes(".djs-visual")));
  /** The declarations of the marker's rules a node takes. */
  const taken = (node: Element, marker: string) => rules(marker).filter((r) => r.selectors.some((s) => node.matches(s))).map((r) => r.body);

  it.each(["raval-done", "raval-active", "raval-incident"])("%s goes on a step's figure; its shade is at most a halo", async (marker) => {
    expect(rules(marker).length).toBeGreaterThan(0);
    const v = await open("viewer", "status");
    const canvas = v.get("canvas");
    for (const id of ["start", "user", "gateway", "end", "boundary", "data"]) {
      canvas.addMarker(id, marker);
      const fig = figure(v, id);
      expect(taken(fig, marker).join(), id).toMatch(/fill:[^;]*!important/);
      for (const other of visual(v, id).children) {
        if (other === fig) continue;
        const got = taken(other, marker);
        if (other.classList.contains("raval-shadow")) {
          // the current and failed steps' halo: their shade widened in the marker's light colour, never a fill
          expect(got.join(), id).not.toMatch(/fill:/);
          if (marker === "raval-done") expect(got, id).toEqual([]);
          else expect(got.join(), id).toMatch(/stroke-width: 10px/);
        } else expect(got, `${id} ${other.tagName}`).toEqual([]); // icons and labels keep their colours
      }
    }
    // a flow is not a step
    canvas.addMarker("f1", marker);
    expect(taken(figure(v, "f1"), marker)).toEqual([]);
  });

  it.each(["raval-lint-error", "raval-lint-warning"])("%s marks a step in the designer, dashed", async (marker) => {
    const m = await open("modeler");
    m.get("canvas").addMarker("end", marker);
    // dashed: a lint mark reads as a mark over a red end event or an orange gateway
    expect(taken(figure(m, "end"), marker).join()).toMatch(/stroke-dasharray/);
    expect(taken(visual(m, "end").querySelector(".raval-shadow")!, marker)).toEqual([]);
  });
});
