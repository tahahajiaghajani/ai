// An infographic's number widgets against infographic-cases.json, which the server (tests/Reports/InfographicTests.cs) reads
// too: the same numbers, placeholders, shares, pairs and refusals on both sides, and no number typed on it but a year.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import type { QueryResult } from "./api";
import {
  CANVASES, changeText, compareOf, figureText, fill, fillParts, ICON_COUNTS, ICONS, iconOf, MAX_TEXT, pageTypedProblem, pictogramOf,
  PLACEHOLDERS, px, statOf, textProblem, typedProblem,
} from "./infographic";

interface Case { result: string; measure?: string; row?: string; other?: string; icons?: number; title?: string; text?: string; note?: string; expected: any }
interface Cases {
  icons: string[];
  iconCounts: number[];
  maxText: number;
  placeholders: [string, boolean][];
  canvases: { name: string; label: string; width: number; height: number; px: [number, number] }[];
  results: Record<string, QueryResult>;
  numbers: [number, string | null, string | null, string][];
  changes: [number, string][];
  fills: Case[];
  problems: { text: string; expected: string | null }[];
  typed: { text: string | null; where: string; expected: string | null; note?: string }[];
  stats: Case[];
  pictograms: Case[];
  compares: Case[];
}

const CASES = "server/tests/Raval.Tests/Reports/infographic-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as Cases;
const result = (c: Case) => cases.results[c.result];
const spec = (c: Case) => ({ measure: c.measure, row: c.row, other: c.other, icons: c.icons, title: c.title });

describe("an infographic's widgets", () => {
  it("know the icons, counts, canvases and placeholders the server knows", () => {
    expect([...ICONS]).toEqual(cases.icons);
    expect(ICON_COUNTS).toEqual(cases.iconCounts);
    expect(MAX_TEXT).toBe(cases.maxText);
    expect(PLACEHOLDERS).toEqual(cases.placeholders);
    expect(CANVASES).toEqual(cases.canvases.map(({ px: _, ...c }) => c));
    // on the screen and the printed page alike: 96 CSS pixels an inch
    expect(CANVASES.map((c) => [px(c.width), px(c.height)])).toEqual(cases.canvases.map((c) => c.px));
    expect(iconOf("stat", "bank")).toBe("bank");
    expect(iconOf("stat", "nuclear")).toBe("file");
    expect(iconOf("pictogram", null)).toBe("user");
  });

  it("write numbers as the server does", () => {
    for (const [v, format, unit, expected] of cases.numbers) expect(figureText(v, format, unit), `${v} ${format}`).toBe(expected);
    for (const [ratio, expected] of cases.changes) expect(changeText(ratio)).toBe(expected);
  });

  it("fill a callout's placeholders from the result", () => {
    for (const c of cases.fills) expect(fill(c.text!, result(c), spec(c)), `${c.text} (${c.note ?? ""})`).toBe(c.expected);
    // the numbers apart from the words, to stand out
    const parts = fillParts("{value} وام در {period}", cases.results.byBranch);
    expect(parts).toEqual([{ text: "۲۹۰", value: true }, { text: " وام در ", value: false }, { text: "سال جاری (۱۴۰۵)", value: true }]);
  });

  it("refuse a callout's text that types a number of its own, as the server does", () => {
    for (const c of cases.problems) expect(textProblem(c.text), c.text).toBe(c.expected);
  });

  it("refuse any other text typed on it that holds a number but a year, as the server does", () => {
    for (const c of cases.typed) expect(typedProblem(c.text, c.where), `${c.text} (${c.note ?? ""})`).toBe(c.expected);
  });

  it("find the first number a page types, in the server's order", () => {
    const year = { kind: "infographic", title: "اینفوگرافیک ۱۴۰۵", settings: { subtitle: "سال ۱۴۰۵" } };
    const fine = [{ type: "stat", title: "وام‌های ۱۴۰۵" }, { type: "text", text: "گزارش سال ۱۴۰۵ شعب تهران" }, { type: "report", title: null }];
    expect(pageTypedProblem({ ...year, layout: fine })).toBeNull();
    // a stat's label on any page; a chart's title and a text widget only on an infographic
    const label = { type: "stat", title: "رضایت ۹۹٪" };
    const chart = { type: "report", title: "۱۰ شعبهٔ برتر" };
    const note = { type: "text", text: "پاسخ هر درخواست تا ۴۸ ساعت" };
    expect(pageTypedProblem({ kind: "dashboard", title: "داشبورد ۲ شعبه", layout: [chart, note] })).toBeNull();
    expect(pageTypedProblem({ kind: "dashboard", title: "داشبورد ۲ شعبه", layout: [chart, label] })).toBe(typedProblem("رضایت ۹۹٪", "برچسب"));
    expect(pageTypedProblem({ ...year, layout: [...fine, note, chart] })).toBe(typedProblem(note.text, "متن"));
    expect(pageTypedProblem({ ...year, layout: [chart] })).toBe(typedProblem(chart.title, "عنوان"));
    // the page's head first
    expect(pageTypedProblem({ ...year, settings: { subtitle: "رضایت ۹۸٪" }, layout: [label] })).toBe(typedProblem("رضایت ۹۸٪", "زیرعنوان"));
    expect(pageTypedProblem({ ...year, title: "۹۸٪ رضایت", layout: [] })).toBe(typedProblem("۹۸٪ رضایت", "عنوان اینفوگرافیک"));
    expect(pageTypedProblem({ ...year, settings: {}, description: "۹۸٪ رضایت", layout: [] })).toBe(typedProblem("۹۸٪ رضایت", "توضیح"));
  });

  it("read a stat, a pictogram and a pair from their groups", () => {
    for (const c of cases.stats) expect(statOf(result(c), spec(c)), JSON.stringify(c)).toEqual(c.expected);
    for (const c of cases.pictograms) expect(pictogramOf(result(c), spec(c)), JSON.stringify(c)).toEqual(c.expected);
    for (const c of cases.compares) {
      const pair = compareOf(result(c), spec(c));
      const e = c.expected;
      expect(pair && { a: [pair.a.label, pair.a.text], b: [pair.b.label, pair.b.text], sentence: pair.sentence }, JSON.stringify(c)).toEqual(e);
    }
  });
});
