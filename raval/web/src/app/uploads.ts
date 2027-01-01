// Request bodies larger than the web edition's host takes (Vercel refuses one over 4.5 MB before the server sees it): the
// body goes in parts first (PUT /api/uploads/{id}/{n}), then the request itself without one, naming the parts; the server
// puts them together (WebUploads). On a server of one's own every body goes whole.
import { isWeb } from "./edition";

/** What still goes whole, and the size of a part (the server takes at most 4.4 MB in one). */
export const WHOLE = 4_000_000;
const AT_ONCE = 2;
/** Waits before a part that failed is sent again. */
const AGAIN = [1000, 3000];

/** Whether this body must go in parts. */
export function mustSplit(body: unknown): body is FormData | string {
  if (!isWeb()) return false;
  // the text's length in bytes: at most three per UTF-16 unit, so only a long one is measured
  if (typeof body === "string") return body.length * 3 > WHOLE && new Blob([body]).size > WHOLE;
  if (!(body instanceof FormData)) return false;
  let size = 0;
  body.forEach((v) => { size += 300 + (typeof v === "string" ? v.length * 3 : v.size); });
  return size > WHOLE;
}

/** The uploads in parts go one after another, each with its own request at the end: of several files dropped at once, all
 *  would otherwise wait half-sent on the server, which keeps a limited size for one person. */
let line: Promise<unknown> = Promise.resolve();
export function inLine<T>(upload: () => Promise<T>): Promise<T> {
  const turn = line.then(upload);
  line = turn.catch(() => undefined);
  return turn;
}

/**
 * Sends a body in parts, two at a time, through `put`; returns the headers the request itself then carries instead of it.
 * A part that failed on the way is sent again, one that was refused ends the upload with the refusal.
 */
export async function sendParts(
  body: FormData | string,
  put: (path: string, part: Blob) => Promise<unknown>,
  { signal, onProgress }: { signal?: AbortSignal; onProgress?: (sent: number) => void } = {},
): Promise<Record<string, string>> {
  // the browser writes the multipart form; its type is read from the header, where the boundary keeps its letter case
  const form = new Response(body, typeof body === "string" ? { headers: { "Content-Type": "application/json" } } : undefined);
  const type = form.headers.get("Content-Type") ?? "application/octet-stream";
  const whole = await form.blob();
  const count = Math.ceil(whole.size / WHOLE);
  const id = uuid();
  let next = 0;
  let sent = 0;
  let failed = false;
  const send = async () => {
    while (next < count && !failed) {
      const n = next++;
      const part = whole.slice(n * WHOLE, (n + 1) * WHOLE);
      try {
        await again(() => put(`/uploads/${id}/${n}`, part), signal);
      } catch (e) {
        failed = true;
        throw e;
      }
      sent += part.size;
      onProgress?.(sent / whole.size);
    }
  };
  await Promise.all(Array.from({ length: Math.min(AT_ONCE, count) }, send));
  return { "X-Raval-Upload": `${id}/${count}`, "X-Raval-Upload-Type": type };
}

async function again(step: () => Promise<unknown>, signal?: AbortSignal): Promise<void> {
  for (let tried = 0; ; tried++) {
    try {
      await step();
      return;
    } catch (e: any) {
      // an answer that says no is the answer; no answer, a busy or a starting server may say yes in a moment
      const passing = e?.status === 0 || e?.status === 429 || e?.status >= 500;
      if (signal?.aborted || !passing || tried >= AGAIN.length) throw e;
      await new Promise((done) => setTimeout(done, AGAIN[tried]));
    }
  }
}

/** A random id; crypto.randomUUID exists on https pages only, which the web edition's always are (a local try-out's are not). */
function uuid(): string {
  if (typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const hex = Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}
