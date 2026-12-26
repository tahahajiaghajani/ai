// The designer's quick lint of the context, the Persian names of helpers and default expressions — the same findings as
// the server's FormLinter at publish (tests/Raval.Tests/Forms/ExprContextTests.cs: Lint_knows_the_context_and_default_expressions).
// Run: npx vitest run src/modules/forms/designer/lint.test.ts
import { describe, expect, it } from "vitest";
import type { FormSchema } from "@/components/forms/schema";
import { quickLint, unknownName } from "./lint";

const lint = (components: object[]) => quickLint({ components } as FormSchema);

describe("quickLint: context and default expressions", () => {
  it("knows the context's variables, its helpers and the Persian names", () => {
    expect(lint([
      { type: "user", key: "applicant", label: "متقاضی", defaultExpr: "currentUser()" },
      { type: "text", key: "note", label: "یادداشت", visibleIf: "$me != null && hasRole('teller') && $today != '' && len($myRoles) > 0 && $myUnit != null" },
      { type: "date", key: "birth", label: "تولد", defaultExpr: "addDays(امروز(), -1)" },
    ])).toEqual([]);
  });

  it("explains unknown names and misplaced default expressions", () => {
    const issues = lint([
      { type: "text", key: "a", label: "الف", visibleIf: "$myunit != null" },
      { type: "number", key: "b", label: "ب", visibleIf: "age > 18" },
      { type: "text", key: "c", label: "ج", defaultExpr: "currentUser(" },
      { type: "text", key: "d", label: "د", defaultExpr: "فلان()" },
      { type: "calc", key: "e", label: "ه", calc: "1", defaultExpr: "2" },
      { type: "number", key: "age", label: "سن" },
      { type: "grid", key: "g", label: "جدول", components: [{ type: "text", key: "x", label: "x", defaultExpr: "today()" }] },
    ]);
    const message = (key: string, severity: string) => {
      const found = issues.filter((i) => i.key === key && i.severity === severity);
      expect(found, `${key} ${severity}`).toHaveLength(1);
      return found[0].message;
    };
    expect(message("a", "warning")).toContain("متغیرها: $me، $myUnit، $myRoles، $today");
    expect(issues.some((i) => i.key === "b")).toBe(false); // the form has a field «age»
    expect(message("c", "error")).toMatch(/^مقدار پیش‌فرض «c»: خطای نگارشی/);
    expect(message("d", "error")).toContain("تابع «فلان» شناخته نیست");
    expect(message("e", "warning")).toContain("نادیده گرفته می‌شود");
    expect(message("age", "warning")).toContain("هم‌نام تابع age()");
    expect(message("x", "warning")).toContain("ستون جدول");

    const noField = lint([{ type: "number", key: "n", label: "ن", visibleIf: "age > 18" }]);
    expect(noField).toHaveLength(1);
    expect(noField[0].message).toContain("تابع age() با پرانتز صدا زده می‌شود");
  });

  it("names what an unknown name is not, as the server does", () => {
    expect(unknownName("$you")).toBe("متغیر شناخته‌شده‌ای نیست؛ متغیرها: $me، $myUnit، $myRoles، $today.");
    expect(unknownName("سن")).toBe("فیلدی با این کلید نیست؛ تابع age() با پرانتز صدا زده می‌شود.");
    expect(unknownName("amount")).toBe("فیلدی با این کلید نیست.");
  });
});
