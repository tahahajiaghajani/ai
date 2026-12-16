import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

/**
 * The Supabase Storage driver of the vault, request by request. The shapes below were read from the official
 * client (@supabase/storage-js 2.120.1: createBucket, updateBucket, createSignedUploadUrl, download, remove);
 * no real project is called here — a stand-in answers, and what the driver asked is compared with them.
 */
const BASE = "https://sample-project.supabase.co/storage/v1";
const KEY = "p/11111111-2222-4333-8444-555555555555/chapter-1.mp3";
const SERVICE = "service-role-key-for-tests";

type Call = { method: string; url: string; headers: Record<string, string>; body: string };
type Answer = { status?: number; json?: unknown; bytes?: Uint8Array; headers?: Record<string, string> };

function stand(answer: (c: Call) => Answer): Call[] {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", async (url: string, init: RequestInit = {}) => {
    const call: Call = { method: init.method || "GET", url: String(url), headers: Object.fromEntries(new Headers(init.headers)), body: typeof init.body === "string" ? init.body : "" };
    calls.push(call);
    const a = answer(call);
    return new Response(a.bytes ? Buffer.from(a.bytes) : JSON.stringify(a.json ?? {}), { status: a.status ?? 200, headers: a.headers });
  });
  return calls;
}

async function fresh() {
  vi.resetModules();
  return await import("@/lib/vault");
}

async function drain(body: ReadableStream<Uint8Array> | Buffer): Promise<string> {
  return Buffer.isBuffer(body) ? body.toString() : Buffer.from(await new Response(body).arrayBuffer()).toString();
}

const KEEP = ["VAULT", "VAULT_BUCKET", "VAULT_MAX_MB", "SUPABASE_URL", "SUPABASE_SERVICE_ROLE_KEY", "S3_ENDPOINT", "S3_BUCKET", "S3_ACCESS_KEY_ID", "S3_SECRET_ACCESS_KEY"];
let before: Record<string, string | undefined> = {};

beforeEach(() => {
  before = Object.fromEntries(KEEP.map((k) => [k, process.env[k]]));
  for (const k of KEEP) delete process.env[k];
  process.env.SUPABASE_URL = "https://sample-project.supabase.co/";
  process.env.SUPABASE_SERVICE_ROLE_KEY = SERVICE;
});

afterEach(() => {
  vi.unstubAllGlobals();
  for (const k of KEEP) {
    if (before[k] === undefined) delete process.env[k];
    else process.env[k] = before[k];
  }
});

