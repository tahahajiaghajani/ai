// Formula measures in the browser: the server's grammar and messages (Formula.cs), the measures a formula reads renumbered when one
// before them goes, and a visual following calculated measures as the server's Visuals.Moves does. Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { MeasureSpec, QuerySpec } from "./api";
import { formulaRefs, formulaText, parseFormula, readersOf, removeMeasure, renumber, tryParse } from "./formula";
import { measureMoves, measuresKey } from "./visual";

const spec = (...measures: MeasureSpec[]): QuerySpec => ({ dataset: "form:loan", dimensions: [{ field: "branch" }], measures });
const approved = { field: "decision", op: "eq", value: "approved" };

describe("formula measures", () => {
  it("parse into a tree as the server's do: Persian digits and signs, precedence, parentheses", () => {
    expect(formulaText(parseFormula("m۱ ÷ m0 × ۱۰۰"))).toBe("m1 / m0 * 100");
    expect(formulaText(parseFormula("(m0 - m1) / (m0 + m1)"))).toBe("(m0 - m1) / (m0 + m1)");
    expect(formulaText(parseFormula("m0 - (m1 - m2)"))).toBe("m0 - (m1 - m2)");
    expect(formulaText(parseFormula("-m0 * ۲٫۵"))).toBe("-m0 * 2.5");
    expect(formulaText(parseFormula("1,000 * m2"))).toBe("1000 * m2");
    expect(formulaRefs(parseFormula("m2 / (m0 + m2)"))).toEqual([2, 0]);
    expect(formulaText(renumber(parseFormula("m2 / m3"), (i) => i - 2))).toBe("m0 / m1");
  });

  it("refuse anything else with the server's Persian messages: never text that reaches SQL", () => {
    const error = (text: string) => { try { parseFormula(text); return null; } catch (e) { return (e as Error).message; } };
    expect(error("")).toBe("فرمول خالی است.");
    expect(error("m0; drop table x")).toBe("«;» در فرمول شناخته نیست؛ فرمول سنجه‌ها (m0، m1 …)، عدد، + - * / و پرانتز دارد.");
    expect(error("sum(amount)")).toBe("«s» در فرمول شناخته نیست؛ فرمول سنجه‌ها (m0، m1 …)، عدد، + - * / و پرانتز دارد.");
    expect(error("m0x")).toBe("«m0x» در فرمول شناخته نیست؛ سنجه‌ها را با m0، m1 … بنویسید.");
    expect(error("(m0 + m1")).toBe("پرانتز فرمول بسته نشده است.");
    expect(error("m0 m1")).toBe("«m1» در فرمول جای درستی ندارد.");
    expect(error("m0 /")).toBe("فرمول ناتمام است.");
    expect(error("m0 + ".repeat(40) + "m1")).toBe("فرمول حداکثر ۲۰۰ نویسه دارد.");
    expect(tryParse("m0 */ m1")).toBeNull();
  });

  it("follow their measures when one goes: the formula, the sort and the condition on measures renumbered, one read not removed", () => {
    const s: QuerySpec = {
      ...spec({ agg: "sum", field: "amount" }, { agg: "count", filter: approved }, { agg: "count" }, { agg: "formula", formula: "m1 ÷ m2", format: "percent" }),
      sort: [{ by: "m3", dir: "desc" }, { by: "m0", dir: "asc" }],
      having: { all: [{ field: "m3", op: "gt", value: 0.5 }, { field: "m0", op: "gt", value: 0 }] },
    };
    expect(readersOf(s, 1)).toEqual([3]);
    // a measure a formula reads stays
    expect(removeMeasure(s, 1)).toBe(s);
    const next = removeMeasure(s, 0);
    expect(next.measures).toEqual([{ agg: "count", filter: approved }, { agg: "count" }, { agg: "formula", formula: "m0 / m1", format: "percent" }]);
    expect(next.sort).toEqual([{ by: "m2", dir: "desc" }]);
    expect(next.having).toEqual({ all: [{ field: "m2", op: "gt", value: 0.5 }] });
    // the formula itself may go; then the rules on it go too
    expect(removeMeasure(next, 2)).toMatchObject({ measures: next.measures.slice(0, 2), sort: [], having: null });
  });

  it("keep their numbers as the server's decimals write them, when a measure before them goes too: no exponent, no digit lost", () => {
    const error = (text: string | null | undefined) => { try { parseFormula(text); return null; } catch (e) { return (e as Error).message; } };
    expect(formulaText(parseFormula("m0 * 0.0000001"))).toBe("m0 * 0.0000001");
    expect(formulaText(parseFormula("m0 / 1000000000000000000000"))).toBe("m0 / 1000000000000000000000");
    expect(formulaText(parseFormula("m0 + 12345678901234567891"))).toBe("m0 + 12345678901234567891");
    // as Formula.Text writes them: no leading zeros, a fraction's own zeros kept, a point with no fraction none
    expect(formulaText(parseFormula("m0 * 0012.50 + .5 - 7. + ۰٫۰۰"))).toBe("m0 * 12.50 + 0.5 - 7 + 0.00");
    const s = spec({ agg: "count" }, { agg: "sum", field: "amount" },
      { agg: "formula", formula: "m1 * 0.0000001" }, { agg: "formula", formula: "m1 / 1000000000000000000000" }, { agg: "formula", formula: "m1 + 12345678901234567891" });
    const left = removeMeasure(s, 0).measures.slice(1).map((m) => m.formula);
    expect(left).toEqual(["m0 * 0.0000001", "m0 / 1000000000000000000000", "m0 + 12345678901234567891"]);
    for (const f of left) expect(error(f)).toBeNull();
    // past the decimal's range the server refuses a number: so does the browser
    expect(error("m0 * 79228162514264337593543950335")).toBeNull();
    expect(error("m0 * 79,228,162,514,264,337,593,543,950,336")).toBe("عدد «79,228,162,514,264,337,593,543,950,336» در فرمول درست نیست.");
    expect(error("m0 * 100000000000000000000000000000")).toBe("عدد «100000000000000000000000000000» در فرمول درست نیست.");
  });

  it("are followed by a report's visual: measures by what they are (condition and display too), formulas by what they work out", () => {
    const from = spec({ agg: "count", filter: approved }, { agg: "count" }, { agg: "formula", formula: "m0 / m1", format: "percent" }, { agg: "count", window: "percent_of_total" });
    // reordered: the formula reads the same measures at their new places
    const to = spec({ agg: "count", window: "percent_of_total" }, { agg: "count" }, { agg: "count", filter: approved }, { agg: "formula", formula: "m2 ÷ m1", format: "decimal" });
    expect(Object.fromEntries(measureMoves(from, to))).toEqual({ m0: "m2", m1: "m1", m2: "m3", m3: "m0" });
    // another condition is another measure, and the formula over it is gone with it
    const other = spec({ agg: "count", filter: { field: "decision", op: "eq", value: "rejected" } }, { agg: "count" }, { agg: "formula", formula: "m0 / m1" }, { agg: "count" });
    expect(Object.fromEntries(measureMoves(from, other))).toEqual({ m1: "m1" });
    // a formula changed changes the measures' key; its label or format does not
    expect(measuresKey(from)).not.toBe(measuresKey({ ...from, measures: from.measures.map((m, i) => (i === 2 ? { ...m, formula: "m1 / m0" } : m)) }));
    expect(measuresKey(from)).toBe(measuresKey({ ...from, measures: from.measures.map((m, i) => (i === 2 ? { ...m, formula: "m0÷m1", label: "نرخ" } : m)) }));
  });
});
