// HTTP client of the API. Every state-changing request carries X-Raval-Request (the server's CSRF guard).
// Errors are thrown as ApiError with the server's Persian message (problem+json "title"), or networkError when the
// request gets no answer.

import type { UploadProps } from "antd";
import { faNum } from "@/lib/persian";
import { inLine, mustSplit, sendParts } from "./uploads";
import { noticeWork, WORK_HEADER } from "./work";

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

/**
 * The error of a failed answer, from its parsed body: the server's problem+json (Persian title, code, field errors), or
 * for any other body (a proxy's page, nothing) statusMessage. Every request path builds its errors here — api.*,
 * streamSse, an AntD Upload's (uploadRequest) and the hand-made ones (a model upload over XMLHttpRequest, a report's
 * Excel download).
 */
export function apiError(status: number, data?: unknown): ApiError {
  const p = data && typeof data === "object" ? (data as Record<string, any>) : {};
  const title = typeof p.title === "string" && p.title.trim() ? p.title : statusMessage(status);
  return new ApiError(status, typeof p.code === "string" ? p.code : "error", title, p.errors, p.extra);
}

/** The error of a request that got no answer (no network, the server down, the connection cut mid-answer). */
export function networkError(): ApiError {
  return new ApiError(0, "network", "ارتباط با سرور برقرار نشد؛ شبکه را بررسی کنید.");
}

/**
 * A step of a request that goes over the network — fetch, reading the answer — whose failure is networkError instead
 * of the browser's «Failed to fetch»; a request the person cancelled stays an AbortError (callers tell it apart).
 */
