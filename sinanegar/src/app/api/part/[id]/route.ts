import { hasAccess } from "@/lib/access";
import { isAdmin } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { contentRange, parseRange, resolveRange } from "@/lib/http-range";
import { currentMember } from "@/lib/members";
import { partFile } from "@/lib/parts";
import { vault } from "@/lib/vault";

/**
 * One part of a digital work — a chapter to hear, a PDF or EPUB to open. The only door to these files: a sample
 * is open to anyone, everything else only to a signed-in member the work has been opened for (and to the
 * manager, to check an upload). The bytes come from the vault through the site itself, in pieces of at most
 * eight megabytes, so the store's address is never shown and a long audio book never rides on one request.
 * A part kept elsewhere behind a direct link is answered with a redirect.
 */
const WINDOW = 8 * 1024 * 1024;
const PRIVATE = { "cache-control": "private, no-store", "x-robots-tag": "noindex", "x-content-type-options": "nosniff" };

const refuse = (status: number) => new Response(null, { status, headers: PRIVATE });

export async function GET(req: Request, ctx: { params: Promise<{ id: string }> }) {
  if (!hasDb()) return refuse(404);
  const { id } = await ctx.params;
  let part;
  try {
    part = await partFile(id);
  } catch {
    return refuse(503);
  }
  if (!part || part.source === "text") return refuse(404);

  if (!part.sample) {
    const member = await currentMember();
    const allowed = (member && (await hasAccess(member.id, part.itemId))) || (await isAdmin());
    if (!allowed) return refuse(member ? 403 : 401);
  }

  if (part.source === "url") {
    if (!/^https:\/\//i.test(part.url)) return refuse(404);
    return new Response(null, { status: 302, headers: { ...PRIVATE, location: part.url, "referrer-policy": "no-referrer" } });
  }

  const download = new URL(req.url).searchParams.has("dl") || !/^(audio\/|application\/pdf$)/.test(part.mime);
  const base: Record<string, string> = {
    ...PRIVATE,
    "content-type": part.mime || "application/octet-stream",
    "accept-ranges": "bytes",
    "content-disposition": `${download ? "attachment" : "inline"}; filename="${part.name.replace(/[^A-Za-z0-9._-]/g, "_") || "file"}"`,
  };
  const spec = part.size > 0 ? parseRange(req.headers.get("range")) : null;
  const range = spec ? resolveRange(spec, part.size, WINDOW) : null;
  if (spec && !range) return new Response(null, { status: 416, headers: { ...base, "content-range": `bytes */${part.size}` } });

  let piece;
  try {
    piece = await vault.read(part.key, range, req.signal);
  } catch {
    return refuse(502);
  }
  if (!piece) return refuse(404);
  const body = Buffer.isBuffer(piece.body) ? new Uint8Array(piece.body) : piece.body;
  if (range) {
    return new Response(body, { status: 206, headers: { ...base, "content-range": contentRange(range, part.size), "content-length": String(range.end - range.start + 1) } });
  }
  return new Response(body, { status: 200, headers: { ...base, ...(part.size > 0 ? { "content-length": String(part.size) } : {}) } });
}
