// The browser's evaluator gives the answers of the server's ConditionEvaluator (and of its SQL form):
// the same cases as server tests/Raval.Tests/Core/ConditionTests.cs SqlParityForOrderingAndUnitTrees.
import { describe, expect, it } from "vitest";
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
