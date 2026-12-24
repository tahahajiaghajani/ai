import "server-only";
import { promises as fs } from "node:fs";
import path from "node:path";
import { db } from "@/lib/db";
import { env } from "@/lib/env";

/**
 * Where uploaded bytes live. Two drivers behind one small interface:
 * - `db` (default): a bytea column in the same Postgres — nothing else to configure, moves with a plain dump;
 * - `fs`: files under MEDIA_DIR, for a self-hosted copy with a disk.
 * The site always serves them from its own origin (/media/…), so pages never point at a storage vendor.
 * Keys: `i/<media id>/<width>.<ext>` pictures · `f/<media id>/<name>` public files · `p/<id>/<name>` private
 * files: attachments of requests (only the panel reads them) and, while no vault is configured, the small files
 * of digital works (src/lib/vault.ts).
 */
export type Stored = { bytes: Buffer; mime: string };

const KEY = /^[ifp]\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\/[A-Za-z0-9][A-Za-z0-9._-]{0,90}$/;

const MIME: Record<string, string> = {
  webp: "image/webp",
  jpg: "image/jpeg",
  png: "image/png",
  pdf: "application/pdf",
  doc: "application/msword",
  docx: "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
  odt: "application/vnd.oasis.opendocument.text",
  rtf: "application/rtf",
  txt: "text/plain; charset=utf-8",
  zip: "application/zip",
  mp3: "audio/mpeg",
  m4a: "audio/mp4",
  m4b: "audio/mp4",
  ogg: "audio/ogg",
  epub: "application/epub+zip",
};

export function extOf(name: string): string {
  const m = /\.([A-Za-z0-9]{1,5})$/.exec(name);
  return m ? m[1].toLowerCase() : "";
}

export function mimeOf(name: string): string {
  return MIME[extOf(name)] || "application/octet-stream";
}

export function validKey(key: string): boolean {
  return KEY.test(key) && !key.includes("..");
}

function file(key: string): string {
  const root = path.resolve(env.mediaDir);
  const p = path.resolve(root, key);
  if (!validKey(key) || !p.startsWith(root + path.sep)) throw new Error("bad_key");
  return p;
}

export const storage = {
  async put(key: string, bytes: Buffer, mime: string): Promise<void> {
    if (!validKey(key)) throw new Error("bad_key");
    if (env.storage === "fs") {
      const p = file(key);
      await fs.mkdir(path.dirname(p), { recursive: true });
      await fs.writeFile(p, bytes);
      return;
    }
    const d = await db();
    await d.query(
      `insert into sinanegar_blobs (key, mime, bytes, size) values ($1, $2, $3, $4)
       on conflict (key) do update set mime = excluded.mime, bytes = excluded.bytes, size = excluded.size`,
      [key, mime, bytes, bytes.length],
    );
  },

  async get(key: string): Promise<Stored | null> {
    if (!validKey(key)) return null;
    if (env.storage === "fs") {
      try {
        return { bytes: await fs.readFile(file(key)), mime: mimeOf(key) };
      } catch {
        return null;
      }
    }
    const d = await db();
    const rows = await d.query<{ mime: string; bytes: Uint8Array }>("select mime, bytes from sinanegar_blobs where key = $1", [key]);
    return rows[0] ? { bytes: Buffer.from(rows[0].bytes), mime: rows[0].mime } : null;
  },

  /** everything stored for one media row */
  async removeAll(kind: "i" | "f" | "p", id: string): Promise<void> {
    if (!/^[0-9a-f-]{36}$/.test(id)) return;
    if (env.storage === "fs") {
      const root = path.resolve(env.mediaDir);
      await fs.rm(path.resolve(root, kind, id), { recursive: true, force: true });
      return;
    }
    const d = await db();
    await d.query("delete from sinanegar_blobs where key like $1", [`${kind}/${id}/%`]);
  },
};
