import { dropUpload, finishUpload, startUpload } from "@/app/actions/admin-parts";
import { partKindOf } from "@/lib/part-types";

/**
 * Sending one file of a part from the manager's browser (client only): the length of an audio file is read here,
 * the server hands out a ticket, the bytes go straight to the ticket's address with PUT — the site's own door
 * with the local store, a signed address of Supabase Storage or of an S3 bucket otherwise — and the server then
 * reads the stored file back before it becomes a part.
 */

/** the length of an audio file in whole seconds, read from its header; 0 when the browser cannot tell */
export function audioSeconds(file: File): Promise<number> {
  return new Promise((resolve) => {
    let url = "";
    let timer = 0;
    const done = (n: number) => {
      window.clearTimeout(timer);
      if (url) URL.revokeObjectURL(url);
      resolve(Number.isFinite(n) && n > 0 ? Math.round(n) : 0);
    };
    try {
      const a = new Audio();
      a.preload = "metadata";
      a.addEventListener("loadedmetadata", () => done(a.duration), { once: true });
      a.addEventListener("error", () => done(0), { once: true });
      timer = window.setTimeout(() => done(0), 8000);
      url = URL.createObjectURL(file);
      a.src = url;
    } catch {
      done(0);
    }
  });
}

/** why a file cannot be sent at all, or "" (the server checks again, and reads the first bytes as well) */
export function refusal(file: File, limit: number, kind?: "audio" | "file"): string {
  const k = partKindOf(file.name);
  if (!k) return "تنها MP3، M4A، M4B، OGG، PDF و EPUB پذیرفته می‌شود.";
  if (kind && k !== kind) return kind === "audio" ? "این بخش شنیدنی است؛ پرونده‌ای صوتی برگزینید." : "این بخش پرونده است؛ PDF یا EPUB برگزینید.";
  if (!file.size) return "این پرونده خالی است.";
  if (file.size > limit) return "بزرگ‌تر از گنجایش مخزن است؛ پیوند مستقیم آن را بنویسید یا مخزن بزرگ‌تری وصل کنید.";
  return "";
}

function put(url: string, headers: Record<string, string>, file: File, onProgress: (p: number) => void, signal: AbortSignal): Promise<"ok" | "stopped" | number> {
  return new Promise((resolve) => {
    const xhr = new XMLHttpRequest();
    const stop = () => xhr.abort();
    const end = (v: "ok" | "stopped" | number) => {
      signal.removeEventListener("abort", stop);
      resolve(v);
    };
    xhr.open("PUT", url);
    for (const [k, v] of Object.entries(headers)) xhr.setRequestHeader(k, v);
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable) onProgress(e.loaded / e.total);
    };
    xhr.onload = () => end(xhr.status >= 200 && xhr.status < 300 ? "ok" : xhr.status);
    xhr.onerror = () => end(0);
    xhr.onabort = () => end("stopped");
    signal.addEventListener("abort", stop);
    xhr.send(file);
  });
}

export type Sent = { ok: true; id: string; seconds: number; message?: string } | { ok: false; error: string; stopped?: boolean };

/** One file becomes a new part of `itemId` — or, with `partId`, the new file of that part. */
export async function sendPart(file: File, to: { itemId: string; partId?: string; title_fa?: string; title_en?: string; sample?: boolean }, onProgress: (p: number) => void, signal: AbortSignal): Promise<Sent> {
  const stopped: Sent = { ok: false, error: "بارگذاری متوقف شد.", stopped: true };
  try {
    const seconds = partKindOf(file.name) === "audio" ? await audioSeconds(file) : 0;
    if (signal.aborted) return stopped;
    const ticket = await startUpload({ itemId: to.itemId, name: file.name, size: file.size });
    if (!ticket.ok) return ticket;
    if (signal.aborted) return stopped;
    const headers = { ...ticket.headers };
    if (!Object.keys(headers).some((k) => k.toLowerCase() === "content-type")) headers["content-type"] = ticket.mime;
    const sent = await put(ticket.url, headers, file, onProgress, signal);
    if (sent !== "ok") {
      // whatever reached the store under this key is of no use
      void dropUpload(ticket.key);
      if (sent === "stopped") return stopped;
      return { ok: false, error: sent === 413 ? "مخزن این پرونده را نپذیرفت: بزرگ‌تر از گنجایش آن است." : sent === 0 ? "پرونده به مخزن نرسید. اتصال اینترنت را بررسی کنید و دوباره بیازمایید." : sent === 401 || sent === 403 ? "مخزن این بارگذاری را نپذیرفت؛ دوباره وارد شوید یا تنظیم‌های مخزن را بازبینی کنید." : `مخزن پاسخ ${sent} داد؛ دوباره بیازمایید.` };
    }
    onProgress(1);
    const res = await finishUpload({ itemId: to.itemId, key: ticket.key, partId: to.partId, title_fa: to.title_fa, title_en: to.title_en, seconds, sample: to.sample });
    return res.ok ? { ok: true, id: res.id, seconds, message: res.message } : res;
  } catch {
    return { ok: false, error: "انجام نشد. اتصال اینترنت را بررسی کنید و دوباره بیازمایید." };
  }
}
