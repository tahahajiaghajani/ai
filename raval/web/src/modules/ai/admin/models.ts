import { useSyncExternalStore } from "react";
import { ApiError } from "@/app/api";
import type { ModelEntry } from "../types";

/**
 * The body of a model's edit form: args typed as one line; an emptied context length is sent as 0, which clears the
 * override on the server (a missing value keeps it). The register form has no context field.
 */
export function modelPatch(values: Record<string, unknown>, editing: boolean): Record<string, unknown> {
  const ctx = values.ctx === undefined || values.ctx === null ? "" : String(values.ctx).trim();
  return {
    ...values,
    args: typeof values.args === "string" ? values.args.split(/\s+/).filter(Boolean) : values.args,
    ctx: editing ? (ctx === "" ? 0 : Number(ctx)) : undefined,
  };
}

// ---------------------------------------------------------------------------------------------------------- upload

export interface ModelUpload {
  name: string;
  percent: number;
}

/** The model upload of this page (one at a time). It lives outside the tab: switching tabs or pages unmounts the
 * models tab, while the upload of gigabytes goes on and must stay visible, and not be started twice. */
let current: ModelUpload | null = null;
const listeners = new Set<() => void>();

function publish(next: ModelUpload | null) {
  current = next;
  listeners.forEach((l) => l());
}

const subscribe = (listener: () => void) => {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
};

export const currentModelUpload = () => current;

export function useModelUpload(): ModelUpload | null {
  return useSyncExternalStore(subscribe, currentModelUpload, currentModelUpload);
}

/** Runs an upload with its progress published; refuses a second one while one runs. */
export async function trackModelUpload<T>(name: string, run: (onProgress: (percent: number) => void) => Promise<T>): Promise<T> {
  if (current) throw new ApiError(409, "upload_running", `بارگذاری «${current.name}» هنوز تمام نشده است.`);
  publish({ name, percent: 0 });
  try {
    return await run((percent) => {
      if (current && current.percent !== percent) publish({ name, percent });
    });
  } finally {
    publish(null);
  }
}

/** Streams a model file to the server (gigabytes: XMLHttpRequest for the progress bar). */
export function uploadModel(file: File, params: Record<string, string>, onProgress: (percent: number) => void): Promise<ModelEntry> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    const query = new URLSearchParams({ fileName: file.name, ...params }).toString();
    xhr.open("POST", `/api/ai/admin/models/upload?${query}`);
    xhr.setRequestHeader("X-Raval-Request", "1");
    xhr.setRequestHeader("Content-Type", "application/octet-stream");
    xhr.upload.onprogress = (e) => e.lengthComputable && onProgress(Math.floor((e.loaded * 100) / e.total));
    xhr.onload = () => {
      let data: any;
      try {
        data = JSON.parse(xhr.responseText);
      } catch {
        data = undefined;
      }
      if (xhr.status >= 200 && xhr.status < 300) resolve(data);
      else reject(new ApiError(xhr.status, data?.code ?? "error", data?.title ?? `خطای ${xhr.status}`, data?.errors, data?.extra));
    };
    xhr.onerror = () => reject(new ApiError(0, "network", "ارتباط با سرور قطع شد."));
    xhr.send(file);
  });
}
