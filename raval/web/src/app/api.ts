// HTTP client of the API. Every state-changing request carries X-Raval-Request (the server's CSRF guard).
// Errors are thrown as ApiError with the server's Persian message (problem+json "title").

import { faNum } from "@/lib/persian";

/** The message of an error answer without a Persian title (a proxy's page, an empty body): Persian, Persian digits. */
export function statusMessage(status: number): string {
  if (status === 429) return "درخواست‌ها بیش از حد است؛ کمی بعد دوباره تلاش کنید.";
  if (status === 502 || status === 503 || status === 504) return "سرور در دسترس نیست.";
  return `خطای ${faNum(status)}`;
}

export class ApiError extends Error {
  status: number;
  code: string;
  errors?: Record<string, string[]>;
  extra?: any;
  constructor(status: number, code: string, message: string, errors?: Record<string, string[]>, extra?: any) {
    super(message);
    this.status = status;
    this.code = code;
    this.errors = errors;
    this.extra = extra;
  }
}

type Query = Record<string, string | number | boolean | null | undefined>;

function qs(q?: Query): string {
  if (!q) return "";
  const p = new URLSearchParams();
  for (const [k, v] of Object.entries(q)) if (v !== undefined && v !== null && v !== "") p.set(k, String(v));
  const s = p.toString();
  return s ? `?${s}` : "";
}

async function request<T>(method: string, path: string, body?: unknown, query?: Query, signal?: AbortSignal): Promise<T> {
  const headers: Record<string, string> = { Accept: "application/json" };
  let payload: BodyInit | undefined;
  if (method !== "GET") headers["X-Raval-Request"] = "1";
  if (body instanceof FormData) payload = body;
  else if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }
  let res: Response;
  try {
    res = await fetch(`/api${path}${qs(query)}`, { method, headers, body: payload, credentials: "same-origin", signal });
  } catch (e: any) {
    if (e?.name === "AbortError") throw e;
    throw new ApiError(0, "network", "ارتباط با سرور برقرار نشد؛ شبکه را بررسی کنید.");
  }
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  let data: any = undefined;
  try {
    data = text ? JSON.parse(text) : undefined;
  } catch {
    data = undefined;
  }
  if (!res.ok) {
    const msg = data?.title ?? statusMessage(res.status);
    const err = new ApiError(res.status, data?.code ?? "error", msg, data?.errors, data?.extra);
    if (res.status === 401 && !path.startsWith("/auth/")) window.dispatchEvent(new CustomEvent("raval:unauthorized"));
    if (res.status === 403 && (data?.code === "mfa_required" || data?.code === "password_change_required"))
      window.dispatchEvent(new CustomEvent("raval:session-gate", { detail: data.code }));
    throw err;
  }
  return data as T;
}

export const api = {
  get: <T = any>(path: string, query?: Query, signal?: AbortSignal) => request<T>("GET", path, undefined, query, signal),
  post: <T = any>(path: string, body?: unknown, query?: Query) => request<T>("POST", path, body ?? {}, query),
  put: <T = any>(path: string, body?: unknown, query?: Query) => request<T>("PUT", path, body ?? {}, query),
  patch: <T = any>(path: string, body?: unknown, query?: Query) => request<T>("PATCH", path, body ?? {}, query),
  del: <T = any>(path: string, query?: Query) => request<T>("DELETE", path, undefined, query),
  upload: async (files: File[] | FileList): Promise<UploadedFile[]> => {
    const fd = new FormData();
    Array.from(files).forEach((f) => fd.append("file", f, f.name));
    return request<UploadedFile[]>("POST", "/files", fd);
  },
  fileUrl: (id: string, download = false) => `/api/files/${id}${download ? "?download=true" : ""}`,
};

export interface UploadedFile {
  id: string;
  name: string;
  size: number;
  contentType: string;
  scanStatus?: string;
}

export interface Paged<T> {
  items: T[];
  total: number;
  page: number;
  pageSize: number;
}

/**
 * Server-sent events over fetch (POST bodies allowed). Each "data:" line is parsed as JSON and passed to onEvent.
 * Used for streamed AI answers: events {type:"queue",position,eta} | {type:"delta",text} | {type:"final",...} | {type:"error",title}.
 */
export async function streamSse(path: string, body: unknown, onEvent: (e: any) => void, signal?: AbortSignal): Promise<void> {
  const res = await fetch(`/api${path}`, {
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "text/event-stream", "X-Raval-Request": "1" },
    body: JSON.stringify(body),
    credentials: "same-origin",
    signal,
  });
  if (!res.ok || !res.body) {
    let data: any;
    try {
      data = await res.json();
    } catch {
      data = undefined;
    }
    throw new ApiError(res.status, data?.code ?? "error", data?.title ?? statusMessage(res.status), data?.errors, data?.extra);
  }
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true });
    let idx: number;
    while ((idx = buffer.indexOf("\n\n")) >= 0) {
      const chunk = buffer.slice(0, idx);
      buffer = buffer.slice(idx + 2);
      for (const line of chunk.split("\n")) {
        if (!line.startsWith("data:")) continue;
        const json = line.slice(5).trim();
        if (!json) continue;
        try {
          onEvent(JSON.parse(json));
        } catch {
          /* ignore malformed event */
        }
      }
    }
  }
}

export function errorMessage(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.errors) return [e.message, ...Object.values(e.errors).flat()].join(" ");
    return e.message;
  }
  if (e instanceof Error) return e.message;
  return "خطای ناشناخته";
}
