// The browser's evaluator gives the answers of the server's ConditionEvaluator (and of its SQL form):
// the same cases as server tests/Raval.Tests/Core/ConditionTests.cs SqlParityForOrderingAndUnitTrees, and the cases of
// server/tests/Raval.Tests/Core/condition-cases.json (arrays and a grid's rows), which ConditionTests runs in memory and in SQL.
import { describe, expect, it } from "vitest";
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { evaluate, type Condition, type ConditionContext } from "./conditions";

const region = "0190a0a0-0000-7000-8000-000000000001";
const branch = "0190a0a0-0000-7000-8000-000000000002";
const other = "0190a0a0-0000-7000-8000-000000000003";
const root = "00000000-0000-0000-0003-000000000001";
const paths: Record<string, string[]> = { [root]: [root], [region]: [root, region], [branch]: [root, region, branch], [other]: [root, other] };

const ctx: ConditionContext = { userId: "u", orgUnitId: region, attributes: { clearance: "9" }, unitPath: (id) => paths[id] };
const rows: Record<string, unknown>[] = [
  { level: "10", name: "پرونده", unit: branch },
  { level: "9", name: "تراز", unit: region },
  { level: "", name: "", unit: other },
  { name: "ب" },
  { level: "۸", name: "الف", unit: root },
];
const matching = (c: Condition) => rows.map((r, i) => (evaluate(c, (k) => r[k], ctx) ? i : -1)).filter((i) => i >= 0);

describe("parity with the server's ConditionEvaluator", () => {
  it("orders numbers held as text as numbers, and blanks never compare", () => {
    expect(matching({ field: "level", op: "lte", ref: "user.attributes.clearance" })).toEqual([1, 4]);
    expect(matching({ field: "level", op: "lt", value: "9" })).toEqual([4]);
    expect(matching({ field: "level", op: "gte", value: "9" })).toEqual([0, 1]);
    expect(matching({ field: "level", op: "gt", value: "" })).toEqual([]);
    expect(matching({ field: "level", op: "between", value: ["8", "9"] })).toEqual([1, 4]);
  });

  it("orders other text by code points, like the server", () => {
    expect(matching({ field: "name", op: "lt", value: "ت" })).toEqual([3, 4]);
    expect(matching({ field: "name", op: "gte", value: "پ" })).toEqual([0]);
  });

  it("'my unit and its sub-units' includes units below the person's unit", () => {
    expect(matching({ field: "unit", op: "inMyUnitTree" })).toEqual([0, 1]);
    expect(matching({ not: { field: "unit", op: "inMyUnitTree" } })).toEqual([2, 3, 4]);
    expect(matching({ field: "unit", op: "inMyUnit" })).toEqual([1]);
  });
});

// ------------------------------------------------------------------ arrays and a grid's rows (condition-cases.json)

interface Shared {
  records: { items?: unknown[]; tags?: string[] }[];
  cases: { condition: { field: string; op: string; value?: unknown }; matches: number[] }[];
  /** a process variable (or a text field) holding an array or the JSON text of one */
  variables: { records: { items?: unknown }[]; cases: { condition: Condition; matches: number[] }[] };
}

// the test file's own location when it is a file: URL, else the project folder vitest runs in (raval/web)
const CASES = "server/tests/Raval.Tests/Core/condition-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const shared = JSON.parse(readFileSync(where, "utf8")) as Shared;

// a row the file gives as text is its JSON text: numbers beyond a double reach the browser exactly that way only
const asText = (r: unknown) => (typeof r === "string" ? r : JSON.stringify(r));
const isRowValue = (v: unknown) =>
  v !== null && v !== undefined && (typeof v === "object" ? !Array.isArray(v) : /^\s*\{/.test(String(v)));

function selected(c: Condition, value: (record: Shared["records"][number], key: string) => unknown, only?: Set<number>): number[] {
  return shared.records.map((r, i) => (only && !only.has(i) ? -1 : evaluate(c, (k) => value(r, k)) ? i : -1)).filter((i) => i >= 0);
}

describe("arrays and a grid's rows, as the server reads them", () => {
  // records whose rows are all values (the others give a row as its text for numbers a double cannot hold)
  const plain = new Set(shared.records.map((r, i) => (r.items?.some((x) => typeof x === "string") ? -1 : i)).filter((i) => i >= 0));
  for (const { condition, matches } of shared.cases)
    it(JSON.stringify(condition), () => {
      const c = condition as Condition;
      // a grid as automation's runs read it (each row's JSON text)
      expect(selected(c, (r, k) => (k === "items" ? r.items?.map(asText) : k === "tags" ? r.tags : undefined))).toEqual(matches);
      // a grid as a form's data holds it (its rows as values)
      expect(selected(c, (r, k) => (k === "items" ? r.items : k === "tags" ? r.tags : undefined), plain)).toEqual(matches.filter((i) => plain.has(i)));
      // a row looked for in the JSON text of an array (a process variable the server's SQL reads as text)
      if (condition.field === "items" && (condition.op === "contains" || condition.op === "ncontains") && isRowValue(condition.value))
        expect(selected(c, (r, k) => (k === "items" && r.items ? "[" + r.items.map(asText).join(",") + "]" : undefined))).toEqual(matches);
    });
});

describe("a variable holding an array or the JSON text of one, as the server reads it", () => {
  const { records, cases } = shared.variables;
  for (const { condition, matches } of cases)
    it(JSON.stringify(condition), () => {
      expect(records.map((r, i) => (evaluate(condition, (k) => (r as Record<string, unknown>)[k]) ? i : -1)).filter((i) => i >= 0)).toEqual(matches);
    });
});
