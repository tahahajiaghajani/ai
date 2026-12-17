import "server-only";
import { randomUUID } from "node:crypto";
import { db, type Db, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import type { L } from "@/lib/i18n";
import { isUuid, safeName } from "@/lib/media";
import { extOfName, partKindOf, sniffPart } from "@/lib/part-types";
import { mimeOf, validKey } from "@/lib/storage";
import { isDigital, PART_KINDS, type PartInfo, type PartKind, type Result } from "@/lib/types";
import { vault, vaultLimit } from "@/lib/vault";

/**
 * The parts of a digital work: chapters of an audio book, episodes of a podcast, the file of an e-book, or pages
 * to read on the site. A part's bytes are either uploaded to the vault, kept elsewhere behind a direct link, or
 * (for reading) written as text. Nothing here ever hands out where the bytes are: a member reaches a part only
 * through /api/part/<id>, which checks the right to it first.
 */
export type PartSource = "upload" | "url" | "text";

const l = (r: Row, k: string): L => ({ fa: String(r[`${k}_fa`] ?? ""), en: String(r[`${k}_en`] ?? "") });
const clean = (v: unknown, max: number) => (typeof v === "string" ? v.replace(/\u0000/g, "").replace(/\r\n/g, "\n").trim().slice(0, max) : "");

export function toPartInfo(r: Row): PartInfo {
  return {
    id: String(r.id),
    kind: r.kind as PartKind,
    title: l(r, "title"),
    seconds: Number(r.seconds || 0),
    size: Number(r.size || 0),
    ext: extOfName(String(r.name || "")) || extOfName(String(r.url || "")),
    sample: !!r.sample,
  };
}

const INFO = "id, item_id, kind, title_fa, title_en, seconds, size, name, url, sample";

/** the public outline of each work (titles, lengths, which parts are samples), by item id */
export async function partsFor(itemIds: string[], q?: Db): Promise<Map<string, PartInfo[]>> {
  const out = new Map<string, PartInfo[]>();
  const ids = itemIds.filter(isUuid);
  if (!ids.length) return out;
  const d = q ?? (await db());
  const rows = await d.query(`select ${INFO} from sinanegar_parts where item_id = any($1::uuid[]) order by item_id, sort, created_at`, [ids]);
  for (const r of rows) {
    const k = String(r.item_id);
    out.set(k, [...(out.get(k) || []), toPartInfo(r)]);
  }
  return out;
}

// ───────── what the delivery route needs ─────────

export type PartFile = { id: string; itemId: string; kind: PartKind; source: PartSource; key: string; url: string; name: string; mime: string; size: number; sample: boolean };

export async function partFile(id: string): Promise<PartFile | null> {
  if (!isUuid(id)) return null;
  const d = await db();
  const rows = await d.query("select * from sinanegar_parts where id = $1", [id]);
  const r = rows[0];
  if (!r) return null;
  return {
    id: String(r.id),
    itemId: String(r.item_id),
    kind: r.kind as PartKind,
    source: r.source as PartSource,
    key: String(r.store_key || ""),
    url: String(r.url || ""),
    name: String(r.name || ""),
    mime: String(r.mime || ""),
    size: Number(r.size || 0),
    sample: !!r.sample,
  };
}

export async function partText(id: string): Promise<{ itemId: string; sample: boolean; title: L; body: L } | null> {
  if (!isUuid(id)) return null;
  const d = await db();
  const rows = await d.query("select item_id, sample, title_fa, title_en, body_fa, body_en from sinanegar_parts where id = $1 and kind = 'text'", [id]);
  const r = rows[0];
  return r ? { itemId: String(r.item_id), sample: !!r.sample, title: l(r, "title"), body: l(r, "body") } : null;
}

// ───────── the panel ─────────

export type AdminPart = PartInfo & { itemId: string; sort: number; source: PartSource; url: string; body: L; name: string; mime: string };

function toAdmin(r: Row): AdminPart {
  return { ...toPartInfo(r), itemId: String(r.item_id), sort: Number(r.sort), source: r.source as PartSource, url: String(r.url || ""), body: l(r, "body"), name: String(r.name || ""), mime: String(r.mime || "") };
}

async function digitalItem(d: Db, itemId: unknown): Promise<Row | null> {
  if (!isUuid(itemId)) return null;
  const rows = await d.query("select id, kind, title_fa from sinanegar_items where id = $1", [itemId]);
  return rows[0] && isDigital(String(rows[0].kind)) ? rows[0] : null;
}

export async function adminParts(itemId: string): Promise<AdminPart[]> {
  await assertAdmin();
  if (!isUuid(itemId)) return [];
  const d = await db();
  return (await d.query("select * from sinanegar_parts where item_id = $1 order by sort, created_at", [itemId])).map(toAdmin);
}

const seconds = (v: unknown) => {
  const n = Math.round(Number(v));
  return Number.isFinite(n) && n > 0 ? Math.min(n, 400_000) : 0;
};

export type PartInput = { id?: string; itemId: string; kind: string; title_fa: string; title_en?: string; url?: string; body_fa?: string; body_en?: string; seconds?: unknown; sample?: unknown };

/**
 * Saves what is typed about a part: its title, whether it is a sample, its length — and, for a part without an
 * uploaded file, its direct link (audio or document) or its text (reading). An uploaded file is attached by
 * `finishPartUpload`; saving a link or a text over it lets the stored file go.
 */
export async function savePart(input: PartInput): Promise<Result<{ id: string }>> {
  await assertAdmin();
  const d = await db();
  const item = await digitalItem(d, input.itemId);
  if (!item) return { ok: false, error: "این اثر دیجیتال پیدا نشد." };
  const kind = clean(input.kind, 10) as PartKind;
  if (!(PART_KINDS as readonly string[]).includes(kind)) return { ok: false, error: "گونۀ بخش را برگزینید.", field: "kind" };
  const title = clean(input.title_fa, 200);
  if (!title) return { ok: false, error: "عنوان بخش را بنویسید.", field: "title_fa" };
  const titleEn = clean(input.title_en, 200);
  const url = clean(input.url, 800);
  const bodyFa = clean(input.body_fa, 200_000);
  const bodyEn = clean(input.body_en, 200_000);
  const sample = input.sample === true || input.sample === "true" || input.sample === "on";

  const before = isUuid(input.id) ? (await d.query("select * from sinanegar_parts where id = $1 and item_id = $2", [input.id, item.id]))[0] : null;
  if (input.id && !before) return { ok: false, error: "این بخش دیگر وجود ندارد." };

  let source: PartSource;
  if (kind === "text") {
    if (!bodyFa) return { ok: false, error: "متن این بخش را بنویسید.", field: "body_fa" };
    source = "text";
  } else if (url) {
    if (!/^https:\/\/[^\s<>"']+$/i.test(url)) return { ok: false, error: "پیوند باید نشانی کامل و با https:// باشد.", field: "url" };
    source = "url";
  } else if (before && before.source === "upload" && before.kind === kind) {
    source = "upload";
  } else {
    return { ok: false, error: "برای این بخش پرونده‌ای بارگذاری کنید یا پیوند مستقیم آن را بنویسید.", field: "url" };
  }

  const keep = source === "upload";
  const values = [
    kind,
    title,
    titleEn,
    source,
    keep ? String(before!.store_key) : "",
    source === "url" ? url : "",
    source === "text" ? bodyFa : "",
    source === "text" ? bodyEn : "",
    keep ? String(before!.name) : source === "url" ? safeName(url.split(/[?#]/)[0].split("/").pop() || "", "") : "",
    keep ? String(before!.mime) : source === "url" ? mimeOf(url.split(/[?#]/)[0]) : "",
    keep ? Number(before!.size) : 0,
    kind === "text" ? 0 : seconds(input.seconds),
    sample,
  ];
  let id: string;
  if (before) {
    await d.query(
      `update sinanegar_parts set kind = $1, title_fa = $2, title_en = $3, source = $4, store_key = $5, url = $6, body_fa = $7, body_en = $8,
         name = $9, mime = $10, size = $11, seconds = $12, sample = $13, updated_at = now() where id = $14`,
      [...values, before.id],
    );
    id = String(before.id);
    if (!keep && before.store_key) await vault.remove(String(before.store_key)).catch(() => undefined);
  } else {
    const rows = await d.query<{ id: string }>(
      `insert into sinanegar_parts (kind, title_fa, title_en, source, store_key, url, body_fa, body_en, name, mime, size, seconds, sample, item_id, sort)
       values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, (select coalesce(max(sort), 0) + 1 from sinanegar_parts where item_id = $14)) returning id`,
      [...values, item.id],
    );
    id = String(rows[0].id);
  }
  return { ok: true, id, message: "ذخیره شد." };
}

export type UploadTicket = { key: string; url: string; headers: Record<string, string>; mime: string };

/** Step 1 of an upload: checks the file the manager picked and answers where the browser may PUT its bytes. */
export async function startPartUpload(input: { itemId: string; name: string; size: number }): Promise<Result<UploadTicket>> {
  await assertAdmin();
  const d = await db();
  if (!(await digitalItem(d, input.itemId))) return { ok: false, error: "این اثر دیجیتال پیدا نشد." };
  const name = safeName(clean(input.name, 200));
  if (!partKindOf(name)) return { ok: false, error: "تنها MP3، M4A، M4B، OGG، PDF و EPUB پذیرفته می‌شود." };
  const size = Number(input.size);
  const limit = vaultLimit();
  if (!(size > 0)) return { ok: false, error: "این پرونده خالی است." };
  if (size > limit) return { ok: false, error: `این پرونده بزرگ‌تر از گنجایش مخزن است (${Math.floor(limit / (1024 * 1024))} مگابایت). پیوند مستقیم آن را بنویسید یا مخزن بزرگ‌تری وصل کنید.` };
  const key = `p/${randomUUID()}/${name}`;
  try {
    const up = await vault.upload(key);
    return { ok: true, key, url: up.url, headers: up.headers, mime: mimeOf(name) };
  } catch (e) {
    console.error("[sinanegar] vault:", e instanceof Error ? e.message : e);
    return { ok: false, error: "مخزن پرونده‌ها پاسخ نداد؛ تنظیم‌های آن را در «تنظیمات ← وضعیت سامانه» بازبینی کنید." };
  }
}

/**
 * Step 2: the browser says the bytes are up. The stored object is read back (its real size and first bytes),
 * and only then becomes a part — a new one, or the new file of an existing part.
 */
export async function finishPartUpload(input: { itemId: string; key: string; partId?: string; title_fa?: string; title_en?: string; seconds?: unknown; sample?: unknown }): Promise<Result<{ id: string }>> {
  await assertAdmin();
  const d = await db();
  const item = await digitalItem(d, input.itemId);
  if (!item) return { ok: false, error: "این اثر دیجیتال پیدا نشد." };
  const key = String(input.key || "");
  if (!validKey(key) || !key.startsWith("p/")) return { ok: false, error: "نشانی پرونده نادرست است." };
  const name = key.split("/")[2];
  const kind = partKindOf(name);
  if (!kind) return { ok: false, error: "این گونه پرونده پذیرفته نمی‌شود." };
  // a key is used once: it must not already belong to a part (or to anything else kept under p/)
  if ((await d.query("select 1 from sinanegar_parts where store_key = $1", [key])).length) return { ok: false, error: "این پرونده پیش‌تر ثبت شده است." };
  if ((await d.query("select 1 from sinanegar_media where id = $1", [key.split("/")[1]])).length) return { ok: false, error: "نشانی پرونده نادرست است." };

  const head = await vault.head(key).catch(() => null);
  if (!head) return { ok: false, error: "پرونده در مخزن پیدا نشد؛ دوباره بارگذاری کنید." };
  const fail = async (error: string): Promise<Result<{ id: string }>> => {
    await vault.remove(key).catch(() => undefined);
    return { ok: false, error };
  };
  if (!(head.size > 0)) return fail("اندازۀ پرونده خوانده نشد؛ دوباره بارگذاری کنید.");
  if (head.size > vaultLimit()) return fail("این پرونده بزرگ‌تر از گنجایش مخزن است.");
  if (!sniffPart(extOfName(name), head.first)) return fail("درون این پرونده با پسوندش نمی‌خواند.");

  const before = isUuid(input.partId) ? (await d.query("select * from sinanegar_parts where id = $1 and item_id = $2", [input.partId, item.id]))[0] : null;
  if (input.partId && !before) return fail("این بخش دیگر وجود ندارد.");
  const sec = seconds(input.seconds);
  if (before) {
    await d.query(
      `update sinanegar_parts set kind = $1, source = 'upload', store_key = $2, url = '', body_fa = '', body_en = '', name = $3, mime = $4, size = $5,
         seconds = case when $6::int > 0 then $6::int else seconds end, updated_at = now() where id = $7`,
      [kind, key, name, mimeOf(name), head.size, sec, before.id],
    );
    if (before.store_key && before.store_key !== key) await vault.remove(String(before.store_key)).catch(() => undefined);
    return { ok: true, id: String(before.id), message: "پرونده جایگزین شد." };
  }
  const title = clean(input.title_fa, 200) || name.replace(/\.[A-Za-z0-9]{1,5}$/, "").replace(/[-_]+/g, " ");
  const rows = await d.query<{ id: string }>(
    `insert into sinanegar_parts (item_id, kind, title_fa, title_en, source, store_key, name, mime, size, seconds, sample, sort)
     values ($1, $2, $3, $4, 'upload', $5, $6, $7, $8, $9, $10, (select coalesce(max(sort), 0) + 1 from sinanegar_parts where item_id = $1)) returning id`,
    [item.id, kind, title, clean(input.title_en, 200), key, name, mimeOf(name), head.size, sec, input.sample === true || input.sample === "true" || input.sample === "on"],
  );
  return { ok: true, id: String(rows[0].id), message: "بخش تازه افزوده شد." };
}

export async function deletePart(id: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  const rows = await d.query<{ store_key: string }>("delete from sinanegar_parts where id = $1 returning store_key", [id]);
  if (rows[0]?.store_key) await vault.remove(String(rows[0].store_key)).catch(() => undefined);
  return { ok: true, message: "بخش پاک شد." };
}

/** the order of the parts as the manager arranged them (ids of this work only) */
export async function reorderParts(itemId: string, ids: string[]): Promise<Result> {
  await assertAdmin();
  if (!isUuid(itemId) || !Array.isArray(ids)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  const list = [...new Set(ids.filter(isUuid))].slice(0, 500);
  await d.tx(async (t) => {
    for (let i = 0; i < list.length; i++) await t.query("update sinanegar_parts set sort = $1 where id = $2 and item_id = $3", [i + 1, list[i], itemId]);
  });
  return { ok: true };
}

/** before a work itself is deleted: its stored files go too (the rows follow by cascade) */
export async function dropPartFiles(itemId: string): Promise<void> {
  if (!isUuid(itemId)) return;
  const d = await db();
  const rows = await d.query<{ store_key: string }>("select store_key from sinanegar_parts where item_id = $1 and store_key <> ''", [itemId]);
  for (const r of rows) await vault.remove(String(r.store_key)).catch(() => undefined);
}
