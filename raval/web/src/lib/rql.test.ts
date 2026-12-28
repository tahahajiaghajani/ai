// Browser side of the RQL parity: every case of server/tests/Raval.Tests/Core/rql-cases.json — also run by the server's
// tests/Raval.Tests/Core/RqlTests.cs — must give exactly the same condition, sort, errors and texts here.
// Run: npx vitest run src/lib/rql.test.ts
import { describe, expect, it } from "vitest";
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { evaluate, type Condition, type ConditionContext } from "./conditions";
import { format, parse, scan, suggest, type RqlField, type RqlSort } from "./rql";

interface Case {
  name: string;
  /** its own now (e.g. in a summer of daylight saving), else the file's */
  now?: string;
  fields?: string;
  text?: string;
  condition?: Condition | null;
  sort?: RqlSort[];
  errors?: { message: string; start: number; end: number }[];
  names?: { kind: string; text: string; start: number; end: number }[];
  persian?: boolean;
  format?: string;
  formatFa?: string;
  formatKeys?: string;
  matches?: number[];
  parity?: boolean;
  formatCondition?: Condition;
  formatSort?: RqlSort[];
  /** the name of its own record set (recordSets), else the file's records */
  records?: string;
}

// the test file's own location when it is a file: URL, else the project folder vitest runs in (raval/web)
const CASES = "server/tests/Raval.Tests/Core/rql-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const file = JSON.parse(readFileSync(where, "utf8")) as {
  now: string;
  context: { userId: string; username: string; orgUnitId: string; groups: string[]; attributes: Record<string, unknown> };
  fieldSets: Record<string, RqlField[]>;
  records: Record<string, any>[];
  recordSets: Record<string, Record<string, any>[]>;
  cases: Case[];
};

const now = new Date(file.now);
const fieldsOf = (c: Case) => file.fieldSets[c.fields ?? "loan"];
const nowOf = (c: Case) => (c.now ? new Date(c.now) : now);
const loan = file.fieldSets.loan;

describe("RQL cases shared with the server (rql-cases.json)", () => {
  it("has at least 60 cases", () => expect(file.cases.length).toBeGreaterThanOrEqual(60));

  for (const c of file.cases.filter((x) => x.text !== undefined)) {
    it(c.name, () => {
      const fields = fieldsOf(c);
      const r = parse(c.text!, fields, { now: nowOf(c) });
      expect(r.condition).toEqual(c.condition);
      expect(r.sort).toEqual(c.sort);
      expect(r.errors).toEqual(c.errors);
      expect(r.names).toEqual(c.names ?? []);
      expect(r.persian).toBe(c.persian ?? false);
      if (c.format !== undefined) {
        expect(format(r.condition, r.sort, fields)).toBe(c.format);
        expect(format(r.condition, r.sort, fields, { persian: true })).toBe(c.formatFa);
      }
      if (!r.ok) return;
      // the text of a condition reads back as the same condition and sort
      for (const options of [{}, { persian: true }, { useKeys: true }]) {
        const text = format(r.condition, r.sort, fields, options);
        const back = parse(text, fields, { now: nowOf(c) });
        expect(back.errors).toEqual([]);
        expect(back.condition).toEqual(r.condition);
        expect(back.sort).toEqual(r.sort);
      }
    });
  }

  for (const c of file.cases.filter((x) => x.formatCondition !== undefined)) {
    it(c.name, () => {
      const fields = fieldsOf(c);
      expect(format(c.formatCondition, c.formatSort, fields)).toBe(c.format);
      expect(format(c.formatCondition, c.formatSort, fields, { persian: true })).toBe(c.formatFa);
      expect(format(c.formatCondition, c.formatSort, fields, { useKeys: true })).toBe(c.formatKeys);
    });
  }
});

describe("a long text of misspelt names on a large form", () => {
  it("stops after 20 errors and stays cheap to parse, scan and suggest on every key", () => {
    const fields: RqlField[] = Array.from({ length: 400 }, (_, i) => ({ key: `field_${String(i).padStart(3, "0")}`, label: `برچسب نسبتاً بلند فیلد شمارهٔ ${String(i).padStart(3, "0")}`, type: "text" }));
    let text = "";
    while (text.length < 3950) text += "برچسب_نسبتا_بلندی_که_نیست = 1 AND ";
    text = text.slice(0, 3990).replace(/[ AND]+$/, "");
    parse(text, fields); // the field names are compared once per field list
    const started = performance.now();
    const r = parse(text, fields);
    scan(text, fields);
    suggest(text, text.length, fields);
    expect(r.errors.length).toBe(20);
    expect(r.errors[0].message).toBe("فیلد «برچسب_نسبتا_بلندی_که_نیست» شناخته نیست.");
    expect(performance.now() - started).toBeLessThan(400); // over a second each before; a few ms on a quiet machine
  });
});

