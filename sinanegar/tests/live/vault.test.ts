import { randomBytes, randomUUID } from "node:crypto";
import { describe, expect, it } from "vitest";

/**
 * A live check of the vault of digital works against a real store. Skipped unless LIVE=1:
 *
 *   LIVE=1 VAULT=s3 S3_ENDPOINT=… S3_BUCKET=… S3_ACCESS_KEY_ID=… S3_SECRET_ACCESS_KEY=… npx vitest run tests/live
 *   LIVE=1 VAULT=supabase SUPABASE_URL=… SUPABASE_SERVICE_ROLE_KEY=… npx vitest run tests/live
 *
 * It does what the panel and the site do: asks for an upload address, PUTs a file to it as a browser would,
 * checks the stored size and first bytes, reads the file back whole and in a range, and removes it.
 */
const live = process.env.LIVE === "1";

async function drain(body: ReadableStream<Uint8Array> | Buffer): Promise<Buffer> {
  if (Buffer.isBuffer(body)) return body;
  const chunks: Uint8Array[] = [];
  const reader = body.getReader();
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    chunks.push(value);
  }
  return Buffer.concat(chunks);
}

describe.skipIf(!live)("the vault against a real store", () => {
  it("uploads, checks, reads back whole and in a range, and removes", async () => {
    const { vault, vaultHealth, vaultKind } = await import("@/lib/vault");
    const kind = vaultKind();
    expect(kind, "configure S3_* or SUPABASE_* (the local driver needs no live check)").not.toBe("local");

    const health = await vaultHealth();
    expect(health.ok, health.detail).toBe(true);

    const key = `p/${randomUUID()}/live-check.mp3`;
    // an MP3 by its first bytes, then noise: 300 KB, so a range in the middle means something
    const bytes = Buffer.concat([Buffer.from("ID3\u0004\u0000\u0000\u0000\u0000\u0000\u0000", "latin1"), randomBytes(300_000)]);

    expect(await vault.read(key, null), "a key nobody wrote reads as missing").toBeNull();

    const ticket = await vault.upload(key);
    const put = await fetch(ticket.url, { method: "PUT", headers: { ...ticket.headers, "content-type": "audio/mpeg" }, body: new Uint8Array(bytes) });
    expect(put.ok, `PUT answered ${put.status}`).toBe(true);

    try {
      const head = await vault.head(key);
      expect(head).not.toBeNull();
      expect(head!.size).toBe(bytes.length);
      expect(head!.first.subarray(0, 3).toString("latin1")).toBe("ID3");

      const whole = await vault.read(key, null);
      expect(Buffer.compare(await drain(whole!.body), bytes)).toBe(0);

      const piece = await vault.read(key, { start: 100_000, end: 164_999 });
      const got = await drain(piece!.body);
      expect(got.length).toBe(65_000);
      expect(Buffer.compare(got, bytes.subarray(100_000, 165_000))).toBe(0);
    } finally {
      await vault.remove(key);
    }
    expect(await vault.read(key, null), "the file is gone after remove").toBeNull();
  });

  it("an address signed for one file does not open another", async () => {
    const { vault, vaultKind } = await import("@/lib/vault");
    if (vaultKind() !== "s3") return;
    const a = `p/${randomUUID()}/a.mp3`;
    const b = `p/${randomUUID()}/b.mp3`;
    const ticket = await vault.upload(a);
    // the signature covers the path: on a real store, swapping the key is refused
    const res = await fetch(ticket.url.replace(a, b), { method: "PUT", body: new Uint8Array([1, 2, 3]) });
    await res.body?.cancel();
    await vault.remove(a);
    await vault.remove(b);
    // SIGNATURES=off: a local stand-in that does not verify Signature Version 4 (s3rver) accepts anything
    if (process.env.SIGNATURES !== "off") expect(res.status).toBe(403);
  });
});
