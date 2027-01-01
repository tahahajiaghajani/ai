import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryObserver } from "@tanstack/react-query";
import { setEdition } from "./edition";
import { AppQueryClient } from "./queryClient";

/** How often a page that asks every `every` ms reads, over a minute. */
async function reads(every: number | ((q: any) => number | false)) {
  vi.useFakeTimers();
  const qc = new AppQueryClient();
  let n = 0;
  const stop = new QueryObserver(qc, { queryKey: ["x"], queryFn: async () => ++n, refetchInterval: every, refetchIntervalInBackground: true }).subscribe(() => {});
  await vi.advanceTimersByTimeAsync(60_500);
  stop();
  qc.clear();
  vi.useRealTimers();
  return n;
}

describe("the app's query client", () => {
  afterEach(() => {
    setEdition("server");
    vi.useRealTimers();
  });

  it("keeps the pages' own pace on a server of one's own", async () => {
    expect(await reads(5000)).toBe(13);
    expect(await reads(() => 1000)).toBe(61);
  });

  it("slows a page that rereads at a fixed pace down in the web edition, and the progress of work under way less", async () => {
    setEdition("web");
    expect(await reads(5000)).toBe(5);
    expect(await reads(30_000)).toBe(3);
    expect(await reads(() => 1000)).toBe(21);
    expect(await reads(() => false)).toBe(1);
  });

  it("waits for a server that is starting, and takes a refusal as the answer", async () => {
    vi.useFakeTimers();
    const qc = new AppQueryClient();
    const answers = [{ status: 503, code: "starting" }, { status: 503, code: "migrating" }, { status: 503, code: "migrating" }, { status: 503, code: "starting" }, null];
    let n = 0;
    const ready = qc.fetchQuery({ queryKey: ["a"], retry: qc.getDefaultOptions().queries!.retry, queryFn: async () => { const e = answers[n++]; if (e) throw e; return "خوش آمدید"; } });
    await vi.advanceTimersByTimeAsync(13_000);
    expect([await ready, n]).toEqual(["خوش آمدید", 5]);

    let asked = 0;
    const refused = qc.fetchQuery({ queryKey: ["b"], retry: qc.getDefaultOptions().queries!.retry, queryFn: async () => { asked++; throw { status: 403 }; } }).catch((e) => e);
    await vi.advanceTimersByTimeAsync(10_000);
    expect([await refused, asked]).toEqual([{ status: 403 }, 1]);
  });
});
