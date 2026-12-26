import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { FEATURE_LABELS, LEGACY_FEATURE_KEYS, featureOn } from "./labels";

const here = dirname(fileURLToPath(import.meta.url));
const serverFile = (rel: string) => readFileSync(resolve(here, "../../../../server/src/Raval.Server", rel), "utf8");

describe("AI feature switches", () => {
  it("are the features the server knows, by the keys the calls send", () => {
    const source = serverFile("Modules/Ai/AiSettings.cs");
    const list = source.slice(source.indexOf("KnownFeatures ="), source.indexOf("];", source.indexOf("KnownFeatures =")));
    const keys = [...list.matchAll(/\("([a-z_.]+)",/g)].map((m) => m[1]);
    expect(keys.length).toBeGreaterThan(5);
    expect(Object.keys(FEATURE_LABELS).sort()).toEqual([...keys].sort());
    for (const [current, legacy] of Object.entries(LEGACY_FEATURE_KEYS)) expect(source).toContain(`["${current}"] = "${legacy}"`);
  });

  it("read a switch saved under its earlier key", () => {
    expect(featureOn({}, "process.case_summary")).toBe(true);
    expect(featureOn({ "process.summary": false }, "process.case_summary")).toBe(false);
    expect(featureOn({ "process.summary": false, "process.case_summary": true }, "process.case_summary")).toBe(true);
    expect(featureOn({ "process.task": false }, "process.ai_task")).toBe(false);
    expect(featureOn({ "docs.ask": false }, "docs.ask")).toBe(false);
  });
});
