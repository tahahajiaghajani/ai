// The browser's evaluator gives the answers of the server's ConditionEvaluator (and of its SQL form):
// the same cases as server tests/Raval.Tests/Core/ConditionTests.cs SqlParityForOrderingAndUnitTrees.
import { describe, expect, it } from "vitest";
import { evaluate, jalaliDate, type Condition, type ConditionContext } from "./conditions";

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

// The cases of the server's tests/Raval.Tests/Core/ConditionDateTests.cs (DayCases): Jalali dates typed in the condition
// builder against the ISO instants and dates fields store. ۱۴۰۴/۰۷/۰۱ is 2025-09-23; its Tehran day runs from
// 2025-09-22T20:30Z to 2025-09-23T20:30Z.
describe("dates: a Jalali day is the Tehran day, as on the server", () => {
  const instants = [
    "2025-08-01T06:30:00.000Z", // 0: ۱۴۰۴/۰۵/۱۰
    "2025-09-22T20:29:59.000Z", // 1: the last second of ۱۴۰۴/۰۶/۳۱
    "2025-09-22T20:30:00.000Z", // 2: ۱۴۰۴/۰۷/۰۱ 00:00
    "2025-09-23T12:00:00.000Z", // 3: ۱۴۰۴/۰۷/۰۱ 15:30
    "2025-09-23T20:30:00.000Z", // 4: ۱۴۰۴/۰۷/۰۲ 00:00
    "2025-10-15T06:30:00.000Z", // 5: ۱۴۰۴/۰۷/۲۳
  ];
  const days = ["2025-08-01", "2025-09-22", "2025-09-23", "2025-09-24", "2025-10-15"];
  const mehr1 = "۱۴۰۴/۰۷/۰۱";
  const cases: [Condition, number[], number[]][] = [
    [{ field: "f", op: "gt", value: mehr1 }, [4, 5], [3, 4]],
    [{ field: "f", op: "gte", value: mehr1 }, [2, 3, 4, 5], [2, 3, 4]],
    [{ field: "f", op: "lt", value: mehr1 }, [0, 1], [0, 1]],
    [{ field: "f", op: "lte", value: mehr1 }, [0, 1, 2, 3], [0, 1, 2]],
    [{ field: "f", op: "eq", value: mehr1 }, [2, 3], [2]],
    [{ field: "f", op: "ne", value: mehr1 }, [0, 1, 4, 5], [0, 1, 3, 4]],
    [{ field: "f", op: "lte", value: "1404/07/01" }, [0, 1, 2, 3], [0, 1, 2]],
    [{ field: "f", op: "gt", value: "1404-7-1" }, [4, 5], [3, 4]],
    [{ field: "f", op: "between", value: ["1404/06/31", "1404/07/01"] }, [1, 2, 3], [1, 2]],
    [{ field: "f", op: "in", value: ["1404/05/10", "1404/07/01"] }, [0, 2, 3], [0, 2]],
    [{ field: "f", op: "nin", value: ["1404/05/10", "1404/07/01"] }, [1, 4, 5], [1, 3, 4]],
    [{ not: { field: "f", op: "eq", value: "1404/07/01" } }, [0, 1, 4, 5], [0, 1, 3, 4]],
    // a Tehran time is an instant
    [{ field: "f", op: "gte", value: "1404/07/01 15:30" }, [3, 4, 5], [3, 4]],
    [{ field: "f", op: "lt", value: "۱۴۰۴/۰۷/۰۱ ۱۵:۳۰" }, [0, 1, 2], [0, 1, 2]],
    // ISO literals keep their instants (a date alone is UTC midnight)
    [{ field: "f", op: "gte", value: "2025-09-23" }, [3, 4, 5], [2, 3, 4]],
    [{ field: "f", op: "lte", value: "2025-09-23T12:00:00Z" }, [0, 1, 2, 3], [0, 1, 2]],
  ];
  const select = (c: Condition, values: string[]) => values.map((v, i) => (evaluate(c, () => v) ? i : -1)).filter((i) => i >= 0);

  it.each(cases)("%j selects the instants and the dates of its day", (c, onInstants, onDays) => {
    expect(select(c, instants)).toEqual(onInstants);
    expect(select(c, days)).toEqual(onDays);
  });

  it("reads text that is no stored date as text (round 3), and an ISO date in a text field as that date", () => {
    expect(evaluate({ field: "t", op: "lt", value: "1404/07/15" }, () => "1404/7/5")).toBe(false); // '7' after '0'
    expect(evaluate({ field: "t", op: "eq", value: "1404/07/05" }, () => "۱۴۰۴/۰۷/۰۵")).toBe(true); // the same text
    expect(evaluate({ field: "t", op: "gte", value: "1404/07/01" }, () => "1404-07-05")).toBe(false); // a Jalali year: text, '-' before '/'
    expect(evaluate({ field: "t", op: "eq", value: "1404/07/01" }, () => "2025-09-23")).toBe(true);
    expect(evaluate({ field: "t", op: "lt", value: "1404/13/01" }, () => "2025-09-23")).toBe(false); // no such month: text
  });

  it("refuses days that are not in their month", () => {
    expect(jalaliDate("1404/07/31")).toBeNull();
    expect(jalaliDate("1404/12/30")).toBeNull();
    expect(jalaliDate("1403/12/30")).not.toBeNull();
    expect(jalaliDate("1404/07/01 24:00")).toBeNull();
    expect(jalaliDate("1404/07/01")).toEqual({ start: Date.parse("2025-09-22T20:30:00Z"), end: Date.parse("2025-09-23T20:30:00Z") });
  });
});

// The server's ConditionTests.ATextFieldAgainstANumber: a number (an attribute imported from a spreadsheet) equals text
// holding that number; text against text stays text.
describe("a text field against a number", () => {
  const branches: unknown[] = ["0123", "123", "۰۱۲۳", "123.0", "abc", "", undefined, "124"];
  const c: ConditionContext = { attributes: { branch: 123, code: "123" } };
  const select = (cond: Condition) => branches.map((b, i) => (evaluate(cond, () => b, c) ? i : -1)).filter((i) => i >= 0);

  it("matches as the server's memory and SQL forms do", () => {
    expect(select({ field: "branch", op: "eq", ref: "user.attributes.branch" })).toEqual([0, 1, 2, 3]);
    expect(select({ field: "branch", op: "ne", ref: "user.attributes.branch" })).toEqual([4, 5, 6, 7]);
    expect(select({ field: "branch", op: "in", value: [123, "abc"] })).toEqual([0, 1, 2, 3, 4]);
    expect(select({ field: "branch", op: "nin", value: [123, 124] })).toEqual([4, 5, 6]);
    expect(select({ field: "branch", op: "eq", ref: "user.attributes.code" })).toEqual([1]);
    expect(select({ field: "branch", op: "in", value: ["123", "124"] })).toEqual([1, 7]);
  });
});
