// The colour tokens of a report's visual: the server's table (chart-colors.json, read by ChartColorTests too), the text that
// reads inside each, the key a grouping's value is coloured by, and a visual's colours as a chart draws them on a light or a
// dark surface. Run: npx vitest run src/modules/reports
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { COLOR_TOKENS, colorsOf, HUES, INK, isDark, slotHex, textOn, tokenHex, valueKey, WHITE } from "./colors";
import { SERIES } from "./options";

interface Cases {
  hues: number;
  tokens: { name: string; light: string; dark: string; textOnLight: string; textOnDark: string }[];
  keys: { raw: unknown; key: string | null }[];
}

const CASES = "server/tests/Raval.Tests/Reports/chart-colors.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as Cases;

describe("the chart palette's tokens", () => {
  it("are the server's, in its order: the eight hues first, then success, warning, error, info and neutral", () => {
    expect(COLOR_TOKENS.map(({ name, light, dark }) => ({ name, light, dark }))).toEqual(cases.tokens.map(({ name, light, dark }) => ({ name, light, dark })));
    expect(HUES).toBe(cases.hues);
    expect(COLOR_TOKENS.slice(HUES).map((t) => t.name)).toEqual(["success", "warning", "error", "info", "neutral"]);
    // the series' slots are the hues on a light surface
    expect(SERIES).toEqual(cases.tokens.slice(0, cases.hues).map((t) => t.light));
    expect(COLOR_TOKENS.every((t) => t.label.length > 0)).toBe(true);
  });

  it("carry text that reads inside them, as the server's PDF writes it", () => {
    for (const t of cases.tokens) {
      expect(textOn(t.light), t.name).toBe(t.textOnLight);
      expect(textOn(t.dark), t.name).toBe(t.textOnDark);
    }
    expect([textOn("#ffffff"), textOn("#000000")]).toEqual([INK, WHITE]);
  });

  it("take their dark steps on a dark surface", () => {
    expect([isDark("#ffffff"), isDark("#141414"), isDark("#1f1f1f"), isDark(undefined), isDark("transparent")]).toEqual([false, true, true, false, false]);
    expect([tokenHex("info"), tokenHex("info", true), tokenHex("crimson"), tokenHex(undefined)]).toEqual(["#1b64be", "#338ced", undefined, undefined]);
    expect([slotHex(0), slotHex(0, true), slotHex(8), slotHex(9, true)]).toEqual(["#257de0", "#338ced", "#257de0", "#e76624"]);
  });
});

describe("a grouping's value", () => {
  it("is keyed as the server keys it: text as it is, a number as JavaScript writes it, none as the empty text", () => {
    for (const c of cases.keys) expect(valueKey(c.raw), JSON.stringify(c.raw)).toBe(c.key);
    expect(valueKey(undefined)).toBe("");
  });
});

describe("a visual's colours", () => {
  it("give a measure's series and a value its token's step on the surface, and nothing to what they do not name", () => {
    const light = colorsOf({ colors: { m0: "error" }, categoryColors: { active: "success", "4": "warning", "": "neutral", true: "info" } });
    expect([light.measure("m0"), light.measure("m1")]).toEqual(["#dc3c3d", undefined]);
    expect([light.value("active"), light.value(4), light.value(null), light.value(true), light.value("closed"), light.value([1])])
      .toEqual(["#0aac23", "#fbb315", "#8c8c8c", "#1b64be", undefined, undefined]);
    expect(light.slot(1)).toBe("#f47230");
    const dark = colorsOf({ colors: { m0: "info" }, categoryColors: { active: "violet" }, dark: true });
    expect([dark.measure("m0"), dark.value("active"), dark.slot(1)]).toEqual(["#338ced", "#9887ef", "#e76624"]);
    // a word the server would refuse is no colour
    expect(colorsOf({ colors: { m0: "#00ff00" } }).measure("m0")).toBeUndefined();
  });
});
