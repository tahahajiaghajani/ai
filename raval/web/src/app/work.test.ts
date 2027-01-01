import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

/** The server's answers to POST /api/work/tick, one after another (the last one again and again). */
function server(...answers: (object | number)[]) {
  const asked: number[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    expect([url, init?.method, (init?.headers as any)["X-Raval-Request"]]).toEqual(["/api/work/tick", "POST", "1"]);
    const a = answers[Math.min(asked.length, answers.length - 1)];
    asked.push(Date.now());
    return typeof a === "number" ? { ok: false, status: a } : { ok: true, status: 200, json: async () => a };
  }));
  return asked;
}

async function load(edition: "web" | "server" = "web") {
  vi.resetModules();
  (await import("./edition")).setEdition(edition);
  return import("./work");
}

describe("passes over the queue (web edition)", () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: 0 });
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("are asked for by an answer that says its request queued work, and never on a server of one's own", async () => {
    const asked = server({ ran: 3, more: false, wait: null });
    const web = await load();
    web.noticeWork(null);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked).toHaveLength(0);
    web.noticeWork("1");
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked).toHaveLength(1);

    const own = await load("server");
    own.noticeWork("1");
    own.tick();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked).toHaveLength(1);
  });

  it("go on while there is more, wait as long as the server says, and end when nothing is due", async () => {
    const asked = server({ ran: 5, more: true, wait: 1 }, { ran: 2, more: false, wait: 20 }, { ran: 1, more: false, wait: null });
    (await load()).tick();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(asked).toEqual([0, 1000, 21_000]);
  });

  it("are asked for ever more seldom while none runs anything, and then no more", async () => {
    // work another process has in hand, or a lane an administrator paused
    const asked = server({ ran: 0, more: true, wait: 1 });
    (await load()).tick();
    await vi.advanceTimersByTimeAsync(600_000);
    expect(asked).toEqual([0, 2000, 7000, 17_000, 37_000, 67_000]);
  });

  it("do not wait when a request queues something meanwhile", async () => {
    const asked = server({ ran: 1, more: false, wait: 50 }, { ran: 1, more: false, wait: null });
    const { tick } = await load();
    tick();
    await vi.advanceTimersByTimeAsync(3000);
    tick();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(asked).toEqual([0, 3000]);
  });

  /** The server as it is with a long run in hand: the first pass answers when that run ends, the others as they are told. */
  function long(seconds: number, first: object, ...others: object[]) {
    const asked: number[] = [];
    let open = 0;
    const most = { open: 0 };
    vi.stubGlobal("fetch", vi.fn(async () => {
      const n = asked.push(Date.now());
      most.open = Math.max(most.open, ++open);
      if (n === 1 || others.length === 0) await new Promise((end) => setTimeout(end, seconds * 1000));
      open--;
      return { ok: true, status: 200, json: async () => (n === 1 || others.length === 0 ? first : others[Math.min(n - 2, others.length - 1)]) };
    }));
    return { asked, most };
  }

  it("are asked for beside one that waits for a long run, when a request queues something meanwhile", async () => {
    const taken = { ran: 0, more: true, wait: 5 };
    // the pass under way takes it up (it is told to come back), until it takes up nothing more and the next one is a pass of its own
    const { asked } = long(180, { ran: 2, more: false, wait: null }, taken, taken, { ran: 1, more: false, wait: null });
    const { tick, passing, onPass } = await load();
    const ends: [at: number, ran: number][] = [];
    onPass((ran) => void (ran !== null && ends.push([Date.now() / 1000, ran])));
    tick();
    await vi.advanceTimersByTimeAsync(5000);
    tick();
    await vi.advanceTimersByTimeAsync(155_000);
    expect(asked.map((t) => t / 1000)).toEqual([0, 6, 11, 16]);
    expect(passing()).toBe(true);
    await vi.advanceTimersByTimeAsync(120_000);
    // the end of the long one is heard too, and asks for nothing when nothing is left
    expect([asked.length, passing()]).toEqual([4, false]);
    expect(ends).toEqual([[6, 0], [11, 0], [16, 1], [180, 2]]);
  });

  it("go on after the long one, when it ends with more to do", async () => {
    const { asked } = long(60, { ran: 1, more: true, wait: 1 }, { ran: 1, more: false, wait: null });
    const { tick } = await load();
    tick();
    await vi.advanceTimersByTimeAsync(10_000);
    tick();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(asked.map((t) => t / 1000)).toEqual([0, 11, 61]);
  });

  it("are one for all that is queued within a moment, and right after one that ends sooner", async () => {
    const { asked } = long(0.3, { ran: 1, more: false, wait: null }, { ran: 1, more: false, wait: null });
    const { tick } = await load();
    for (let i = 0; i < 10; i++) {
      tick();
      await vi.advanceTimersByTimeAsync(25);
    }
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked).toEqual([0, 300]);
  });

  it("are never more than three at once, and none asked for is forgotten", async () => {
    const { asked, most } = long(100, { ran: 1, more: false, wait: null });
    const { tick } = await load();
    for (let i = 0; i < 20; i++) {
      tick();
      await vi.advanceTimersByTimeAsync(2000);
    }
    expect([asked.length, most.open]).toEqual([3, 3]);
    await vi.advanceTimersByTimeAsync(61_000);
    // the first has ended: what was queued since the third was sent is asked for
    expect(asked.map((t) => t / 1000)).toEqual([0, 3, 5, 100]);
    await vi.advanceTimersByTimeAsync(600_000);
    expect(asked).toHaveLength(4);
  });

  it("are asked for beside a long one when the news says that work waits", async () => {
    const { asked } = long(180, { ran: 1, more: false, wait: null }, { ran: 1, more: false, wait: null });
    const { tick, tickForWaiting } = await load();
    tick();
    await vi.advanceTimersByTimeAsync(40_000);
    tickForWaiting();
    await vi.advanceTimersByTimeAsync(300_000);
    expect(asked.map((t) => t / 1000)).toEqual([0, 41]);
  });

  it("end at once when the server does not take one", async () => {
    const asked = server(503);
    const { tick, passing } = await load();
    tick();
    await vi.advanceTimersByTimeAsync(600_000);
    expect([asked.length, passing()]).toEqual([1, false]);
  });

  it("tell who listens when one begins and ends", async () => {
    server({ ran: 1, more: false, wait: null });
    const { tick, passing, onPass } = await load();
    const seen: [number | null, boolean][] = [];
    const stop = onPass((ran) => seen.push([ran, passing()]));
    tick();
    await vi.advanceTimersByTimeAsync(1000);
    stop();
    tick();
    await vi.advanceTimersByTimeAsync(1000);
    expect(seen).toEqual([[null, true], [1, false]]);
  });

  it("are not hurried by news of work that waits", async () => {
    // every place of its lane is taken, for minutes
    const asked = server({ ran: 0, more: true, wait: 5 });
    const { tickForWaiting } = await load();
    for (let s = 0; s < 60; s++) {
      tickForWaiting();
      await vi.advanceTimersByTimeAsync(1000);
    }
    expect(asked).toEqual([0, 5000, 10_000, 20_000, 40_000]);
  });
});
