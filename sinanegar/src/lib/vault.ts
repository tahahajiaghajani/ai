import "server-only";
import { createHash, createHmac } from "node:crypto";
import { env } from "@/lib/env";
import { sliceStream, type ByteRange } from "@/lib/http-range";
import { storage, validKey } from "@/lib/storage";

/**
 * The vault keeps the large private files of digital works — chapters of an audio book, a PDF, an EPUB. Three
 * drivers behind one small interface, so the pages and the panel never know which one is in use:
 * - `supabase`: a private Supabase Storage bucket (SUPABASE_URL + SUPABASE_SERVICE_ROLE_KEY);
 * - `s3`: any S3-compatible bucket (S3_ENDPOINT, S3_BUCKET, S3_ACCESS_KEY_ID, S3_SECRET_ACCESS_KEY) — the object
 *   stores of Iranian hosts speak this protocol, and so do MinIO and AWS;
 * - `local`: the site's own storage (database or disk) — nothing to configure, small files only.
 * A file goes up from the manager's browser straight to the store with a short-lived signed address (a server
 * function cannot carry large bodies), and comes down only through the site itself (/api/part/…), after the
 * member's right to it has been checked: the store's address never reaches a visitor.
 * Keys look like `p/<uuid>/<name>` in every driver.
 */
export type VaultKind = "supabase" | "s3" | "local";

const MB = 1024 * 1024;

function hasS3(): boolean {
  const c = env.s3;
  return !!(c.endpoint && c.bucket && c.accessKey && c.secretKey);
}

function hasSupabase(): boolean {
  return !!(env.supabaseUrl && env.supabaseKey);
}

export function vaultKind(): VaultKind {
  const want = env.vault;
  if (want === "local") return "local";
  if (want === "s3" && hasS3()) return "s3";
  if (want === "supabase" && hasSupabase()) return "supabase";
  if (hasS3()) return "s3";
  if (hasSupabase()) return "supabase";
  return "local";
}

/** the largest file the current driver takes, in bytes */
export function vaultLimit(): number {
  const kind = vaultKind();
  // through the site itself: a Vercel function takes 4.5 MB at most; a disk of one's own takes more
  if (kind === "local") return env.storage === "fs" ? (env.vaultMaxMb || 64) * MB : 4_000_000;
  // the free Supabase plan stops at 50 MB a file
  return (env.vaultMaxMb || (kind === "supabase" ? 50 : 500)) * MB;
}

// ───────── S3 (Signature Version 4, query-string form) ─────────

export type S3Config = { endpoint: string; region: string; bucket: string; accessKey: string; secretKey: string; pathStyle: boolean };

