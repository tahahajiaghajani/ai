import { assertAdmin } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { MAX_FILE_BYTES, MAX_IMAGE_BYTES, UPLOAD_WIDTHS, fileAllowed, fileOf, picOf, saveFile, saveImage, sniffImage } from "@/lib/media";
import { sameOrigin } from "@/lib/request";

/**
 * Where the panel's pictures and public files arrive (multipart). Only the signed-in manager, only from the
 * panel itself.
 *  - kind=image: the browser has already drawn the picture at the widths the site serves and encoded each as
 *    WebP (or JPEG): fields `name`, `w`, `h`, `blur` and one file `v` per width, the width being its file name.
 *    Answers { ok, id, pic }.
 *  - kind=file: one `file` (a PDF, EPUB, MP3 or ZIP of at most four megabytes). Answers { ok, id, file }.
 * Everything is checked again here by its first bytes and its size (lib/media.ts) — never by the name alone.
 */
const HEADERS = { "cache-control": "no-store" };
const no = (status: number, error: string) => Response.json({ ok: false, error }, { status, headers: HEADERS });

const MB = (bytes: number) => (bytes / 1_000_000).toLocaleString("fa-IR", { maximumFractionDigits: 1 });
const TOO_BIG_IMAGE = `حجم تصویر پس از فشرده‌سازی از ${MB(MAX_IMAGE_BYTES)} مگابایت بیشتر است. تصویر کوچک‌تری برگزینید.`;
const TOO_BIG_FILE = `حجم پرونده از ${MB(MAX_FILE_BYTES)} مگابایت بیشتر است.`;
const NOT_IMAGE = "این پرونده تصویر نیست یا آسیب دیده است. تصویری از نوع JPEG، PNG یا WebP برگزینید.";
// the largest honest request: one file of the ceiling, or every width of one picture, plus the form around it
const CEILING = Math.max(MAX_FILE_BYTES, UPLOAD_WIDTHS.length * MAX_IMAGE_BYTES) + 200_000;

export async function POST(req: Request) {
  try {
    await assertAdmin();
  } catch {
    return no(401, "نشست مدیریت پایان یافته است. دوباره وارد شوید.");
  }
  if (!(await sameOrigin(req))) return no(403, "این درخواست از خود پنل نیامده است.");
  if (!hasDb()) return no(503, "پایگاه‌داده پیکربندی نشده است؛ پرونده‌ای ذخیره نمی‌شود.");
  if (Number(req.headers.get("content-length") || 0) > CEILING) return no(413, TOO_BIG_FILE);

  let form: FormData;
  try {
    form = await req.formData();
  } catch {
    return no(400, "پرونده درست نرسید. دوباره بفرستید.");
  }
  const text = (k: string) => {
    const v = form.get(k);
    return typeof v === "string" ? v : "";
  };

  try {
    if (text("kind") === "file") {
      const file = form.get("file");
      if (!(file instanceof File) || file.size === 0) return no(400, "پرونده‌ای نرسید.");
      if (file.size > MAX_FILE_BYTES) return no(413, TOO_BIG_FILE);
      const bytes = Buffer.from(await file.arrayBuffer());
      if (!fileAllowed("file", file.name, bytes)) return no(415, "این پرونده پذیرفته نیست. تنها PDF، EPUB، MP3 یا ZIP سالم بفرستید.");
      const m = await saveFile("file", file.name, bytes);
      return Response.json({ ok: true, id: m.id, file: fileOf(m) }, { headers: HEADERS });
    }

    const files = form.getAll("v").filter((v): v is File => v instanceof File);
    if (!files.length || files.length > UPLOAD_WIDTHS.length) return no(400, "تصویری نرسید.");
    const variants: { width: number; bytes: Buffer }[] = [];
    for (const f of files) {
      if (f.size > MAX_IMAGE_BYTES) return no(413, TOO_BIG_IMAGE);
      const width = Number(f.name);
      const bytes = Buffer.from(await f.arrayBuffer());
      if (!Number.isInteger(width) || width < 16 || width > UPLOAD_WIDTHS[UPLOAD_WIDTHS.length - 1] || variants.some((v) => v.width === width)) return no(400, "اندازۀ تصویر پذیرفته نیست.");
      if (!sniffImage(bytes)) return no(415, NOT_IMAGE);
      variants.push({ width, bytes });
    }
    const m = await saveImage({ name: text("name") || "image", w: Number(text("w")), h: Number(text("h")), blur: text("blur"), variants });
    return Response.json({ ok: true, id: m.id, pic: picOf(m) }, { headers: HEADERS });
  } catch (e) {
    const code = e instanceof Error ? e.message : "";
    if (code === "bad_image" || code === "no_image") return no(415, NOT_IMAGE);
    if (code === "too_large") return no(413, TOO_BIG_IMAGE);
    if (code === "bad_file") return no(415, "این پرونده پذیرفته نیست.");
    console.error("[sinanegar] upload:", code || e);
    return no(500, "ذخیرۀ پرونده انجام نشد. چند لحظۀ دیگر دوباره بیازمایید.");
  }
}
