/**
 * HTTP byte ranges (RFC 9110 §14). Safari and iOS play an <audio> only when the server answers a Range request
 * with 206 Partial Content, and every browser seeks with them. Pure functions; only a single range is honoured
 * (several ranges or a malformed header are ignored and the whole file is sent, which the RFC allows).
 */
export type RangeSpec = { start: number; end?: number } | { suffix: number };
export type ByteRange = { start: number; /** inclusive */ end: number };

const digits = (s: string) => (/^\d{1,15}$/.test(s) ? Number(s) : NaN);

/** `bytes=500-999` → { start, end } · `bytes=500-` → { start } · `bytes=-500` → { suffix } */
export function parseRange(header: string | null | undefined): RangeSpec | null {
  if (!header) return null;
  const m = /^\s*bytes\s*=\s*([^,]*?)\s*$/i.exec(header);
  if (!m) return null;
  const [a, b, extra] = m[1].split("-");
  if (extra !== undefined || a === undefined || b === undefined) return null;
  const first = a.trim();
  const last = b.trim();
  if (!first) {
    const n = digits(last);
    return Number.isFinite(n) && n > 0 ? { suffix: n } : null;
  }
  const start = digits(first);
  if (!Number.isFinite(start)) return null;
  if (!last) return { start };
  const end = digits(last);
  if (!Number.isFinite(end) || end < start) return null;
  return { start, end };
}

/**
 * The bytes to send of a file of `size` bytes, or null when the range cannot be satisfied (→ 416). `window` caps
 * the answer: a server may send fewer bytes than were asked for, and the player simply asks for the next piece —
 * so one request never has to carry a whole audio book through a server function.
 */
export function resolveRange(spec: RangeSpec, size: number, window = Infinity): ByteRange | null {
  if (!(size > 0)) return null;
  let start: number;
  let end: number;
  if ("suffix" in spec) {
    start = Math.max(0, size - spec.suffix);
    end = size - 1;
  } else {
    if (spec.start >= size) return null;
    start = spec.start;
    end = Math.min(spec.end ?? size - 1, size - 1);
  }
  if (end - start + 1 > window) end = start + window - 1;
  return { start, end };
}

export function contentRange(r: ByteRange, size: number): string {
  return `bytes ${r.start}-${r.end}/${size}`;
}

/** cuts bytes [start, end] out of a stream that begins at byte 0 (for a store that ignored the Range header) */
export function sliceStream(body: ReadableStream<Uint8Array>, start: number, end: number): ReadableStream<Uint8Array> {
  const reader = body.getReader();
  let pos = 0;
  return new ReadableStream<Uint8Array>({
    async pull(ctl) {
      for (;;) {
        if (pos > end) {
          ctl.close();
          await reader.cancel().catch(() => undefined);
          return;
        }
        const { done, value } = await reader.read();
        if (done) {
          ctl.close();
          return;
        }
        const from = pos;
        pos += value.byteLength;
        if (pos <= start) continue;
        const a = Math.max(0, start - from);
        const b = Math.min(value.byteLength, end - from + 1);
        if (b > a) {
          ctl.enqueue(value.subarray(a, b));
          return;
        }
      }
    },
    cancel(reason) {
      return reader.cancel(reason);
    },
  });
}
