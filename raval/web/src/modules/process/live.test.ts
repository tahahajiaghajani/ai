// Kartable pushes are coalesced: a busy group queue must not make every open page refetch on every task event.
// Run: npx vitest run --dir src/modules/process
import type { Query } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createKartableRefresh } from "./live";

type Call = [{ queryKey?: unknown[]; predicate?: (q: Query) => boolean }, { cancelRefetch?: boolean }?];

const query = (queryKey: unknown[], data?: unknown) => ({ queryKey, state: { data } }) as unknown as Query;

describe("kartable live refresh", () => {
  let now = 0;
  beforeEach(() => {
    vi.useFakeTimers();
    now = 1_000_000;
  });
  afterEach(() => vi.useRealTimers());

  const setup = () => {
    const calls: Call[] = [];
    const qc = { invalidateQueries: vi.fn((...args: unknown[]) => { calls.push(args as Call); return Promise.resolve(); }) };
    const push = createKartableRefresh(qc, 3000, () => now);
    const advance = (ms: number) => { now += ms; vi.advanceTimersByTime(ms); };
    const kartableRefreshes = () => calls.filter(([f]) => JSON.stringify(f.queryKey) === '["kartable"]').length;
    return { calls, push, advance, kartableRefreshes };
  };

  it("refreshes at once, then at most once per window however many pushes come", () => {
    const { push, advance, kartableRefreshes, calls } = setup();
    push({ instances: ["c1"], tasks: ["t1"] });
    expect(kartableRefreshes()).toBe(1);
    // forty task events of the group queue in the next three seconds
    for (let i = 0; i < 40; i++) {
      push({ instances: [`c${i + 2}`], tasks: [`t${i + 2}`] });
      advance(70);
    }
    expect(kartableRefreshes()).toBe(1);
    advance(300); // the end of the window: one refresh for all forty
    expect(kartableRefreshes()).toBe(2);
    advance(3000);
    expect(kartableRefreshes()).toBe(2);
    // a fetch already running is not started again
    expect(calls.every(([, o]) => o?.cancelRefetch === false)).toBe(true);
  });

  it("refreshes open task and case pages only when the push names them", () => {
    const { push, calls } = setup();
    push({ instances: ["c1"], tasks: ["t9"] });
    const predicate = calls.map(([f]) => f.predicate).find((p) => p)!;
    expect(predicate(query(["task", "t9"]))).toBe(true);
    expect(predicate(query(["task", "t5"], { instance: { id: "c1" } }))).toBe(true); // a task of the changed case
    expect(predicate(query(["task", "t5"], { instance: { id: "c7" } }))).toBe(false);
    expect(predicate(query(["instance", "c1"]))).toBe(true);
    expect(predicate(query(["instance", "c7"]))).toBe(false);
    expect(predicate(query(["kartable", "list"]))).toBe(false); // refreshed by the kartable key itself
  });

  it("a push naming everything refreshes every open page", () => {
    const { push, calls } = setup();
    push({ all: true });
    const predicate = calls.map(([f]) => f.predicate).find((p) => p)!;
    expect(predicate(query(["task", "any"]))).toBe(true);
    expect(predicate(query(["instance", "any"]))).toBe(true);
  });
});
