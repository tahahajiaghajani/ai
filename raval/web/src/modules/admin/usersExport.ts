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

/** The import's file limit (UserImportService.MaxFileMb on the server, which refuses larger files anyway). */
export const IMPORT_MAX_MB = 30;

/**
 * Why a file cannot go to the users import, before it is uploaded (null when it can): only .xlsx or .csv, at most
 * IMPORT_MAX_MB megabytes.
 */
export function importFileProblem(file: { name: string; size: number }, fa: (n: number) => string): string | null {
  if (!/\.(xlsx|csv)$/i.test(file.name)) return "فقط فایل اکسل (.xlsx) یا CSV پذیرفته می‌شود.";
  if (file.size > IMPORT_MAX_MB * 1024 * 1024) return `حجم فایل ورود حداکثر ${fa(IMPORT_MAX_MB)} مگابایت است.`;
  return null;
}

/**
 * The options of the import's commit, which sends the file the preview read (POST /admin/users/import/file): the mode,
 * the accounts' source, and whether to make temporary passwords (only local accounts have passwords).
 */
export function importCommitParams(mode: string, source: string, generatePasswords: boolean): Record<string, string | boolean> {
  return { mode: mode === "upsert" ? "upsert" : "create", source: source === "ldap" ? "ldap" : "local", generatePasswords: source !== "ldap" && generatePasswords };
}