export async function overNetwork<T>(step: () => Promise<T>, signal?: AbortSignal | null): Promise<T> {
  try {
    return await step();
  } catch (e: any) {
    if (e?.name === "AbortError" || signal?.aborted) throw e;
    throw networkError();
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

interface RequestOptions {
  as?: "json" | "text";
  /** sent besides the request's own */
  headers?: Record<string, string>;
  /** how much of a body sent in parts has arrived (0 to 1) */
  onProgress?: (sent: number) => void;
}

async function request<T>(method: string, path: string, body?: unknown, query?: Query, signal?: AbortSignal, { as = "json", headers: more, onProgress }: RequestOptions = {}): Promise<T> {
  const headers: Record<string, string> = { Accept: as === "json" ? "application/json" : "text/plain, */*" };
  let payload: BodyInit | undefined;
  if (method !== "GET") headers["X-Raval-Request"] = "1";
  if (body instanceof FormData || body instanceof Blob) payload = body;
  else if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }
  Object.assign(headers, more);
  const send = (body?: BodyInit) => overNetwork(() => fetch(`/api${path}${qs(query)}`, { method, headers, body, credentials: "same-origin", signal }), signal);
  const large = mustSplit(payload) ? payload : null;
  const res = large === null ? await send(payload) : await inLine(async () => {
    Object.assign(headers, await sendParts(large, (to, part) => request("PUT", to, part, undefined, signal), { signal, onProgress }));
    delete headers["Content-Type"];
    return send();
  });
  noticeWork(res.headers?.get(WORK_HEADER));
  if (res.status === 204) return undefined as T;
  const text = await overNetwork(() => res.text(), signal);
  if (res.ok && as === "text") return text as T;
  let data: any = undefined;
  try {
    data = text ? JSON.parse(text) : undefined;
  } catch {
    data = undefined;
  }
  if (!res.ok) {
    const err = apiError(res.status, data);
    // no session, or one the network policy does not let work from here (sign-in then says so): back to the login page
    if ((res.status === 401 || data?.code === "network_not_allowed") && !path.startsWith("/auth/"))
      window.dispatchEvent(new CustomEvent("raval:unauthorized"));
    if (res.status === 403 && (data?.code === "mfa_required" || data?.code === "password_change_required"))
      window.dispatchEvent(new CustomEvent("raval:session-gate", { detail: data.code }));
    throw err;
  }
  return data as T;
}

export const api = {
  get: <T = any>(path: string, query?: Query, signal?: AbortSignal) => request<T>("GET", path, undefined, query, signal),
  /** With a signal: a request the person cancels (a window closed while it is answered) is an AbortError, and the server stops its work. */
  post: <T = any>(path: string, body?: unknown, query?: Query, signal?: AbortSignal) => request<T>("POST", path, body ?? {}, query, signal),
  put: <T = any>(path: string, body?: unknown, query?: Query) => request<T>("PUT", path, body ?? {}, query),
  patch: <T = any>(path: string, body?: unknown, query?: Query) => request<T>("PATCH", path, body ?? {}, query),
  del: <T = any>(path: string, query?: Query) => request<T>("DELETE", path, undefined, query),
  /** A text answer (a document's text preview) with the errors of api.get. */
  text: (path: string, query?: Query, signal?: AbortSignal) => request<string>("GET", path, undefined, query, signal, { as: "text" }),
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

type UploadRequestOption = Parameters<NonNullable<UploadProps["customRequest"]>>[0];

/**
 * The request of an AntD Upload with an `action` (theme.ts gives it to every Upload of the app): the multipart request
 * rc-upload sends — the field `name`, `data`, `headers`, progress — plus the CSRF header, failing with apiError or
 * networkError. rc-upload's own request fails with «cannot post /api/… 422'» (and keeps a proxy's HTML page as the
 * answer), which the upload list shows as the failed file's tooltip; now the list shows the Persian text of the page's
 * message. The answer of a success is passed on as rc-upload passes it (JSON, else the text).
 */
export function uploadRequest({ action, method, filename, file, data, headers, withCredentials, onProgress, onSuccess, onError }: UploadRequestOption) {
  const form = new FormData();
  for (const [key, value] of Object.entries(data ?? {})) {
    if (Array.isArray(value)) value.forEach((v) => form.append(`${key}[]`, v));
    else form.append(key, value as string | Blob);
  }
  if (file instanceof Blob) form.append(filename ?? "file", file, (file as File).name);
  else form.append(filename ?? "file", file);
  if (mustSplit(form)) return uploadParts(form, { action, method, headers, onProgress, onSuccess, onError });
  const xhr = new XMLHttpRequest();
  xhr.upload.onprogress = (e) => {
    if (e.total > 0) onProgress?.({ percent: (e.loaded / e.total) * 100 });
  };
  xhr.onload = () => {
    noticeWork(xhr.getResponseHeader?.(WORK_HEADER));
    let body: unknown = xhr.responseText;
    try {
      body = body ? JSON.parse(body as string) : undefined;
    } catch {
      /* not JSON: a success keeps the text, a failure is named by its status */
    }
    if (xhr.status >= 200 && xhr.status < 300) onSuccess?.(body, xhr);
    else onError?.(apiError(xhr.status, body), body && typeof body === "object" ? body : undefined);
  };
  xhr.onerror = () => onError?.(networkError());
  xhr.open(method ?? "POST", action, true);
  if (withCredentials) xhr.withCredentials = true;
  // each header once (XMLHttpRequest joins the values of a header set twice): the CSRF header unless the Upload sets it
  const given = Object.entries(headers ?? {}).filter(([, value]) => value != null);
  if (!given.some(([name]) => name.toLowerCase() === "x-raval-request")) xhr.setRequestHeader("X-Raval-Request", "1");
  for (const [name, value] of given) xhr.setRequestHeader(name, value);
  xhr.send(form);
  return { abort: () => xhr.abort() };
}

/** The same for a file the web edition's host does not take whole: its parts, then the request (uploads.ts). */
function uploadParts(form: FormData, { action, method, headers, onProgress, onSuccess, onError }: Pick<UploadRequestOption, "action" | "method" | "headers" | "onProgress" | "onSuccess" | "onError">) {
  const stop = new AbortController();
  const given = Object.fromEntries(Object.entries(headers ?? {}).filter(([, value]) => value != null)) as Record<string, string>;
  request<unknown>(method ?? "POST", action.replace(/^\/api(?=\/)/, ""), form, undefined, stop.signal, {
    headers: given,
    // the last step, the server taking the file over, comes after the parts
    onProgress: (sent) => onProgress?.({ percent: sent * 95 }),
  }).then(
    (body) => { if (!stop.signal.aborted) onSuccess?.(body); },
    (e) => { if (!stop.signal.aborted) onError?.(e, e instanceof ApiError ? { title: e.message, code: e.code, errors: e.errors, extra: e.extra } : undefined); },
  );
  return { abort: () => stop.abort() };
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
  const res = await overNetwork(() => fetch(`/api${path}`, {
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "text/event-stream", "X-Raval-Request": "1" },
    body: JSON.stringify(body),
    credentials: "same-origin",
    signal,
  }), signal);
  noticeWork(res.headers?.get(WORK_HEADER));
  if (!res.ok || !res.body) {
    let data: any;
    try {
      data = await res.json();
    } catch {
      data = undefined;
    }
    throw apiError(res.status, data);
  }
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { value, done } = await overNetwork(() => reader.read(), signal);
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
