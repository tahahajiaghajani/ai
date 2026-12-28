// Browser side of server/tests/Raval.Tests/Forms/expr-context-cases.json — also run by the server's ExprContextTests
// (ExprRunner and FormValidator): form expressions with the context ($me, $myUnit, $myRoles, $today), its helpers, the
// Persian names of helpers, and the defaults and rules of forms that read the person must give the same answers here.
// Run: npx vitest run src/lib/expr.context.test.ts
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { ALIASES, contextVars, evaluateExpr, helperName, HELPER_NAMES, readsPerson, spelling, type ExprContext } from "./expr";
import { formDefaults, validateForm } from "@/components/forms/FormRenderer";
import { needsPerson } from "@/components/forms/context";
import type { FormSchema } from "@/components/forms/schema";

interface Case { name: string; expr: string; vars?: Record<string, unknown>; person?: boolean; expected?: unknown; error?: boolean }
interface FormCase {
  name: string; schema: FormSchema; data?: Record<string, unknown>;
  defaults?: Record<string, unknown>; defaultsWithoutPerson?: Record<string, unknown>;
  errors?: Record<string, string>; errorsWithoutPerson?: Record<string, string>;
}

const CASES = "server/tests/Raval.Tests/Forms/expr-context-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const file = JSON.parse(readFileSync(where, "utf8")) as { context: ExprContext; aliases: Record<string, string>; cases: Case[]; forms: FormCase[] };

/** The file's context, or no person on the same day. */
const context = (person: boolean): ExprContext => (person ? file.context : { $me: null, $myUnit: null, $myRoles: [], $today: file.context.$today });
/** As the server answers: undefined is null. */
const json = (v: unknown) => JSON.stringify(v === undefined ? null : v);

describe("expression context (expr-context-cases.json)", () => {
  it("has the server's Persian names of helpers", () => {
    expect(ALIASES).toEqual(file.aliases);
    for (const helper of Object.values(ALIASES)) expect(HELPER_NAMES).toContain(helper);
    expect(helperName("واحد‌من")).toBe("currentUnit");
    expect(spelling("ميانگين")).toBe("میانگین");
    // names of the object prototype are no helpers
    expect(helperName("constructor")).toBeNull();
    expect(helperName("toString")).toBeNull();
  });

  it.each(file.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    const vars = { ...(c.vars ?? {}), ...contextVars(context(c.person ?? true)) };
    if (c.error) {
      expect(() => evaluateExpr(c.expr, vars)).toThrow();
      return;
    }
    expect(json(evaluateExpr(c.expr, vars))).toBe(json(c.expected));
  });

  it.each(file.forms.map((f) => [f.name, f] as const))("form: %s", (_, f) => {
    if (f.defaults) expect(formDefaults(f.schema, context(true))).toEqual(f.defaults);
    if (f.defaultsWithoutPerson) expect(formDefaults(f.schema, context(false))).toEqual(f.defaultsWithoutPerson);
    if (f.errors) expect(validateForm(f.schema, f.data ?? {}, undefined, { context: context(true) })).toEqual(f.errors);
    if (f.errorsWithoutPerson) expect(validateForm(f.schema, f.data ?? {}, undefined, { context: context(false) })).toEqual(f.errorsWithoutPerson);
  });

  it("fetches the person only for forms that read them", () => {
    expect(readsPerson("today() + age(birth)")).toBe(false);
    expect(readsPerson("نقش_دارد('x')")).toBe(true);
    expect(readsPerson("o[$me.id]")).toBe(true);
    expect(readsPerson("currentUnit(")).toBe(false);
    const s = (c: object): FormSchema => ({ components: [c as any] });
    expect(needsPerson(s({ type: "date", key: "d", label: "d", defaultExpr: "today()", visibleIf: "age(d) > 1" }))).toBe(false);
    expect(needsPerson(s({ type: "user", key: "u", label: "u", defaultExpr: "$me" }))).toBe(true);
    expect(needsPerson(s({ type: "grid", key: "g", label: "g", components: [{ type: "text", key: "c", label: "c", calc: "currentUnit().name" }] }))).toBe(true);
    expect(needsPerson(s({ type: "section", key: "s", visibleIf: "$myRoles.length > 0", components: [{ type: "text", key: "t", label: "t" }] }))).toBe(true);
  });

  it("reads Tehran's today without a context", () => {
    const vars = contextVars(null);
    expect(vars.$me).toBeNull();
    expect(vars.$myRoles).toEqual([]);
    expect(evaluateExpr("today() == $today && currentUser() == null && !hasRole('x')", vars)).toBe(true);
  });
});
