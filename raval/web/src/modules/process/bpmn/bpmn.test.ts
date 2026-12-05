// Messages of the bpmn-js wrappers. Run: npx vitest run src/modules/process/bpmn
import { describe, expect, it } from "vitest";
import { importErrorMessage } from "./bpmn";

/** What bpmn-js's own parser (bpmn-moddle, no types for its main entry) throws for a file. */
async function parseError(xml: string): Promise<unknown> {
  const { BpmnModdle } = (await import("bpmn-moddle" as string)) as { BpmnModdle: new () => { fromXML(x: string, t: string): Promise<unknown> } };
  try {
    await new BpmnModdle().fromXML(xml, "bpmn:Definitions");
  } catch (e) {
    return e;
  }
  throw new Error("the file parsed");
}

describe("importErrorMessage", () => {
  it("explains in Persian why a file did not open, never with the parser's English text", async () => {
    expect(importErrorMessage(await parseError("this is not xml"))).toBe("فایل XML خوانا نیست یا ناقص است (سطر ۱، ستون ۱).");
    expect(importErrorMessage(await parseError('<?xml version="1.0"?><a><b/></a>'))).toBe("این فایل یک نمودار BPMN 2.0 نیست.");
    const truncated = '<?xml version="1.0"?>\n<bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" id="d">\n<bpmn:process id="p"><bpmn:startEvent id="s"';
    expect(importErrorMessage(await parseError(truncated))).toMatch(/^فایل XML خوانا نیست یا ناقص است \(سطر ۳، ستون [۰-۹]+\)\.$/);
    expect(importErrorMessage(new Error("no diagram to display"))).toBe("این فایل نمودار قابل نمایشی ندارد (بخش BPMN DI در آن نیست).");
    expect(importErrorMessage(new Error("something else"))).toBe("فایل BPMN درست نیست.");
  });
});
