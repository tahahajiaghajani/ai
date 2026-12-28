// Kartable pushes are coalesced: a busy group queue must not make every open page refetch on every task event.
// Run: npx vitest run --dir src/modules/process
import { QueryClient, QueryObserver, type Query, type QueryCache } from "@tanstack/react-query";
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
    const qc = {
      invalidateQueries: vi.fn((...args: unknown[]) => { calls.push(args as Call); return Promise.resolve(); }),
      getQueryCache: () => ({ findAll: () => [] }) as unknown as QueryCache, // nothing is on its way
    };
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
    // a fetch already running is never cancelled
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

// A push says the server changed after it committed. A fetch that was already on its way may have read the server before
// that: it is not cancelled (under load every refresh would cancel the one before it), but a fetch that starts after the
// push must follow it. Real TanStack QueryClient (the app's options); the "server" answers with what it held when the
// request reached it, `latency` later.
describe("a kartable push while a fetch is on its way", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  const client = () => new QueryClient({ defaultOptions: { queries: { staleTime: 15_000, refetchOnWindowFocus: false, retry: false } } });

  /** The kartable list as useKartable() fetches it. */
  const kartable = (latency: number) => {
    const server = { tasks: ["t1"] };
    const reads: string[][] = [];
    let onTheWay = 0;
    let mostAtOnce = 0;
    const qc = client();
    const list = new QueryObserver(qc, {
      queryKey: ["kartable", "list", "inbox", {}],
      queryFn: async () => {
        const snapshot = [...server.tasks];
        reads.push(snapshot);
        mostAtOnce = Math.max(mostAtOnce, ++onTheWay);
        await new Promise((r) => setTimeout(r, latency));
        onTheWay--;
        return snapshot;
      },
      refetchInterval: 90_000, // as useKartable()
    });
    const stop = list.subscribe(() => {});
    const push = createKartableRefresh(qc, 3000, () => Date.now());
    return { server, reads, qc, list, stop, push, mostAtOnce: () => mostAtOnce };
  };

  it("the person's own refresh is running when a colleague's new task is pushed", async () => {
    const { server, reads, qc, list, stop, push } = kartable(400);
    await vi.advanceTimersByTimeAsync(500);
    expect(list.getCurrentResult().data).toEqual(["t1"]);
    // the person completes a task: the page refreshes the kartable (TaskPage/KartablePage invalidate ["kartable"])
    void qc.invalidateQueries({ queryKey: ["kartable"] });
    await vi.advanceTimersByTimeAsync(50); // that request has read the server
    server.tasks = ["t1", "t2"]; // a colleague assigns them a new task: committed, then pushed
    push({ instances: ["c2"], tasks: ["t2"] });
    await vi.advanceTimersByTimeAsync(2000);
    expect(list.getCurrentResult().data).toEqual(["t1", "t2"]);
    expect(reads).toEqual([["t1"], ["t1"], ["t1", "t2"]]); // the running request was not cancelled, one more followed it
    stop();
  });

  it("an open task page whose own refresh is running gets the push that names its task (it never polls)", async () => {
    const server = { task: { id: "t9", status: "open", assignee: "me", instance: { id: "c1" } } };
    const qc = client();
    const page = new QueryObserver(qc, {
      queryKey: ["task", "t9"], // TaskPage: no refetchInterval
      queryFn: async () => {
        const snapshot = { ...server.task };
        await new Promise((r) => setTimeout(r, 400));
        return snapshot;
      },
    });
    const stop = page.subscribe(() => {});
    const push = createKartableRefresh(qc, 3000, () => Date.now());
    await vi.advanceTimersByTimeAsync(500);
    void qc.invalidateQueries({ queryKey: ["task", "t9"] }); // the person saved a draft (TaskPage invalidates its task)
    await vi.advanceTimersByTimeAsync(50);
    server.task = { ...server.task, assignee: "colleague" }; // a manager reassigns it meanwhile
    push({ instances: ["c1"], tasks: ["t9"] });
    await vi.advanceTimersByTimeAsync(2000);
    expect((page.getCurrentResult().data as { assignee: string }).assignee).toBe("colleague");
    stop();
  });

  it("the last change of a burst is shown when the server takes longer than the window to answer", async () => {
    const { server, list, stop, push } = kartable(3500);
    await vi.advanceTimersByTimeAsync(4000);
    server.tasks = ["t1", "t2"];
    push({ tasks: ["t2"] }); // refreshes at once: a read that sees t2, answered 3.5 s later
    await vi.advanceTimersByTimeAsync(1000);
    server.tasks = ["t1", "t2", "t3"];
    push({ tasks: ["t3"] }); // within the window: the refresh at its end finds the first read still on its way
    await vi.advanceTimersByTimeAsync(10_000); // well before the 90 s poll
    expect(list.getCurrentResult().data).toEqual(["t1", "t2", "t3"]);
    stop();
  });

  it("a steady stream of pushes to a slow server shows each answer and never asks twice at once", async () => {
    const { server, reads, list, stop, push, mostAtOnce } = kartable(3500);
    await vi.advanceTimersByTimeAsync(4000);
    const shown = new Set<number>();
    for (let i = 2; i <= 41; i++) { // a busy group queue: a new task every half second for twenty seconds
      server.tasks = [...server.tasks, `t${i}`];
      push({ tasks: [`t${i}`] });
      await vi.advanceTimersByTimeAsync(500);
      shown.add((list.getCurrentResult().data as string[]).length);
    }
    await vi.advanceTimersByTimeAsync(10_000);
    expect(list.getCurrentResult().data).toEqual(server.tasks);
    expect(shown.size).toBeGreaterThanOrEqual(4); // answers kept arriving during the stream (none was cancelled)
    expect(mostAtOnce()).toBe(1);
    expect(reads.length).toBeLessThanOrEqual(10); // about one request per answer time, not one per push
    stop();
  });
});
