// @vitest-environment node
// (Node's own FormData, Blob and Response, which belong together as a browser's do; jsdom has no Response of its own)
import { afterEach, describe, expect, it, vi } from "vitest";
import { setEdition } from "./edition";
import { mustSplit, sendParts, WHOLE } from "./uploads";
import { api } from "./api";

const form = (bytes: number) => {
  const f = new FormData();
  f.append("file", new File([new Uint8Array(bytes)], "سند.pdf", { type: "application/pdf" }));
  f.append("title", "سند");
  return f;
};

describe("large uploads (web edition)", () => {
  afterEach(() => {
    setEdition("server");
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("go in parts only there, and only past what its host takes whole", () => {
    expect(mustSplit(form(WHOLE * 3))).toBe(false);
    setEdition("web");
    expect(mustSplit(form(WHOLE * 3))).toBe(true);
    expect(mustSplit(form(WHOLE - 2000))).toBe(false);
    // a text is measured in bytes: a Persian letter is two
    expect(mustSplit("س".repeat(WHOLE / 2 + 1))).toBe(true);
    expect(mustSplit("a".repeat(WHOLE / 2 + 1))).toBe(false);
    expect(mustSplit(new Blob([new Uint8Array(WHOLE * 2)]))).toBe(false); // already a part
  });

  it("send every byte once, in order, with the form's own type", async () => {
    setEdition("web");
    const body = new Uint8Array(WHOLE * 2 + 1234).map((_, i) => (i * 7) % 251);
    const f = new FormData();
    f.append("file", new File([body], "a.bin"));
    const parts = new Map<string, Blob>();
    const progress: number[] = [];
    const headers = await sendParts(f, async (path, part) => void parts.set(path, part), { onProgress: (p) => progress.push(p) });
    const [id, count] = headers["X-Raval-Upload"].split("/");
    expect(id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    expect([count, [...parts.keys()].sort()]).toEqual(["3", [0, 1, 2].map((n) => `/uploads/${id}/${n}`)]);
    for (const p of parts.values()) expect(p.size).toBeLessThanOrEqual(WHOLE);
    expect(progress.at(-1)).toBe(1);
    const whole = new Blob([0, 1, 2].map((n) => parts.get(`/uploads/${id}/${n}`)!));
    const back = await new Response(whole, { headers: { "Content-Type": headers["X-Raval-Upload-Type"] } }).formData();
    const file = back.get("file") as File;
    expect(file.name).toBe("a.bin");
    expect(Buffer.compare(Buffer.from(await file.arrayBuffer()), Buffer.from(body))).toBe(0);
  });

  it("send a part that failed on the way again, and stop at a refusal", async () => {
    vi.useFakeTimers();
    setEdition("web");
    let tried = 0;
    const flaky = sendParts("x".repeat(WHOLE + 1), async (path) => {
      if (path.endsWith("/1") && ++tried < 3) throw Object.assign(new Error("قطع"), { status: tried === 1 ? 0 : 503 });
    });
    await vi.runAllTimersAsync();
    expect((await flaky)["X-Raval-Upload-Type"]).toBe("application/json");
    expect(tried).toBe(3);

    let sent = 0;
    const refused = sendParts("x".repeat(WHOLE * 6), async () => {
      sent++;
      throw Object.assign(new Error("حجم فایل زیاد است."), { status: 400 });
    });
    await expect(refused).rejects.toThrow("حجم فایل زیاد است.");
    expect(sent).toBeLessThanOrEqual(2);
  });

  it("are followed by the request itself, without a body, naming the parts", async () => {
    setEdition("web");
    const calls: { url: string; method?: string; headers: Record<string, string>; body: any }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init: any) => {
      calls.push({ url, method: init.method, headers: init.headers, body: init.body });
      return { ok: true, status: 200, headers: new Headers(), json: async () => ({ id: "d1" }), text: async () => '{"id":"d1"}' };
    }));
    const file = new File([new Uint8Array(WHOLE + 10)], "سند.pdf", { type: "application/pdf" });
    expect(await api.upload([file])).toEqual({ id: "d1" });
    const last = calls.at(-1)!;
    expect(calls.slice(0, -1).map((c) => [c.method, c.url.replace(/[0-9a-f-]{36}/, "ID")]).sort()).toEqual([["PUT", "/api/uploads/ID/0"], ["PUT", "/api/uploads/ID/1"]]);
    expect([last.method, last.url, last.body ?? null]).toEqual(["POST", "/api/files", null]);
    expect(last.headers["X-Raval-Upload"]).toMatch(/\/2$/);
    expect(last.headers["X-Raval-Upload-Type"]).toMatch(/^multipart\/form-data; ?boundary=/);

    // several at once: each with its parts and its own request before the next one begins
    calls.length = 0;
    await Promise.all([api.upload([file]), api.upload([file])]);
    const ids = calls.map((c) => c.headers["X-Raval-Upload"]?.split("/")[0] ?? c.url.split("/").at(-2));
    expect([new Set(ids).size, ids]).toEqual([2, [ids[0], ids[0], ids[0], ids[3], ids[3], ids[3]]]);
    expect(calls.map((c) => c.method)).toEqual(["PUT", "PUT", "POST", "PUT", "PUT", "POST"]);

    // on a server of one's own: whole, in one request
    calls.length = 0;
    setEdition("server");
    await api.upload([file]);
    expect([calls.length, calls[0].body instanceof FormData]).toEqual([1, true]);
  });
});
