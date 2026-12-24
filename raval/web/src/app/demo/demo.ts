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

/** The group of the people without a hint, shown last. */
export const OTHERS = "سایر";

export interface DemoGroup {
  hint: string;
  accounts: DemoAccount[];
}

/** The accounts grouped by the workspaces they show up in (a person with several hints is in each of their groups): the
 *  groups in alphabetical order, the people without a hint last, each group in the order the accounts came. */
export function demoGroups(accounts: DemoAccount[]): DemoGroup[] {
  const groups = new Map<string, DemoAccount[]>();
  for (const a of accounts)
    for (const hint of a.hints.length ? a.hints : [OTHERS]) {
      const list = groups.get(hint) ?? [];
      if (!list.includes(a)) list.push(a);
      groups.set(hint, list);
    }
  return [...groups.entries()]
    .sort(([a], [b]) => (a === b ? 0 : a === OTHERS ? 1 : b === OTHERS ? -1 : a.localeCompare(b, "fa")))
    .map(([hint, list]) => ({ hint, accounts: list }));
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
