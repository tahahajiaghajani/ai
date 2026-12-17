import { hasDb } from "@/lib/db";
import { env } from "@/lib/env";
import { storage, validKey } from "@/lib/storage";

/**
 * Uploaded pictures and public files, from the site's own address: /media/i/<id>/<width>.webp and
 * /media/f/<id>/<name>. A stored file never changes (a new upload gets a new id), so it is cached for a year, by
 * browsers and by the host's CDN too (`s-maxage`: Vercel keeps a function's answer only with it), so a picture is
 * read from the database once, not once per visitor.
 * Private files (p/…) are never served here: attachments go through the panel, the parts of digital works
 * through /api/part.
 */
const YEAR = "public, max-age=31536000, s-maxage=31536000, immutable";

export async function GET(_req: Request, ctx: { params: Promise<{ path: string[] }> }) {
  const key = (await ctx.params).path.join("/");
  const missing = () => new Response("not found", { status: 404, headers: { "cache-control": "public, max-age=60" } });
  if (!validKey(key) || key.startsWith("p/")) return missing();
  if (!hasDb() && env.storage !== "fs") return missing();
  let got;
  try {
    got = await storage.get(key);
  } catch {
    return new Response("unavailable", { status: 503, headers: { "cache-control": "no-store", "retry-after": "30" } });
  }
  if (!got) return missing();
  const pdf = got.mime === "application/pdf";
  const file = key.startsWith("f/");
  return new Response(new Uint8Array(got.bytes), {
    headers: {
      "content-type": got.mime,
      "content-length": String(got.bytes.length),
      "cache-control": YEAR,
      "x-content-type-options": "nosniff",
      // a PDF opens in the browser; any other file is handed over as a download
      ...(file ? { "content-disposition": `${pdf ? "inline" : "attachment"}; filename="${key.split("/")[2]}"` } : {}),
    },
  });
}
