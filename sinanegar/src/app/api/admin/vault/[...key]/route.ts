import { isAdmin } from "@/lib/admin-auth";
import { sameOrigin } from "@/lib/request";
import { mimeOf, storage, validKey } from "@/lib/storage";
import { vaultKind, vaultLimit } from "@/lib/vault";

/**
 * Where the panel's browser PUTs the bytes of a digital part while no outside vault is configured (the «local»
 * driver): the file is kept in the site's own storage. Only the signed-in manager, only from the panel itself,
 * only a fresh `p/<uuid>/<name>` key that `startPartUpload` has just handed out, and never more than the driver's
 * ceiling. With Supabase Storage or an S3 bucket the browser uploads straight to the store and this door is shut.
 */
export async function PUT(req: Request, ctx: { params: Promise<{ key: string[] }> }) {
  const no = (status: number, error: string) => Response.json({ ok: false, error }, { status, headers: { "cache-control": "no-store" } });
  if (!(await isAdmin())) return no(401, "unauthorized");
  if (!(await sameOrigin(req))) return no(403, "forbidden");
  if (vaultKind() !== "local") return no(404, "not_local");
  const key = (await ctx.params).key.join("/");
  if (!validKey(key) || !key.startsWith("p/")) return no(400, "bad_key");
  const limit = vaultLimit();
  if (Number(req.headers.get("content-length") || 0) > limit) return no(413, "too_large");
  const bytes = Buffer.from(await req.arrayBuffer());
  if (!bytes.length) return no(400, "empty");
  if (bytes.length > limit) return no(413, "too_large");
  if (await storage.get(key)) return no(409, "exists");
  await storage.put(key, bytes, mimeOf(key));
  return Response.json({ ok: true }, { headers: { "cache-control": "no-store" } });
}
