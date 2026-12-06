// Browser side of the expression helpers' parity: the same cases as the server's tests/Raval.Tests/Core/ExpressionTests.cs
// (Jint, which re-checks what the browser computed) must give the same answers here.
// Run: npx vitest run src/lib/expr.parity.test.ts
import { describe, expect, it } from "vitest";
import { evaluateExpr } from "./expr";

describe("parity with the server's ExpressionEngine", () => {
  // an empty field that is not text-like is null in expressions, a member of a missing object undefined
  it.each(["x", "o.missing", "undefined"])("text helpers read %s as no text", (missing) => {
    const vars = { x: null, o: {} };
    const run = (expr: string) => evaluateExpr(expr.split("$").join(missing), vars);
    const bool = (expr: string) => !!run(expr);

    expect(run("upper($)")).toBe("");
    expect(run("lower($)")).toBe("");
    expect(run("trim($)")).toBe("");
    expect(run("faDigits($)")).toBe("");
    expect(run("enDigits($)")).toBe("");
    expect(run("len(trim($))")).toBe(0);
    expect(bool("contains($, 'ul')")).toBe(false);
    expect(bool("contains($, 'def')")).toBe(false);
    expect(bool("contains('متن', $)")).toBe(true);
    expect(bool("startsWith($, 'n')")).toBe(false);
    expect(bool("startsWith($, 'u')")).toBe(false);
    expect(bool("startsWith('متن', $)")).toBe(true);
    expect(run("iif(contains($, 'n'), 'yes', 'no')")).toBe("no");
    expect(bool("validNationalCode($) || validLegalId($) || validSheba($) || validCard($) || validMobile($) || validPostalCode($)")).toBe(false);
    expect(bool("isEmpty($)")).toBe(true);
    expect(run("toText($)")).toBe("");
    expect(bool("contains([null, 'a'], $)")).toBe(missing === "x");
  });

  it("text helpers read lists as String(list)", () => {
    const vars = { tags: ["a", "b"], phones: ["09121234567"], nested: [[1, 2], [3]], due: ["2026-12-01"] };
    expect(evaluateExpr("toText(tags)", vars)).toBe("a,b");
    expect(evaluateExpr("upper(tags)", vars)).toBe("A,B");
    expect(evaluateExpr("trim(tags)", vars)).toBe("a,b");
    expect(evaluateExpr("faDigits(nested)", vars)).toBe("۱,۲,۳");
    expect(evaluateExpr("startsWith(tags, 'a,') && contains(tags, 'b') && !contains(tags, 'a,b')", vars)).toBe(true);
    expect(evaluateExpr("contains(nested, '1,2')", vars)).toBe(true);
    expect(evaluateExpr("validMobile(phones)", vars)).toBe(true);
    expect(evaluateExpr("addDays(due, 2)", vars)).toBe("2026-12-03");
    expect(evaluateExpr("jalali(due)", vars)).toBe("1405/09/10");
  });

  it("an argument a call leaves out is undefined", () => {
    expect(evaluateExpr("len()", {})).toBe(0);
    expect(evaluateExpr("isEmpty()", {})).toBe(true);
    expect(evaluateExpr("contains([1])", {})).toBe(false);
    expect(evaluateExpr("contains(['undefined'])", {})).toBe(true);
    expect(evaluateExpr("upper()", {})).toBe("");
    expect(evaluateExpr("startsWith('متن')", {})).toBe(true);
    expect(evaluateExpr("diffDays('2026-12-01')", {})).toBe(0);
  });

  it("lookupValue reads the columns taken with a lookup's choice", () => {
    const vars = {
      customer: { value: "C1", label: "علی", recordId: "r1", fields: { creditLimit: 100, zero: 0, none: null } },
      items: [{ value: "P1", fields: { price: 100 } }, { value: "P2", fields: { price: 250 } }, { value: "P3" }],
      plain: "C1", empty: null, odd: { fields: [1, 2] },
    };
    expect(evaluateExpr("lookupValue(customer, 'creditLimit') * 2", vars)).toBe(200);
    expect(evaluateExpr("lookupValue(customer, 'zero')", vars)).toBe(0);
    expect(evaluateExpr("lookupValue(customer, 'none') === null && lookupValue(customer, 'missing') === null", vars)).toBe(true);
    expect(evaluateExpr("lookupValue(customer, 'toString') === null && lookupValue(customer) === null", vars)).toBe(true);
    expect(evaluateExpr("lookupValue(plain, 'creditLimit') === null && lookupValue(empty, 'creditLimit') === null && lookupValue(odd, '0') === null", vars)).toBe(true);
    expect(evaluateExpr("sum(lookupValue(items, 'price'))", vars)).toBe(350);
    expect(evaluateExpr("count(lookupValue(items, 'price'))", vars)).toBe(2);
    expect(evaluateExpr("lookupValue(items, 'price')[2] === null && len(lookupValue(items, 'price')) === 3", vars)).toBe(true);
  });
});
