import { describe, expect, it } from "vitest";
import { IMPORT_MAX_MB, importCommitParams, importFileProblem, usersExportUrl } from "./usersExport";

describe("usersExportUrl", () => {
  it("leaves empty filters out", () => {
    expect(usersExportUrl("csv", { q: "", status: "" })).toBe("/api/admin/users/export?format=csv");
    expect(usersExportUrl("xlsx", { q: "  ", status: "locked", unit: null })).toBe("/api/admin/users/export?format=xlsx");
  });

  it("keeps the filters the export understands", () => {
    const url = new URL(usersExportUrl("csv", { q: "رضایی", status: "disabled", unit: "u-1", subtree: true }), "http://x");
    expect(url.searchParams.get("q")).toBe("رضایی");
    expect(url.searchParams.get("status")).toBe("disabled");
    expect(url.searchParams.get("orgUnitId")).toBe("u-1");
    expect(url.searchParams.get("subtree")).toBe("true");
  });
});

describe("importFileProblem", () => {
  const fa = (n: number) => `«${n}»`;

  it("accepts spreadsheets and CSV files within the limit", () => {
    expect(importFileProblem({ name: "users.XLSX", size: 1024 }, fa)).toBeNull();
    expect(importFileProblem({ name: "کاربران.csv", size: IMPORT_MAX_MB * 1024 * 1024 }, fa)).toBeNull();
  });

  it("refuses other files and files over the limit, as the server does", () => {
    expect(importFileProblem({ name: "users.xls", size: 10 }, fa)).toContain("xlsx");
    expect(importFileProblem({ name: "users.csv", size: IMPORT_MAX_MB * 1024 * 1024 + 1 }, fa)).toBe(`حجم فایل ورود حداکثر «${IMPORT_MAX_MB}» مگابایت است.`);
  });
});

describe("importCommitParams", () => {
  it("sends the options with the file, as the commit reads them", () => {
    expect(importCommitParams("upsert", "local", true)).toEqual({ mode: "upsert", source: "local", generatePasswords: true });
    expect(importCommitParams("create", "local", false)).toEqual({ mode: "create", source: "local", generatePasswords: false });
  });

  it("makes no passwords for directory accounts", () => {
    expect(importCommitParams("create", "ldap", true)).toEqual({ mode: "create", source: "ldap", generatePasswords: false });
    expect(importCommitParams("anything", "other", true)).toEqual({ mode: "create", source: "local", generatePasswords: true });
  });
});