const enc = (s: string) => encodeURIComponent(s).replace(/[!'()*]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`);
const hmac = (key: Buffer | string, data: string) => createHmac("sha256", key).update(data).digest();

/** A pre-signed address for one object: whoever holds it may do `method` on it until it expires. Pure. */
export function presignS3(c: S3Config, method: "GET" | "PUT" | "DELETE", key: string, expires: number, now: Date): string {
  const u = new URL(c.endpoint);
  const host = c.pathStyle ? u.host : `${c.bucket}.${u.host}`;
  const base = u.pathname.replace(/\/+$/, "");
  const path = `${base}${c.pathStyle ? `/${enc(c.bucket)}` : ""}/${key.split("/").map(enc).join("/")}`;
  const stamp = now.toISOString().replace(/[-:]|\.\d{3}/g, "");
  const day = stamp.slice(0, 8);
  const scope = `${day}/${c.region}/s3/aws4_request`;
  const query = [
    ["X-Amz-Algorithm", "AWS4-HMAC-SHA256"],
    ["X-Amz-Credential", `${c.accessKey}/${scope}`],
    ["X-Amz-Date", stamp],
    ["X-Amz-Expires", String(expires)],
    ["X-Amz-SignedHeaders", "host"],
  ]
    .map(([k, v]) => `${enc(k)}=${enc(v)}`)
    .join("&");
  const canonical = [method, path, query, `host:${host}`, "", "host", "UNSIGNED-PAYLOAD"].join("\n");
  const toSign = ["AWS4-HMAC-SHA256", stamp, scope, createHash("sha256").update(canonical).digest("hex")].join("\n");
  const signingKey = hmac(hmac(hmac(hmac(`AWS4${c.secretKey}`, day), c.region), "s3"), "aws4_request");
  const signature = createHmac("sha256", signingKey).update(toSign).digest("hex");
  return `${u.protocol}//${host}${path}?${query}&X-Amz-Signature=${signature}`;
}

// ───────── Supabase Storage (its own REST interface, with the service key — never sent to a browser) ─────────
// The requests are the ones the official client (@supabase/storage-js) makes; tests/vault-supabase.test.ts pins them.

function supabase() {
  const key = env.supabaseKey;
  return { base: `${env.supabaseUrl}/storage/v1`, bucket: env.vaultBucket, headers: { authorization: `Bearer ${key}`, apikey: key } };
}

let bucketChecked = "";

/** the bucket is made on first use, private; one that somebody made public is closed again */
async function ensureBucket(): Promise<void> {
  const { base, bucket, headers } = supabase();
  const id = `${base}/${bucket}`;
  if (bucketChecked === id) return;
  const json = { ...headers, "content-type": "application/json" };
  const got = await fetch(`${base}/bucket/${bucket}`, { headers, cache: "no-store", signal: AbortSignal.timeout(15000) });
  if (got.ok) {
    const info = (await got.json().catch(() => null)) as { public?: boolean } | null;
    if (info?.public) {
      await fetch(`${base}/bucket/${bucket}`, { method: "PUT", headers: json, body: JSON.stringify({ id: bucket, name: bucket, public: false }), cache: "no-store", signal: AbortSignal.timeout(15000) }).catch(() => undefined);
    }
  } else {
    await got.body?.cancel().catch(() => undefined);
    const made = await fetch(`${base}/bucket`, { method: "POST", headers: json, body: JSON.stringify({ id: bucket, name: bucket, public: false }), cache: "no-store", signal: AbortSignal.timeout(15000) });
    await made.body?.cancel().catch(() => undefined);
    // 409: another request made it a moment ago
    if (!made.ok && made.status !== 409) throw new Error(`vault_bucket_${made.status}`);
  }
  bucketChecked = id;
}

// ───────── the interface ─────────

export type Upload = { url: string; headers: Record<string, string> };
export type Piece = { body: ReadableStream<Uint8Array> | Buffer; /** total size when the store reported it, else 0 */ size: number };

function check(key: string) {
  if (!validKey(key) || !key.startsWith("p/")) throw new Error("bad_key");
}

async function remote(key: string, range: ByteRange | null, signal?: AbortSignal): Promise<Response> {
  const kind = vaultKind();
  const wanted: Record<string, string> = range ? { range: `bytes=${range.start}-${range.end}` } : {};
  // the limit covers the wait for the store's answer, not the (long) body that follows
  const timeout = new AbortController();
  const timer = setTimeout(() => timeout.abort(), 20000);
  try {
    if (kind === "s3") return await fetch(presignS3(env.s3, "GET", key, 600, new Date()), { headers: wanted, cache: "no-store", signal: signal ? AbortSignal.any([timeout.signal, signal]) : timeout.signal });
    const { base, bucket, headers } = supabase();
    return await fetch(`${base}/object/${bucket}/${key}`, { headers: { ...headers, ...wanted }, cache: "no-store", signal: signal ? AbortSignal.any([timeout.signal, signal]) : timeout.signal });
  } finally {
    clearTimeout(timer);
  }
}

export const vault = {
  /** where the manager's browser PUTs the bytes of a new file (after the panel has checked name and size) */
  async upload(key: string): Promise<Upload> {
    check(key);
    const kind = vaultKind();
    if (kind === "local") return { url: `/api/admin/vault/${key}`, headers: {} };
    if (kind === "s3") return { url: presignS3(env.s3, "PUT", key, 3600, new Date()), headers: {} };
    await ensureBucket();
    const { base, bucket, headers } = supabase();
    const res = await fetch(`${base}/object/upload/sign/${bucket}/${key}`, { method: "POST", headers: { ...headers, "content-type": "application/json" }, body: "{}", cache: "no-store", signal: AbortSignal.timeout(15000) });
    const data = (await res.json().catch(() => null)) as { url?: string } | null;
    if (!res.ok || !data?.url) throw new Error(`vault_sign_${res.status}`);
    return { url: `${base}${data.url}`, headers: {} };
  },

  /**
   * The whole object (range = null) or exactly the bytes [start, end] of it; null when it is not there.
   * A store that ignores the Range header still gives the right bytes (the stream is cut here).
   */
  async read(key: string, range: ByteRange | null, signal?: AbortSignal): Promise<Piece | null> {
    check(key);
    if (vaultKind() === "local") {
      const got = await storage.get(key);
      if (!got) return null;
      return { body: range ? got.bytes.subarray(range.start, range.end + 1) : got.bytes, size: got.bytes.length };
    }
    const res = await remote(key, range, signal);
    if (res.status === 400 || res.status === 404) {
      await res.body?.cancel().catch(() => undefined);
      return null;
    }
    if (!res.body || (res.status !== 200 && res.status !== 206)) {
      await res.body?.cancel().catch(() => undefined);
      throw new Error(`vault_read_${res.status}`);
    }
    if (res.status === 206) {
      const m = /^\s*bytes\s+(\d+)-(\d+)\/(\d+)\s*$/i.exec(res.headers.get("content-range") || "");
      if (range && m && (Number(m[1]) !== range.start || Number(m[2]) > range.end)) {
        await res.body.cancel().catch(() => undefined);
        throw new Error("vault_range");
      }
      return { body: res.body, size: m ? Number(m[3]) : 0 };
    }
    const size = Number(res.headers.get("content-length") || 0) || 0;
    return { body: range ? sliceStream(res.body, range.start, range.end) : res.body, size };
  },

  /** the real size and the first bytes of a stored object — what an upload is checked by */
  async head(key: string, bytes = 64): Promise<{ size: number; first: Buffer } | null> {
    const piece = await vault.read(key, { start: 0, end: bytes - 1 });
    if (!piece) return null;
    if (Buffer.isBuffer(piece.body)) return { size: piece.size, first: piece.body };
    const reader = piece.body.getReader();
    const chunks: Uint8Array[] = [];
    let n = 0;
    while (n < bytes) {
      const { done, value } = await reader.read();
      if (done) break;
      chunks.push(value);
      n += value.byteLength;
    }
    await reader.cancel().catch(() => undefined);
    return { size: piece.size, first: Buffer.concat(chunks).subarray(0, bytes) };
  },

  async remove(key: string): Promise<void> {
    if (!validKey(key) || !key.startsWith("p/")) return;
    const kind = vaultKind();
    if (kind === "local") return storage.removeAll("p", key.split("/")[1]);
    if (kind === "s3") {
      const res = await fetch(presignS3(env.s3, "DELETE", key, 120, new Date()), { method: "DELETE", cache: "no-store", signal: AbortSignal.timeout(15000) });
      await res.body?.cancel().catch(() => undefined);
      return;
    }
    const { base, bucket, headers } = supabase();
    const res = await fetch(`${base}/object/${bucket}`, { method: "DELETE", headers: { ...headers, "content-type": "application/json" }, body: JSON.stringify({ prefixes: [key] }), cache: "no-store", signal: AbortSignal.timeout(15000) });
    await res.body?.cancel().catch(() => undefined);
  },
};

/** for the panel's «وضعیت سامانه» page: which driver is in use and whether it answers */
export async function vaultHealth(): Promise<{ kind: VaultKind; limit: number; ok: boolean; detail: string }> {
  const kind = vaultKind();
  const limit = vaultLimit();
  if (kind === "local") return { kind, limit, ok: true, detail: env.storage === "fs" ? "روی دیسک همین میزبان" : "درون پایگاه‌داده (تنها پرونده‌های کوچک)" };
  try {
    if (kind === "supabase") await ensureBucket();
    else {
      const res = await fetch(presignS3(env.s3, "GET", "p/00000000-0000-4000-8000-000000000000/ping", 60, new Date()), { headers: { range: "bytes=0-0" }, cache: "no-store", signal: AbortSignal.timeout(15000) });
      await res.body?.cancel().catch(() => undefined);
      // «not found» proves the bucket and the keys are right; 403 means they are not
      if (res.status !== 404 && !res.ok && res.status !== 416) return { kind, limit, ok: false, detail: `مخزن پاسخ ${res.status} داد؛ نشانی، نام مخزن و کلیدها را بازبینی کنید.` };
    }
    return { kind, limit, ok: true, detail: kind === "supabase" ? `Supabase Storage · ${env.vaultBucket}` : `S3 · ${env.s3.bucket}` };
  } catch (e) {
    return { kind, limit, ok: false, detail: e instanceof Error ? e.message : "unreachable" };
  }
}
