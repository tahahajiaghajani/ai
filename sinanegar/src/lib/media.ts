import "server-only";
import { db } from "@/lib/db";
import { extOf, mimeOf, storage } from "@/lib/storage";
import type { FileRef, Pic } from "@/lib/types";

export type Media = {
  id: string;
  kind: "image" | "file" | "private";
  mime: string;
  name: string;
  w: number;
  h: number;
  widths: number[];
  blur: string | null;
  size: number;
};

export const UPLOAD_WIDTHS = [640, 1280] as const;
export const MAX_IMAGE_BYTES = 900_000;
export const MAX_FILE_BYTES = 4_000_000;
const BLUR = /^data:image\/(webp|jpeg);base64,[A-Za-z0-9+/=]{0,1600}$/;

const imgExt = (mime: string) => (mime === "image/jpeg" ? "jpg" : "webp");

export function picOf(m: Media): Pic | null {
  if (m.kind !== "image" || !m.widths.length) return null;
  const ext = imgExt(m.mime);
  const widths = [...m.widths].sort((a, b) => a - b);
  const url = (w: number) => `/media/i/${m.id}/${w}.${ext}`;
  return { id: m.id, src: url(widths[widths.length - 1]), srcset: widths.map((w) => `${url(w)} ${w}w`).join(", "), w: m.w, h: m.h, blur: m.blur };
}

export function fileOf(m: Media): FileRef | null {
  if (m.kind !== "file") return null;
  return { id: m.id, url: `/media/f/${m.id}/${m.name}`, name: m.name, size: m.size };
}

function row(r: Record<string, unknown>): Media {
  return {
    id: String(r.id),
    kind: r.kind as Media["kind"],
    mime: String(r.mime),
    name: String(r.name),
    w: Number(r.w),
    h: Number(r.h),
    widths: ((r.widths as number[] | null) || []).map(Number),
    blur: (r.blur as string | null) || null,
    size: Number(r.size),
  };
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
export const isUuid = (v: unknown): v is string => typeof v === "string" && UUID.test(v);

export async function mediaByIds(ids: (string | null | undefined)[]): Promise<Map<string, Media>> {
  const list = [...new Set(ids.filter(isUuid))];
  const out = new Map<string, Media>();
  if (!list.length) return out;
  const d = await db();
  const rows = await d.query("select * from sinanegar_media where id = any($1::uuid[])", [list]);
  for (const r of rows) out.set(String(r.id), row(r));
  return out;
}

/** what kind of picture these bytes are, by their first bytes (never by the name the browser sent) */
export function sniffImage(b: Buffer): "image/webp" | "image/jpeg" | null {
  if (b.length > 12 && b.toString("latin1", 0, 4) === "RIFF" && b.toString("latin1", 8, 12) === "WEBP") return "image/webp";
  if (b.length > 3 && b[0] === 0xff && b[1] === 0xd8 && b[2] === 0xff) return "image/jpeg";
  return null;
}

export async function saveImage(input: { name: string; w: number; h: number; blur: string; variants: { width: number; bytes: Buffer }[] }): Promise<Media> {
  const variants = input.variants.filter((v) => Number.isInteger(v.width) && v.width >= 16 && v.width <= 2400);
  if (!variants.length) throw new Error("no_image");
  const mime = sniffImage(variants[0].bytes);
  if (!mime) throw new Error("bad_image");
  for (const v of variants) {
    if (v.bytes.length > MAX_IMAGE_BYTES) throw new Error("too_large");
    if (sniffImage(v.bytes) !== mime) throw new Error("bad_image");
  }
  const w = Math.min(Math.max(Math.round(input.w) || 0, 1), 20000);
  const h = Math.min(Math.max(Math.round(input.h) || 0, 1), 20000);
  const d = await db();
  const rows = await d.query(
    `insert into sinanegar_media (kind, mime, name, w, h, widths, blur, size) values ('image', $1, $2, $3, $4, $5::int[], $6, $7) returning *`,
    [mime, input.name.slice(0, 120), w, h, variants.map((v) => v.width), BLUR.test(input.blur) ? input.blur : null, variants.reduce((s, v) => s + v.bytes.length, 0)],
  );
  const m = row(rows[0]);
  try {
    for (const v of variants) await storage.put(`i/${m.id}/${v.width}.${imgExt(mime)}`, v.bytes, mime);
  } catch (e) {
    await removeMedia([m.id]);
    throw e;
  }
  return m;
}

const PUBLIC_FILES = new Set(["pdf", "mp3", "epub", "zip"]);
const PRIVATE_FILES = new Set(["pdf", "doc", "docx", "odt", "rtf", "txt", "zip", "jpg", "png"]);

/** a safe ASCII file name that keeps the extension */
export function safeName(name: string, fallback = "file"): string {
  const ext = extOf(name);
  const base = name
    .replace(/\.[A-Za-z0-9]{1,5}$/, "")
    .normalize("NFKD")
    .replace(/[^A-Za-z0-9_-]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 60);
  return `${base || fallback}${ext ? `.${ext}` : ""}`;
}

export function fileAllowed(kind: "file" | "private", name: string, bytes: Buffer): boolean {
  const ext = extOf(name);
  if (!(kind === "file" ? PUBLIC_FILES : PRIVATE_FILES).has(ext)) return false;
  if (bytes.length === 0 || bytes.length > MAX_FILE_BYTES) return false;
  // a PDF must be a PDF (it is the one type the site shows in the browser)
  if (ext === "pdf" && bytes.toString("latin1", 0, 5) !== "%PDF-") return false;
  return true;
}

export async function saveFile(kind: "file" | "private", name: string, bytes: Buffer): Promise<Media> {
  if (!fileAllowed(kind, name, bytes)) throw new Error("bad_file");
  const safe = safeName(name);
  const mime = mimeOf(safe);
  const d = await db();
  const rows = await d.query(`insert into sinanegar_media (kind, mime, name, size) values ($1, $2, $3, $4) returning *`, [kind, mime, safe, bytes.length]);
  const m = row(rows[0]);
  try {
    await storage.put(`${kind === "file" ? "f" : "p"}/${m.id}/${safe}`, bytes, mime);
  } catch (e) {
    await removeMedia([m.id]);
    throw e;
  }
  return m;
}

export async function removeMedia(ids: (string | null | undefined)[]): Promise<void> {
  const list = [...new Set(ids.filter(isUuid))];
  if (!list.length) return;
  const d = await db();
  const rows = await d.query<{ id: string; kind: string }>("delete from sinanegar_media where id = any($1::uuid[]) returning id, kind", [list]);
  for (const r of rows) {
    try {
      await storage.removeAll(r.kind === "image" ? "i" : r.kind === "file" ? "f" : "p", String(r.id));
    } catch {}
  }
}
