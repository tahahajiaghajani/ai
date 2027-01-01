import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

type Handlers = Map<string, Set<(data: any) => void>>;
const news = (last: number, ...events: [id: number, type: string, data?: any][]) => ({
  last, missed: false, work: false, events: events.map(([id, type, data]) => ({ id, type, data: data ?? null })),
});

/** The server: what it answers to GET /api/live and to a pass, and when it was asked with which `after`. */
function server(answer: (after: string | null, n: number) => object | number, passed: object = { ran: 1, more: false, wait: null }) {
  const asked: [at: number, after: string | null][] = [];
  const ticks: number[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string) => {
    if (url === "/api/work/tick") {
      ticks.push(Date.now());
      return { ok: true, status: 200, json: async () => passed };
    }
    const after = new URL(url, "http://raval.test").searchParams.get("after");
    expect(url.split("?")[0]).toBe("/api/live");
    asked.push([Date.now(), after]);
    const a = answer(after, asked.length);
    const body = typeof a === "number" ? { status: a, title: "نه" } : a;
    return { ok: typeof a !== "number", status: typeof a === "number" ? a : 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) };
  }));
  return { asked, ticks };
}

let hidden = false;
function show(now: boolean) {
  hidden = !now;
  document.dispatchEvent(new Event("visibilitychange"));
}

/** What each test's own copy of the module listens to on the page, taken away after it: an earlier copy would go on asking. */
const listening: [EventTarget, string, any, any][] = [];
for (const target of [document, window]) {
  const add = target.addEventListener.bind(target);
  target.addEventListener = (type: string, listener: any, options?: any) => {
    listening.push([target, type, listener, options]);
    add(type, listener, options);
  };
}

async function load() {
  vi.resetModules();
  (await import("./edition")).setEdition("web");
  return { ...(await import("./news")), ...(await import("./work")) };
}

