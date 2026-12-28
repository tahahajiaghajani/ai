// The browser's evaluator gives the answers of the server's ConditionEvaluator (and of its SQL form):
// the same cases as server tests/Raval.Tests/Core/ConditionTests.cs SqlParityForOrderingAndUnitTrees, the cases of
// server/tests/Raval.Tests/Core/condition-cases.json (arrays and a grid's rows, and how they cross dates and numbers; a
// variable's JSON types; text holding a timestamp), which ConditionTests and ConditionConsumerTests run in memory and in SQL,
// and those of ConditionDateTests (Jalali days) and ConditionTests.ATextFieldAgainstANumber.
import { describe, expect, it } from "vitest";
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { address, evaluate, jalaliDate, network, type Condition, type ConditionContext, type IpAddress } from "./conditions";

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
  /** a date column (ISO instants) against date literals, arrays and blanks */
  dates: { records: { at?: string }[]; cases: { condition: Condition; matches: number[] }[] };
  /** one value of each JSON type in a process variable, for a person (their unit and attributes) at a time */
  values: {
    context: { orgUnitId: string; attributes: Record<string, unknown> };
    now: string;
    records: Record<string, unknown>[];
    cases: { condition: Condition; matches: number[] }[];
  };
  /** text holding a timestamp (a text field, a variable), at a time */
  timestamps: { now: string; records: Record<string, unknown>[]; cases: { condition: Condition; matches: number[] }[] };
  /** «inCidr»: values holding IP addresses, for a request from context.ip by a person with context.attributes */
  networks: {
    context: { ip: string; attributes: Record<string, unknown> };
    records: Record<string, unknown>[];
    cases: { condition: Condition; matches: number[] }[];
  };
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

describe("a date column against date literals, arrays and blanks, as the server reads it", () => {
  const { records, cases } = shared.dates;
  for (const { condition, matches } of cases)
    it(JSON.stringify(condition), () => {
      expect(records.map((r, i) => (evaluate(condition, (k) => (r as Record<string, unknown>)[k]) ? i : -1)).filter((i) => i >= 0)).toEqual(matches);
    });
});

// The server's ConditionConsumerTests runs these in memory and in SQL (a case and the case lists, a form's text field and
// the record lists): a value by its JSON type — a number exactly and «٫» before its decimals, a list holding values, an
// object a row, yes/no its text —, and text holding a timestamp a stored date by one grammar.
describe("one value of each JSON type in a variable, as the server reads it", () => {
  const { context, now, records, cases } = shared.values;
  const person: ConditionContext = {
    orgUnitId: context.orgUnitId,
    attributes: context.attributes,
    now: new Date(now),
    unitPath: (id) => (id === context.orgUnitId ? [id] : undefined),
  };
  for (const { condition, matches } of cases)
    it(JSON.stringify(condition), () => {
      expect(records.map((r, i) => (evaluate(condition, (k) => r[k], person) ? i : -1)).filter((i) => i >= 0)).toEqual(matches);
    });
});

describe("text holding a timestamp, as the server reads it", () => {
  const { now, records, cases } = shared.timestamps;
  for (const { condition, matches } of cases)
    it(JSON.stringify(condition), () => {
      expect(records.map((r, i) => (evaluate(condition, (k) => r[k], { now: new Date(now) }) ? i : -1)).filter((i) => i >= 0)).toEqual(matches);
    });
});

// The server's ConditionTests.NetworksAgreeInMemoryAndInSql runs these in memory and in SQL (core.cond_inet): a text holding
// an IP address in one of the networks given, both read by one grammar, for the request's address (env.ip) as for a field.
describe("«inCidr»: an address in one of the networks, as the server reads both", () => {
  const { context, records, cases } = shared.networks;
  const person: ConditionContext = { ip: context.ip, attributes: context.attributes };
  for (const { condition, matches } of cases)
    it(JSON.stringify(condition), () => {
      expect(records.map((r, i) => (evaluate(condition, (k) => r[k], person) ? i : -1)).filter((i) => i >= 0)).toEqual(matches);
    });

  // the server's IpAllowListTests (AddressesAreReadByOneGrammar, NetworksAreReadByOneGrammar)
  const text = (a: IpAddress | null) =>
    !a ? null : a.v4 ? a.bytes.join(".") : Array.from({ length: 8 }, (_, i) => ((a.bytes[2 * i] << 8) | a.bytes[2 * i + 1]).toString(16)).join(":");
  it("reads addresses by the server's grammar", () => {
    expect(text(address("10.1.2.3"))).toBe("10.1.2.3");
    expect(text(address("۱۹۲.۱۶۸.۱.۲"))).toBe("192.168.1.2");
    expect(text(address("::ffff:10.1.2.3"))).toBe("10.1.2.3");
    expect(text(address("::FFFF:a01:203"))).toBe("10.1.2.3");
    expect(text(address("2001:DB8::1"))).toBe("2001:db8:0:0:0:0:0:1");
    expect(text(address("1:2:3:4:5:6:1.2.3.4"))).toBe("1:2:3:4:5:6:102:304");
    expect(text(address("::"))).toBe("0:0:0:0:0:0:0:0");
    for (const bad of ["10.1", "0x0a.1.2.3", "256.1.1.1", "1.2.3.4.5", "fe80::1%4", "1::2::3", "1:2:3:4:5:6:7:8:9", "1:2:3:4:5:6:7::8",
      "12345::1", "1.2.3.4::1", "10.1.2.3/8", "", ":::", ":1", "1:"])
      expect(address(bad), bad).toBeNull();
  });

  it("reads networks by the server's grammar, clearing the bits after the prefix", () => {
    expect(network("192.168.10.77/24")).toEqual({ v4: true, prefix: 24, bytes: [192, 168, 10, 0] });
    expect(network("10.1.2.3")).toEqual({ v4: true, prefix: 32, bytes: [10, 1, 2, 3] });
    expect(network("::ffff:10.0.0.0/8")).toEqual({ v4: true, prefix: 8, bytes: [10, 0, 0, 0] });
    expect(network("2001:db8::1/32")?.bytes.slice(0, 6)).toEqual([0x20, 0x01, 0x0d, 0xb8, 0, 0]);
    for (const bad of ["::ffff:10.0.0.0/104", "10.0.0.0/33", "10.0.0.0/", "10.0.0.0/ 8", "10.0.0.0/0008", "branch subnet"])
      expect(network(bad), bad).toBeNull();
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
    // ISO literals keep their instants (a date alone is its Tehran midnight, as a time without a zone is Tehran time)
    [{ field: "f", op: "gte", value: "2025-09-23" }, [2, 3, 4, 5], [2, 3, 4]],
    [{ field: "f", op: "lt", value: "2025-09-23T00:00" }, [0, 1], [0, 1]],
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
