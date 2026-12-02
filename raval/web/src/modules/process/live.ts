import type { Query, QueryClient } from "@tanstack/react-query";

/** What a "kartable.changed" push names: the cases and tasks that changed, or `all` when there were many. */
export interface KartablePush {
  instances?: string[];
  tasks?: string[];
  all?: boolean;
}

/** At most one refresh of the kartable per window: the first push at once, the rest together at the end of it. */
export const KARTABLE_REFRESH_MS = 3000;

interface Pending {
  instances: Set<string>;
  tasks: Set<string>;
  all: boolean;
}

const caseOf = (q: Query): string | undefined => (q.state.data as { instance?: { id?: string } } | undefined)?.instance?.id;

/** Does a pending push concern this open task or case page? (lists and counts are always refreshed) */
export function concerns(p: Pending, q: Query): boolean {
  const [kind, id] = q.queryKey as [string, unknown];
  if (kind === "task") return p.all || p.tasks.has(String(id)) || (caseOf(q) !== undefined && p.instances.has(caseOf(q)!));
  if (kind === "instance") return p.all || p.instances.has(String(id));
  return false;
}

/**
 * The refresh a kartable push triggers, coalesced: a busy group queue pushes to every member on every task event, and
 * every open kartable, home widget, task or case page used to refetch at once on each push. Now the kartable lists and
 * counts are refreshed at most once per window (only those on screen refetch; a fetch already running is not repeated),
 * and an open task or case page only when the push names its task or case.
 */
export function createKartableRefresh(qc: Pick<QueryClient, "invalidateQueries">, windowMs = KARTABLE_REFRESH_MS, now: () => number = Date.now) {
  let last = Number.NEGATIVE_INFINITY;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let pending: Pending | undefined;

  const flush = () => {
    timer = undefined;
    const p = pending;
    pending = undefined;
    if (!p) return;
    last = now();
    void qc.invalidateQueries({ queryKey: ["kartable"] }, { cancelRefetch: false });
    void qc.invalidateQueries({ predicate: (q) => concerns(p, q) }, { cancelRefetch: false });
  };

  return (data?: KartablePush) => {
    const p = (pending ??= { instances: new Set(), tasks: new Set(), all: false });
    if (!data || data.all) p.all = true;
    data?.instances?.forEach((i) => p.instances.add(String(i)));
    data?.tasks?.forEach((t) => p.tasks.add(String(t)));
    if (timer !== undefined) return;
    const wait = last + windowMs - now();
    if (wait <= 0) flush();
    else timer = setTimeout(flush, wait);
  };
}

const refreshers = new WeakMap<object, (data?: KartablePush) => void>();

/** One refresher per query client, shared by every page that listens (the home widget and the kartable together). */
export function kartableRefresh(qc: QueryClient) {
  let r = refreshers.get(qc);
  if (!r) refreshers.set(qc, (r = createKartableRefresh(qc)));
  return r;
}
