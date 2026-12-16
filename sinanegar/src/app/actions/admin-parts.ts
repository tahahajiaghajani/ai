"use server";

import { refresh, updateTag } from "next/cache";
import { assertAdmin } from "@/lib/admin-auth";
import { db } from "@/lib/db";
import { adminParts, deletePart, finishPartUpload, reorderParts, savePart, startPartUpload, type AdminPart, type PartInput, type UploadTicket } from "@/lib/parts";
import { validKey } from "@/lib/storage";
import type { Result } from "@/lib/types";
import { vault } from "@/lib/vault";
import { DOWN, EXPIRED, str } from "@/components/admin/orders/words";
import { typedSeconds, type PartState } from "@/components/admin/digital/words";

/**
 * The parts of a digital work («آثار دیجیتال»). The public product page lists the parts (titles, lengths, which
 * ones are samples), so every change updates the `shop` tag and redraws the page the manager is on.
 */

const guard = async (): Promise<boolean> => assertAdmin().then(() => true, () => false);

function changed() {
  updateTag("shop");
  refresh();
}

/** step 1 of an upload: the address the browser may PUT this file to */
export async function startUpload(input: { itemId: string; name: string; size: number }): Promise<Result<UploadTicket>> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  try {
    return await startPartUpload({ itemId: str(input?.itemId), name: str(input?.name), size: Number(input?.size) });
  } catch {
    return { ok: false, error: DOWN };
  }
}

/** step 2: the bytes are up; the stored file becomes a new part, or the new file of the part `partId` */
export async function finishUpload(input: { itemId: string; key: string; partId?: string; title_fa?: string; title_en?: string; seconds?: number; sample?: boolean }): Promise<Result<{ id: string }>> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  try {
    const res = await finishPartUpload({
      itemId: str(input?.itemId),
      key: str(input?.key),
      partId: str(input?.partId) || undefined,
      title_fa: str(input?.title_fa),
      title_en: str(input?.title_en),
      seconds: Number(input?.seconds) || 0,
      sample: input?.sample === true,
    });
    if (res.ok) changed();
    return res;
  } catch {
    return { ok: false, error: DOWN };
  }
}

/** an upload that was stopped or failed half-way: whatever reached the store under this fresh key is let go */
export async function dropUpload(key: string): Promise<void> {
  if (!(await guard())) return;
  try {
    if (typeof key !== "string" || !validKey(key) || !key.startsWith("p/")) return;
    const d = await db();
    if ((await d.query("select 1 from sinanegar_parts where store_key = $1", [key])).length) return;
    await vault.remove(key);
  } catch {
    // nothing to tell: an orphan is only wasted room
  }
}

/** what `savePart` needs to keep a part exactly as it is */
const asInput = (p: AdminPart): PartInput => ({ id: p.id, itemId: p.itemId, kind: p.kind, title_fa: p.title.fa, title_en: p.title.en, url: p.source === "url" ? p.url : "", body_fa: p.body.fa, body_en: p.body.en, seconds: p.seconds, sample: p.sample });

/**
 * The form of a part: a direct link, a text written in the panel, or the titles, length and «نمونه» of a part
 * that already exists (an uploaded file stays as it is while no link is typed over it).
 */
export async function savePartForm(_: PartState, form: FormData): Promise<PartState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const typed: Record<string, string> = {};
  for (const k of ["kind", "title_fa", "title_en", "url", "length", "body_fa", "body_en"]) typed[k] = str(form.get(k));
  typed.sample = form.get("sample") ? "on" : "";
  const length = typed.length.trim();
  if (length && !typedSeconds(length)) return { ok: false, error: "مدت را به شکل دقیقه:ثانیه بنویسید؛ مانند ۴۲:۱۰ یا ۱:۰۵:۳۰.", field: "length", typed, at };
  try {
    const res = await savePart({
      id: str(form.get("id")) || undefined,
      itemId: str(form.get("item")),
      kind: typed.kind,
      title_fa: typed.title_fa,
      title_en: typed.title_en,
      url: typed.url,
      body_fa: typed.body_fa,
      body_en: typed.body_en,
      seconds: typedSeconds(length),
      sample: typed.sample === "on",
    });
    if (!res.ok) return { ...res, typed, at };
    changed();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, typed, at };
  }
}

/** the one-button forms of a row: «نمونه» on or off, one place up, one place down */
export async function partTool(_: PartState, form: FormData): Promise<PartState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const itemId = str(form.get("item"));
  const id = str(form.get("part"));
  const op = str(form.get("op"));
  try {
    const parts = await adminParts(itemId);
    const i = parts.findIndex((p) => p.id === id);
    if (i < 0) return { ok: false, error: "این بخش دیگر وجود ندارد.", at };
    let res: Result;
    if (op === "sample" || op === "unsample") {
      res = await savePart({ ...asInput(parts[i]), sample: op === "sample" });
      if (res.ok) res = { ok: true, message: op === "sample" ? "این بخش اکنون نمونه است و برای همه باز." : "این بخش دیگر نمونه نیست." };
    } else if (op === "up" || op === "down") {
      const j = op === "up" ? i - 1 : i + 1;
      if (j < 0 || j >= parts.length) return { ok: true, at };
      const ids = parts.map((p) => p.id);
      [ids[i], ids[j]] = [ids[j], ids[i]];
      res = await reorderParts(itemId, ids);
    } else {
      return { ok: false, error: "درخواست نادرست است.", at };
    }
    if (res.ok) changed();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}

export async function removePart(id: string): Promise<Result> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  try {
    const res = await deletePart(str(id));
    if (res.ok) changed();
    return res;
  } catch {
    return { ok: false, error: DOWN };
  }
}