describe("live news (web edition)", () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: 1_000_000 });
    hidden = false;
    Object.defineProperty(document, "hidden", { configurable: true, get: () => hidden });
  });
  afterEach(() => {
    for (const [target, ...args] of listening.splice(0)) target.removeEventListener(...args);
    vi.useRealTimers();
    vi.unstubAllGlobals();
    delete (document as any).hidden;
  });
  const at = (asked: [number, string | null][]) => asked.map(([t]) => (t - 1_000_000) / 1000);

  it("is asked for from where the last answer ended, each event told once to those who listen to its kind", async () => {
    const answers = [
      news(10),
      news(12, [11, "task.assigned", { taskId: "t1" }], [12, "job.progress"]),
      // the events of the last seconds come again, one of them late
      news(13, [11, "task.assigned", { taskId: "t1" }], [12, "job.progress"], [13, "task.assigned", { taskId: "t2" }]),
    ];
    const { asked } = server((_, n) => answers[Math.min(n, answers.length) - 1]);
    const { listenToNews } = await load();
    const heard: any[] = [];
    listenToNews(new Map([["task.assigned", new Set([(d: any) => heard.push(d.taskId)])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(41_000);
    expect(asked.map(([, after]) => after)).toEqual([null, "10", "12"]);
    expect(at(asked)).toEqual([0, 20, 40]);
    expect(heard).toEqual(["t1", "t2"]);
  });

  it("is asked for more seldom while nobody is at the page, and at once when someone is again", async () => {
    const { asked } = server(() => news(1));
    const { listenToNews } = await load();
    listenToNews(new Map([["x", new Set([() => {}])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(7 * 60_000);
    const before = at(asked);
    expect(before.slice(0, 3)).toEqual([0, 20, 40]);
    const [a, b] = before.slice(-2);
    expect(b - a).toBe(45);
    await vi.advanceTimersByTimeAsync(5000);
    const now = (Date.now() - 1_000_000) / 1000;
    window.dispatchEvent(new Event("pointerdown"));
    await vi.advanceTimersByTimeAsync(21_000);
    expect(at(asked).slice(before.length)).toEqual([now, now + 20]);
  });

  it("is not asked for in a tab out of sight; back after a long time, every page reads its own again", async () => {
    const { asked } = server(() => news(7));
    const { listenToNews } = await load();
    const heard: any[] = [];
    listenToNews(new Map([["a", new Set([(d: any) => heard.push(["a", d])])], ["b", new Set([(d: any) => heard.push(["b", d])])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(1000);
    show(false);
    await vi.advanceTimersByTimeAsync(10 * 60_000);
    expect(asked).toHaveLength(1);
    show(true);
    await vi.advanceTimersByTimeAsync(1000);
    expect([asked.length, asked[1][1], heard.length]).toEqual([2, "7", 0]);
    // longer than the server keeps news
    show(false);
    await vi.advanceTimersByTimeAsync(20 * 60_000);
    show(true);
    await vi.advanceTimersByTimeAsync(1000);
    expect(asked[2][1]).toBeNull();
    expect(heard).toEqual([["a", { all: true }], ["b", { all: true }]]);
  });

  it("that could not be sent whole tells every page to read its own again", async () => {
    server((_, n) => (n === 1 ? news(1) : { ...news(900, [5, "a"]), missed: true }));
    const { listenToNews } = await load();
    const heard: any[] = [];
    listenToNews(new Map([["a", new Set([(d: any) => heard.push(d)])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(20_500);
    expect(heard).toEqual([{ all: true }]);
  });

  it("is asked for often while a pass over the queue runs, and once it ended", async () => {
    const { asked } = server(() => news(1));
    const { listenToNews, tick } = await load();
    let end = () => {};
    const real = fetch;
    vi.stubGlobal("fetch", vi.fn((url: string, init: any) => (url === "/api/work/tick"
      ? new Promise((done) => { end = () => done({ ok: true, json: async () => ({ ran: 1, more: false, wait: null }) }); }) : real(url, init))));
    listenToNews(new Map([["a", new Set([() => {}])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(1000);
    tick();
    await vi.advanceTimersByTimeAsync(15_000);
    expect(at(asked)).toEqual([0, 3, 5, 7, 12]);
    end();
    await vi.advanceTimersByTimeAsync(20_500);
    expect(at(asked)).toEqual([0, 3, 5, 7, 12, 16, 36]);
  });

  it("asks for a pass over the queue when due work has waited", async () => {
    const { ticks } = server((_, n) => ({ ...news(1), work: n === 2 }));
    const { listenToNews } = await load();
    listenToNews(new Map([["a", new Set([() => {}])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(50_000);
    expect(ticks).toEqual([1_020_000]);
  });

  it("does not ask on and on while work waits for a lane whose places are all taken", async () => {
    const { asked, ticks } = server(() => ({ ...news(1), work: true }), { ran: 0, more: true, wait: 5 });
    const { listenToNews } = await load();
    listenToNews(new Map([["a", new Set([() => {}])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(at(asked)).toEqual([0, 20, 40, 60]);
    expect(at(ticks.map((t) => [t, null]))).toEqual([0, 5, 10, 20, 40]);
    // the tab's round of passes has ended by then: the news begins another, as slow
    await vi.advanceTimersByTimeAsync(240_000);
    expect(ticks.length).toBeLessThanOrEqual(25);
    expect(asked.length).toBeLessThanOrEqual(16);
  });

  it("is told once to a handler that only reads its page again, and each event to one that reads what happened", async () => {
    const many = Array.from({ length: 50 }, (_, i): [number, string, any] => [i + 2, "documents.changed", { documentId: `d${i}` }]);
    server((_, n) => (n === 1 ? news(1) : news(51, ...many)));
    const { listenToNews } = await load();
    let refreshed = 0;
    const read: string[] = [];
    listenToNews(new Map([["documents.changed", new Set([() => void refreshed++, (d: any) => void read.push(d.documentId)])]]) as Handlers);
    await vi.advanceTimersByTimeAsync(21_000);
    expect([refreshed, read.length, new Set(read).size]).toEqual([1, 50, 50]);
  });

  it("is asked for more seldom after a failure, and not at all once signed out, until a page subscribes", async () => {
    let status = 503;
    const { asked } = server(() => status);
    const { listenToNews } = await load();
    const handlers = new Map([["a", new Set([() => {}])]]) as Handlers;
    listenToNews(handlers);
    await vi.advanceTimersByTimeAsync(125_000);
    expect(at(asked)).toEqual([0, 20, 60, 120]);
    status = 401;
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked).toHaveLength(5);
    await vi.advanceTimersByTimeAsync(10 * 60_000);
    expect(asked).toHaveLength(5);
    listenToNews(handlers);
    await vi.advanceTimersByTimeAsync(1000);
    expect(asked).toHaveLength(6);
  });

  it("is not asked for when no page listens", async () => {
    const { asked } = server(() => news(1));
    const { listenToNews } = await load();
    const set = new Set([() => {}]);
    listenToNews(new Map([["a", set]]) as Handlers);
    await vi.advanceTimersByTimeAsync(1000);
    set.clear();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked.length).toBeLessThanOrEqual(2);
  });
});
