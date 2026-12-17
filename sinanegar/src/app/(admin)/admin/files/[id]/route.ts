import { assertAdmin } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { isUuid, mediaByIds } from "@/lib/media";
import { storage } from "@/lib/storage";

/**
 * The attachment of a collaboration request, for the manager alone. Only a PRIVATE media row is answered (a
 * public picture or file has its own address under /media), always as a download and never as a page: whatever
 * a visitor sent is not opened inside the panel's origin.
 */
const PRIVATE = { "cache-control": "private, no-store", "x-robots-tag": "noindex", "x-content-type-options": "nosniff" };
const refuse = (status: number) => new Response(null, { status, headers: PRIVATE });

export async function GET(_: Request, ctx: { params: Promise<{ id: string }> }) {
  try {
    await assertAdmin();
  } catch {
    return refuse(401);
  }
  const { id } = await ctx.params;
  if (!hasDb() || !isUuid(id)) return refuse(404);
  try {
    const m = (await mediaByIds([id])).get(id);
    if (!m || m.kind !== "private") return refuse(404);
    const stored = await storage.get(`p/${m.id}/${m.name}`);
    if (!stored) return refuse(404);
    return new Response(new Uint8Array(stored.bytes), {
      headers: {
        ...PRIVATE,
        "content-type": m.mime || "application/octet-stream",
        "content-length": String(stored.bytes.length),
        "content-disposition": `attachment; filename="${m.name.replace(/[^A-Za-z0-9._-]/g, "_") || "file"}"`,
        "content-security-policy": "sandbox",
      },
    });
  } catch {
    return refuse(503);
  }
}
