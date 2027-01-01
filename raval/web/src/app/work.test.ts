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