describe("the vault on Supabase Storage", () => {
  it("is chosen when the two keys are there, and gives way to an S3 store or to VAULT=local", async () => {
    const v = await fresh();
    expect(v.vaultKind()).toBe("supabase");
    expect(v.vaultLimit()).toBe(50 * 1024 * 1024);
    process.env.VAULT_MAX_MB = "20";
    expect(v.vaultLimit()).toBe(20 * 1024 * 1024);
    process.env.VAULT = "local";
    expect(v.vaultKind()).toBe("local");
    process.env.VAULT = "";
    Object.assign(process.env, { S3_ENDPOINT: "https://s3.example.ir", S3_BUCKET: "b", S3_ACCESS_KEY_ID: "a", S3_SECRET_ACCESS_KEY: "s" });
    expect(v.vaultKind()).toBe("s3");
    process.env.VAULT = "supabase";
    expect(v.vaultKind()).toBe("supabase");
  });

  it("makes its private bucket once and hands the browser a signed address without the service key", async () => {
    const v = await fresh();
    const calls = stand((c) => {
      if (c.method === "GET" && c.url === `${BASE}/bucket/sinanegar-vault`) return { status: 400, json: { statusCode: "404", error: "Bucket not found" } };
      if (c.method === "POST" && c.url === `${BASE}/bucket`) return { json: { name: "sinanegar-vault" } };
      if (c.method === "POST" && c.url === `${BASE}/object/upload/sign/sinanegar-vault/${KEY}`) return { json: { url: `/object/upload/sign/sinanegar-vault/${KEY}?token=signed-upload-token` } };
      return { status: 500 };
    });

    const ticket = await v.vault.upload(KEY);
    expect(ticket).toEqual({ url: `${BASE}/object/upload/sign/sinanegar-vault/${KEY}?token=signed-upload-token`, headers: {} });
    expect(JSON.stringify(ticket)).not.toContain(SERVICE);

    expect(calls.map((c) => `${c.method} ${c.url.slice(BASE.length)}`)).toEqual(["GET /bucket/sinanegar-vault", "POST /bucket", `POST /object/upload/sign/sinanegar-vault/${KEY}`]);
    expect(JSON.parse(calls[1].body)).toEqual({ id: "sinanegar-vault", name: "sinanegar-vault", public: false });
    expect(calls[2].body).toBe("{}");
    for (const c of calls) expect(c.headers).toMatchObject({ authorization: `Bearer ${SERVICE}`, apikey: SERVICE });

    // the bucket is not asked about again
    await v.vault.upload(KEY);
    expect(calls).toHaveLength(4);
    expect(calls[3].url).toContain("/object/upload/sign/");
  });

  it("closes a bucket that somebody made public, and says so when the store refuses", async () => {
    let v = await fresh();
    let calls = stand((c) => {
      if (c.method === "GET" && c.url.endsWith("/bucket/sinanegar-vault")) return { json: { id: "sinanegar-vault", public: true } };
      if (c.method === "PUT") return { json: { message: "Successfully updated" } };
      return { json: { url: `/object/upload/sign/sinanegar-vault/${KEY}?token=t` } };
    });
    await v.vault.upload(KEY);
    expect(calls[1]).toMatchObject({ method: "PUT", url: `${BASE}/bucket/sinanegar-vault` });
    expect(JSON.parse(calls[1].body)).toEqual({ id: "sinanegar-vault", name: "sinanegar-vault", public: false });

    v = await fresh();
    calls = stand((c) => (c.url.includes("/bucket") ? { status: 403, json: { error: "Unauthorized" } } : { status: 500 }));
    await expect(v.vault.upload(KEY)).rejects.toThrow("vault_bucket_403");
    expect(await v.vaultHealth()).toMatchObject({ kind: "supabase", ok: false });
    await expect(v.vault.upload("i/11111111-2222-4333-8444-555555555555/640.webp")).rejects.toThrow("bad_key");
    await expect(v.vault.upload("p/../secret")).rejects.toThrow("bad_key");
  });

  it("reads a whole object or a byte range with the service key, and knows a missing one", async () => {
    const v = await fresh();
    const text = new TextEncoder().encode("0123456789");
    const calls = stand((c): Answer => {
      if (c.url.endsWith("/missing.mp3")) return { status: 400, json: { statusCode: "404", error: "not_found", message: "Object not found" } };
      if (c.headers.range === "bytes=2-5") return { status: 206, bytes: text.subarray(2, 6), headers: { "content-range": "bytes 2-5/10" } };
      if (c.headers.range === "bytes=0-3") return { status: 200, bytes: text }; // a store that ignores the range
      return { status: 200, bytes: text, headers: { "content-length": "10" } };
    });

    const whole = await v.vault.read(KEY, null);
    expect(calls[0]).toMatchObject({ method: "GET", url: `${BASE}/object/sinanegar-vault/${KEY}` });
    expect(calls[0].headers).toMatchObject({ authorization: `Bearer ${SERVICE}`, apikey: SERVICE });
    expect(calls[0].headers.range).toBeUndefined();
    expect(await drain(whole!.body)).toBe("0123456789");
    expect(whole!.size).toBe(10);

    const part = await v.vault.read(KEY, { start: 2, end: 5 });
    expect(await drain(part!.body)).toBe("2345");
    expect(part!.size).toBe(10);
    const cut = await v.vault.read(KEY, { start: 0, end: 3 });
    expect(await drain(cut!.body)).toBe("0123");

    expect(await v.vault.read("p/11111111-2222-4333-8444-555555555555/missing.mp3", null)).toBeNull();
    expect(await v.vault.head("p/11111111-2222-4333-8444-555555555555/missing.mp3")).toBeNull();
  });

  it("refuses a range the store answered wrongly, and removes an object by its key", async () => {
    const v = await fresh();
    const calls = stand((c) => {
      if (c.method === "DELETE") return { json: [] };
      return { status: 206, bytes: new TextEncoder().encode("wxyz"), headers: { "content-range": "bytes 4-7/10" } };
    });
    await expect(v.vault.read(KEY, { start: 0, end: 3 })).rejects.toThrow("vault_range");

    await v.vault.remove(KEY);
    const del = calls.at(-1)!;
    expect(del).toMatchObject({ method: "DELETE", url: `${BASE}/object/sinanegar-vault` });
    expect(JSON.parse(del.body)).toEqual({ prefixes: [KEY] });
    expect(del.headers).toMatchObject({ authorization: `Bearer ${SERVICE}`, apikey: SERVICE });

    const n = calls.length;
    await v.vault.remove("f/11111111-2222-4333-8444-555555555555/x.pdf"); // not a vault key: nothing is asked
    expect(calls).toHaveLength(n);
  });
});
