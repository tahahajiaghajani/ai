import { describe, expect, it } from "vitest";
import { usersExportUrl } from "./usersExport";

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
