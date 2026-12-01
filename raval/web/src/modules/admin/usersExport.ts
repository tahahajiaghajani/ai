/**
 * The users export for the Users page's filters. Empty filters are left out: "?status=" once made the server look for
 * people whose status is the empty string, and every export came back with the header row only.
 */
export function usersExportUrl(format: "xlsx" | "csv", filters: { q?: string; status?: string; unit?: string | null; subtree?: boolean }): string {
  const p = new URLSearchParams({ format });
  const q = filters.q?.trim();
  if (q) p.set("q", q);
  // the page's other filters (locked, two-step, administrators) are not export filters
  if (filters.status === "active" || filters.status === "disabled") p.set("status", filters.status);
  if (filters.unit) {
    p.set("orgUnitId", filters.unit);
    p.set("subtree", String(!!filters.subtree));
  }
  return `/api/admin/users/export?${p}`;
}
