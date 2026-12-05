// Files people attach to a record (its «پیوست‌ها» tab) or to a comment: pasted screenshots named for people, sizes in
// Persian, which files show as pictures, how many go at once. Pure functions (files.test.ts); the server checks every
// file again (Modules/Forms/Services/RecordStore.Attachments.cs, BlobStore.Attachable).
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

/** At most this many files in one request and on one comment (RecordStore.MaxFilesPerAttach). */
export const MAX_FILES = 20;

const EXT: Record<string, string> = { "image/png": ".png", "image/jpeg": ".jpg", "image/gif": ".gif", "image/webp": ".webp", "image/bmp": ".bmp" };

/**
 * The files of a paste: a screenshot — which browsers call «image.png», or leave unnamed — is named for the moment it
 * was pasted, «تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳.png» (numbered when several come at once); files copied in the file manager keep
 * their names. A paste of text alone has none.
 */
export function pastedFiles(files: ArrayLike<File> | null | undefined, now: Date = new Date()): File[] {
  const list = Array.from(files ?? []);
  // a file name holds no «/» or «:» (the server keeps what follows the last «/» and replaces «:»)
  const stamp = formatJalali(now, true).replace(/\//g, "-").replace(/:/g, "-");
  return list.map((f, i) => {
    if (!f.type.startsWith("image/") || (f.name && !/^image\.[a-z0-9]+$/i.test(f.name))) return f;
    const ext = EXT[f.type] ?? f.name.match(/\.[a-z0-9]+$/i)?.[0] ?? ".png";
    const name = `تصویر ${stamp}${list.length > 1 ? ` (${faNum(i + 1)})` : ""}${ext}`;
    return new File([f], name, { type: f.type, lastModified: f.lastModified });
  });
}

/** «۵۱۲ بایت», «۱۲ کیلوبایت», «۱٫۴ مگابایت». */
export function fileSize(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) return "";
  if (bytes < 1024) return `${faNum(bytes)} بایت`;
  if (bytes < 1024 * 1024) return `${faNum(Math.ceil(bytes / 1024))} کیلوبایت`;
  return `${faNum(Math.round((bytes / 1024 / 1024) * 10) / 10)} مگابایت`;
}

/** A picture the browser shows (the server serves these types inline, BlobStore.Serving): a thumbnail beside a comment. */
export const isPicture = (contentType: string | null | undefined) => /^image\/(png|jpeg|gif|webp|bmp)$/i.test(contentType ?? "");

/** Adding `adding` files to the `chosen` ones goes over {@link MAX_FILES}: the message saying so (else undefined). */
export const tooMany = (chosen: number, adding: number) =>
  chosen + adding > MAX_FILES ? `در هر بار حداکثر ${faNum(MAX_FILES)} فایل پیوست می‌شود.` : undefined;
