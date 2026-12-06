// Files people attach to a record (its «پیوست‌ها» tab) or to a comment: pasted screenshots named for people, sizes in
// Persian, which files show as pictures, how many go at once. Pure functions (files.test.ts); the server checks every
// file again (Modules/Forms/Services/RecordStore.Attachments.cs, BlobStore.Attachable).
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

/** At most this many files in one request and on one comment (RecordStore.MaxFilesPerAttach). */
export const MAX_FILES = 20;

const EXT: Record<string, string> = { "image/png": ".png", "image/jpeg": ".jpg", "image/gif": ".gif", "image/webp": ".webp", "image/bmp": ".bmp" };

/** A picture the browser made of what was copied — a screenshot, or a program's picture of the text it copied — which
 * browsers call «image.png» or leave unnamed; not a file someone copied. */
const clipboardPicture = (f: File) => f.type.startsWith("image/") && (!f.name || /^image\.[a-z0-9]+$/i.test(f.name));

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
    if (!clipboardPicture(f)) return f;
    const ext = EXT[f.type] ?? f.name.match(/\.[a-z0-9]+$/i)?.[0] ?? ".png";
    const name = `تصویر ${stamp}${list.length > 1 ? ` (${faNum(i + 1)})` : ""}${ext}`;
    return new File([f], name, { type: f.type, lastModified: f.lastModified });
  });
}

/** What a paste hands over (a DataTransfer): its files and its data by type. */
export interface PastedData {
  files?: ArrayLike<File> | null;
  getData?: (format: string) => string;
}

/**
 * The files a paste into a text box attaches ({@link pastedFiles}), its text left to the box. Excel (a picture of the
 * cells copied), Word and Outlook (of the text) hand the browser the text with a picture of it, which the browser calls
 * «image.png» like a screenshot: when the paste carries text, that picture is not attached and the text is pasted. A
 * screenshot, or a picture copied from a page, carries no text and is attached; files copied in the file manager keep
 * their names and are attached even with text (their names, as some systems copy them).
 */
export function filesPastedInText(data: PastedData | null | undefined, now: Date = new Date()): File[] {
  const files = Array.from(data?.files ?? []);
  let text = "";
  try {
    text = (typeof data?.getData === "function" ? data.getData("text/plain") : "") ?? "";
  } catch {
    // a browser that does not say: read as a paste without text
  }
  return pastedFiles(text.trim() ? files.filter((f) => !clipboardPicture(f)) : files, now);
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
