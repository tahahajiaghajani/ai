// Demo mode (docs/spec/DEMO.md §3), shared by its three pieces: the quick sign-in under the sign-in form
// (DemoQuickSignIn), the header's «تغییر کاربر» (DemoSwitcher) and the thin «نسخهٔ نمایشی» banner (DemoBanner). The
// server lists the demo accounts while the mode is on (GET /api/auth/demo, anonymous); off, it answers 404 and none of
// the pieces shows.
import { useQuery } from "@tanstack/react-query";
import { api, ApiError } from "@/app/api";
import { normalize } from "@/lib/persian";

export interface DemoAccount {
  id: string;
  username: string;
  displayName: string;
  title?: string | null;
  /** the person's unit */
  unit?: string | null;
  /** the person's business roles (names) */
  roles: string[];
  /** the person's own colour (#rrggbb), the same in every installation */
  color: string;
  /** the workspaces the person shows up in (the seeder's attributes.demoHint) */
  hints: string[];
  /** a system administrator */
  admin: boolean;
}

export interface DemoInfo {
  /** the banner's line (the «demo» settings' notice) */
  notice?: string | null;
  /** the active demo accounts, by name */
  accounts: DemoAccount[];
}

/** The query of GET /api/auth/demo; the «حالت نمایشی» settings card refreshes it after a save. */
export const DEMO_QUERY_KEY = ["demo"] as const;

/** Demo mode as the server tells it: its notice and accounts, or null while it is off (404). */
export function useDemo() {
  return useQuery({
    queryKey: DEMO_QUERY_KEY,
    queryFn: async (): Promise<DemoInfo | null> => {
      try {
        return await api.get<DemoInfo>("/auth/demo");
      } catch (e) {
        if (e instanceof ApiError && e.status === 404) return null;
        throw e;
      }
    },
    retry: false,
    staleTime: 60_000,
  });
}

/** The workspaces the accounts show up in, for the filter chips: in the order the list brings them — the server lists the
 *  people as the org chart orders them (the CEO first) and each person's workspaces in the order the seeder made them. */
export function demoWorkspaces(accounts: DemoAccount[]): string[] {
  const seen: string[] = [];
  for (const a of accounts) for (const hint of a.hints) if (!seen.includes(hint)) seen.push(hint);
  return seen;
}

/** The filter chip that keeps everyone. */
export const ALL = "";

/** Whether a filter chip keeps the account: «همه» (ALL) everyone, a workspace the people who show up in it. */
export function inWorkspace(a: DemoAccount, workspace: string): boolean {
  return workspace === ALL || a.hints.includes(workspace);
}

/** The colours of the workspaces' tags and chips, by their place among them (AntD's preset colours): the demo's three
 *  workspaces come green, indigo and orange, their own colours. */
const WORKSPACE_COLORS = ["green", "geekblue", "orange", "cyan", "magenta", "gold", "purple", "volcano"] as const;

export function workspaceColor(workspaces: string[], workspace: string): string | undefined {
  const i = workspaces.indexOf(workspace);
  return i < 0 ? undefined : WORKSPACE_COLORS[i % WORKSPACE_COLORS.length];
}

/** The banner's title. */
export const DEMO_TITLE = "نسخهٔ نمایشی";

/** The title however it is written, once normalized (ZWNJ a space, «ۀ» and «هٔ» «ه»): «نسخهٔ نمایشی», «نسخه نمایشی»,
 *  «نسخه‌ی نمایشی». */
const TITLE = /^نسخه(?: ?ی)? نمایشی$/;
const SEPARATORS = /^[\s\-–—:،,.|]+/;

/** The notice without the title it may start with (the seeder's «نسخهٔ نمایشی — همهٔ نام‌ها …»): what follows the title
 *  and its dash, colon or comma; the notice as it is when it does not start with the title («نسخهٔ نمایشی‌ها …» does
 *  not); null when nothing is left. */
export function noticeAfterTitle(notice?: string | null): string | null {
  const text = notice?.trim() ?? "";
  if (!text) return null;
  for (let i = 1; i <= Math.min(text.length, 24); i++) {
    if (!TITLE.test(normalize(text.slice(0, i)).replace(/\s+/g, " ").trim())) continue;
    // the title's last letter may carry marks the comparison leaves out (a hamza above, a kasra)
    const rest = text.slice(i).replace(/^[\u0621\u0640\u064B-\u065F\u0670]+/, "");
    if (rest && !SEPARATORS.test(rest)) return text;
    return rest.replace(SEPARATORS, "") || null;
  }
  return text;
}

/** Whether the account answers a search: by its name, user name, title, unit, roles or workspaces, however the letters
 *  are written (normalize). */
export function demoMatches(a: DemoAccount, q: string): boolean {
  const term = normalize(q.trim());
  if (!term) return true;
  return normalize([a.displayName, a.username, a.title, a.unit, ...a.roles, ...a.hints].filter(Boolean).join(" ")).includes(term);
}

/** The initials an avatar shows: the first letters of the first two words of the name. */
export function initials(name: string): string {
  return name.trim().split(/\s+/).filter(Boolean).slice(0, 2).map((w) => [...w][0]).join("");
}

/** After a switch the app starts over at "/" as the new person: a full load, so caches, the live connection and the tab's
 *  per-person state (the assistant's conversation in sessionStorage, as at sign-out) begin anew. An object, so tests can
 *  watch it (jsdom navigates nowhere). */
export const demoNavigation = {
  startOver(): void {
    try {
      sessionStorage.clear();
    } catch {
      /* storage blocked */
    }
    window.location.assign("/");
  },
};