describe("texts of ConditionBuilder conditions read back as the same condition", () => {
  const conditions: Condition[] = [
    { field: "fullName", op: "contains", value: "*VIP" },
    { field: "fullName", op: "startsWith", value: "*" },
    { field: "fullName", op: "endsWith", value: "x*" },
    { field: "fullName", op: "startsWith", value: "**a\\*" },
    { field: "fullName", op: "ncontains", value: "*" },
    { field: "fullName", op: "contains", ref: "user.id" } as Condition,
    { field: "dueDate", op: "gte", value: "1753-02-16" },
  ];
  for (const condition of conditions)
    it(JSON.stringify(condition), () => {
      for (const options of [{}, { persian: true }]) {
        const text = format(condition, null, loan, options);
        const back = parse(text, loan, { now });
        expect(back.errors).toEqual([]);
        expect(back.condition).toEqual(condition);
      }
    });
});

// The browser's evaluator (lib/conditions.ts) selects the same records as the server for the compiled conditions, where
// it knows the references used (it reads user.id, user.username, user.orgUnitId, user.groups, user.attributes.* and env.now).
describe("compiled conditions in the browser evaluator", () => {
  const known = (r: string) => ["user.id", "user.username", "user.orgUnitId", "user.groups", "env.now"].includes(r) || r.startsWith("user.attributes.");
  const refs = (c: any): string[] => (!c || typeof c !== "object" ? [] : Array.isArray(c) ? c.flatMap(refs) : [...(typeof c.ref === "string" ? [c.ref] : []), ...Object.values(c).flatMap(refs)]);
  const ctx: ConditionContext = { ...file.context, now };
  const value = (record: Record<string, any>, key: string) => {
    const v = record[key];
    if (key.startsWith("$")) return v;
    const type = loan.find((f) => f.key === key)?.type;
    if (type === "user" || type === "group" || type === "orgUnit") return v && typeof v === "object" ? v.id : v;
    if (type === "users") return Array.isArray(v) ? v.map((x) => (x && typeof x === "object" ? x.id : x)) : v;
    return v;
  };
  for (const c of file.cases.filter((x) => x.matches !== undefined)) {
    const condition = parse(c.text!, loan, { now: nowOf(c) }).condition;
    if (!refs(condition).every(known)) continue;
    it(c.name, () => {
      const records = c.records ? file.recordSets[c.records] : file.records;
      const got = records.map((r, i) => (evaluate(condition, (k) => value(r, k), { ...ctx, now: nowOf(c) }) ? i : -1)).filter((i) => i >= 0);
      expect(got).toEqual(c.matches);
    });
  }
});

describe("Jalali days", () => {
  it("agree with the server around leap years", () => {
    const days: [string, string][] = [
      ["1399/12/30", "2021-03-20"], ["1400/01/01", "2021-03-21"], ["1403/12/30", "2025-03-20"], ["1404/01/01", "2025-03-21"],
      ["1405/12/29", "2027-03-20"], ["1406/01/01", "2027-03-21"], ["1408/12/30", "2030-03-20"], ["1409/01/01", "2030-03-21"],
    ];
    for (const [jalali, iso] of days) expect((parse(`dueDate = ${jalali}`, loan).condition as any).value).toBe(iso);
    expect(parse("dueDate = 1405/12/30", loan).errors.length).toBe(1);
  });
});

describe("editor support", () => {
  it("colours tokens", () => {
    const text = "مبلغ > 5 و شعبه در («تهران») مرتب بر اساس مبلغ نزولی";
    const s = scan(text, loan);
    expect(s.tokens.map((t) => t.kind)).toEqual([
      "field", "operator", "number", "keyword", "field", "keyword", "paren", "string", "paren", "keyword", "keyword", "keyword", "field", "keyword",
    ]);
    expect(s.persian).toBe(true);
    expect(s.expect).toBe("sortEnd");
    expect(scan("dueDate >= startOfMonth(-1) AND x", loan).tokens.map((t) => t.kind)).toEqual(["field", "operator", "function", "keyword", "field"]);
  });

  it("knows what comes next", () => {
    expect(scan("", loan).expect).toBe("field");
    expect(scan("branch ", loan).expect).toBe("operator");
    expect(scan("branch = ", loan).expect).toBe("value");
    expect(scan("branch IN (", loan).expect).toBe("value");
    expect(scan("branch IN (\"thr\", ", loan).expect).toBe("value");
    expect(scan("branch IN (\"thr\") ", loan).expect).toBe("connector");
    expect(scan("team IN myGroups() ", loan).expect).toBe("connector");
    expect(scan("amount BETWEEN 1 ", loan).expect).toBe("connector");
    expect(scan("amount BETWEEN 1 AND ", loan).expect).toBe("value");
    expect(scan("amount BETWEEN 1 AND 2 AND ", loan).expect).toBe("field");
    expect(scan("ORDER BY amount ", loan).expect).toBe("direction");
    expect(scan("ORDER BY amount DESC, ", loan).expect).toBe("sort");
  });

  it("suggests fields, operators, options and keywords", () => {
    const f = suggest("شعب", 3, loan);
    expect(f.from).toBe(0);
    expect(f.items.map((x) => x.insert)).toContain("شعبه");
    const ops = suggest("شعبه ", 5, loan).items.map((x) => x.insert);
    expect(ops).toEqual(["=", "!=", "IN", "NOT IN", "IS EMPTY"]);
    const fa = suggest("مبلغ > 5 و شعبه ", 16, loan).items.map((x) => x.insert);
    expect(fa).toContain("در");
    const options = suggest("شعبه = «ته", 10, loan);
    expect(options.from).toBe(7);
    expect(options.items.map((x) => x.insert)).toEqual(["«تهران»"]);
    expect(suggest("officer = ", 10, loan).items.map((x) => x.insert)).toEqual(["currentUser()"]);
    expect(suggest("officer = ", 10, loan).state.field?.key).toBe("officer");
    expect(suggest("dueDate >= ", 11, loan).items.map((x) => x.insert)).toContain("startOfMonth()");
    expect(suggest("branch = \"thr\" ", 15, loan).items.map((x) => x.insert)).toEqual(["AND", "OR", "ORDER BY"]);
    expect(suggest("ORDER BY ", 9, loan).items.map((x) => x.detail)).not.toContain("tags");
  });

  it("completes keywords of several words from where they start, and drops what is typed in full", () => {
    const is = suggest("fullName IS ", 12, loan);
    expect([is.from, is.items.map((x) => x.insert)]).toEqual([9, ["IS EMPTY", "IS NOT EMPTY"]]);
    const isNot = suggest("fullName IS NOT ", 16, loan);
    expect([isNot.from, isNot.items.map((x) => x.insert)]).toEqual([9, ["IS NOT EMPTY"]]);
    expect(suggest("fullName IS EMPTY", 17, loan).items).toEqual([]);
    const fa = suggest("مبلغ > 5 و شعبه خالی ", 21, loan);
    expect([fa.from, fa.items.map((x) => x.insert)]).toEqual([16, ["خالی است"]]);
    expect(suggest("fullName خالی ن", 15, loan).items.map((x) => x.insert)).toEqual(["خالی نیست"]);
    const order = suggest("amount > 5 ORDER B", 18, loan);
    expect([order.from, order.items.map((x) => x.insert)]).toEqual([11, ["ORDER BY"]]);
    const faOrder = suggest("مبلغ > 5 مرتب بر ", 17, loan);
    expect([faOrder.from, faOrder.items.map((x) => x.insert)]).toEqual([9, ["مرتب بر اساس"]]);
    expect(suggest("ORDER ", 6, loan).items.map((x) => x.insert)).toEqual(["ORDER BY"]);
    // a relative date keeps its sign
    const rel = suggest("dueDate >= -7", 13, loan);
    expect(rel.from).toBe(11);
    expect(rel.items.map((x) => x.insert)).toEqual(["-7d"]);
    expect(suggest("dueDate >= -7d", 14, loan).items).toEqual([]);
    expect(suggest("amount > 5 ORDER BY amount DESC", 31, loan).items).toEqual([]);
  });

  it("handles labels of several words written without quotes", () => {
    expect(scan("تاریخ ثبت >= today()", loan).tokens.map((t) => t.kind)).toEqual(["field", "field", "operator", "function"]);
    expect(scan("تاریخ ثبت ", loan).field?.key).toBe("$createdAt");
    const s = suggest("تاریخ ث", 7, loan);
    expect(s.from).toBe(0);
    expect(s.items.map((x) => x.insert)).toEqual(["«تاریخ ثبت»"]);
  });
});
