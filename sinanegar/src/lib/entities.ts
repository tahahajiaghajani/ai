import "server-only";
import { db, day, iso, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import { faNum, latinDigits } from "@/lib/i18n";
import { isUuid, mediaByIds, removeMedia, type Media } from "@/lib/media";
import { ENTITIES, fieldsOf, type Entity, type EntityKey, type Field } from "@/lib/schema";
import { slugify } from "@/lib/typeset";
import { isDigital, SPEC_KEYS, type Result } from "@/lib/types";
import { dropPartFiles } from "@/lib/parts";
import { randomCode } from "@/lib/crypto";

/** The panel's side of the three collections: every function checks the admin session itself. */

export type AdminRow = Record<string, unknown> & { id: string };

const clean = (v: unknown, max: number) => (typeof v === "string" ? v.replace(/\u0000/g, "").replace(/\r\n/g, "\n").trim().slice(0, max) : "");

const CAST: Partial<Record<Field["type"], string>> = { int: "::int", bool: "::boolean", image: "::uuid", file: "::uuid", images: "::uuid[]", tags: "::text[]", specs: "::jsonb", date: "::date" };

type Parsed = { ok: true; value: unknown } | { ok: false; error: string };

function parse(f: Field, v: unknown): Parsed {
  switch (f.type) {
    case "text":
    case "area":
    case "rich": {
      const s = clean(v, f.max ?? (f.type === "text" ? 300 : f.type === "area" ? 2000 : 40000));
      if (f.required && !s) return { ok: false, error: `«${f.label}» را بنویسید.` };
      return { ok: true, value: s };
    }
    case "slug":
      return { ok: true, value: slugify(clean(v, 120)) };
    case "int": {
      const s = latinDigits(clean(v === null || v === undefined ? "" : String(v), 20)).replace(/[,٬\s]/g, "");
      if (!s) return { ok: true, value: f.name === "sort" ? 0 : null };
      const n = Number(s);
      if (!/^\d+$/.test(s) || n > 2_000_000_000) return { ok: false, error: `«${f.label}» باید عددی درست باشد: تنها رقم بنویسید؛ جداکنندۀ هزارگان «٬» یا «,» آزاد است.` };
      return { ok: true, value: n };
    }
    case "bool":
      return { ok: true, value: v === true || v === "true" || v === "on" };
    case "select": {
      const s = clean(v, 40);
      if (!f.options?.some(([k]) => k === s)) return { ok: false, error: `«${f.label}» را برگزینید.` };
      return { ok: true, value: s };
    }
    case "image":
    case "file":
      return { ok: true, value: isUuid(v) ? v : null };
    case "images":
      return { ok: true, value: Array.isArray(v) ? [...new Set(v.filter(isUuid))].slice(0, 30) : [] };
    case "date": {
      const s = clean(v, 10);
      return { ok: true, value: /^\d{4}-\d{2}-\d{2}$/.test(s) ? s : null };
    }
    case "tags": {
      const list = (Array.isArray(v) ? v : typeof v === "string" ? v.split(/[,،]/) : []).map((t) => clean(t, 40)).filter(Boolean);
      return { ok: true, value: [...new Set(list)].slice(0, 12) };
    }
    case "specs": {
      const out: Record<string, string> = {};
      if (v && typeof v === "object") for (const k of SPEC_KEYS) { const s = clean((v as Record<string, unknown>)[k], 200); if (s) out[k] = s; }
      return { ok: true, value: JSON.stringify(out) };
    }
  }
}

function mediaIds(e: Entity, r: Row): string[] {
  const out: string[] = [];
  for (const f of fieldsOf(e)) {
    const v = r[f.name];
    if ((f.type === "image" || f.type === "file") && isUuid(v)) out.push(v);
    if (f.type === "images" && Array.isArray(v)) out.push(...v.filter(isUuid));
  }
  return out;
}

function present(r: Row): AdminRow {
  const out: AdminRow = { ...r, id: String(r.id) };
  for (const k of ["created_at", "updated_at", "published_at"]) if (k in out) out[k] = out[k] ? iso(out[k]) : "";
  if ("event_date" in out) out.event_date = day(out.event_date);
  return out;
}

export async function listRows(key: EntityKey): Promise<{ rows: AdminRow[]; media: Record<string, Media> }> {
  await assertAdmin();
  const e = ENTITIES[key];
  const d = await db();
  const order = key === "posts" ? "pinned desc, coalesce(published_at, created_at) desc" : "sort asc, created_at desc";
  const rows = (await d.query(`select * from ${e.table} order by ${order} limit 2000`)).map(present);
  const media = await mediaByIds(rows.map((r) => r.cover as string));
  return { rows, media: Object.fromEntries(media) };
}

export async function getRow(key: EntityKey, id: string): Promise<{ row: AdminRow; media: Record<string, Media> } | null> {
  await assertAdmin();
  if (!isUuid(id)) return null;
  const e = ENTITIES[key];
  const d = await db();
  const rows = await d.query(`select * from ${e.table} where id = $1`, [id]);
  if (!rows[0]) return null;
  const media = await mediaByIds(mediaIds(e, rows[0]));
  return { row: present(rows[0]), media: Object.fromEntries(media) };
}

async function freeSlug(e: Entity, wanted: string, id: string | null): Promise<string> {
  const d = await db();
  const base = wanted || randomCode(8, "abcdefghjkmnpqrstuvwxyz23456789");
  for (let i = 0; i < 40; i++) {
    const slug = i === 0 ? base : `${base.slice(0, 74)}-${i + 1}`;
    const hit = await d.query<{ id: string }>(`select id from ${e.table} where slug = $1`, [slug]);
    if (!hit[0] || String(hit[0].id) === id) return slug;
  }
  return `${base.slice(0, 60)}-${randomCode(6, "abcdefghjkmnpqrstuvwxyz23456789")}`;
}

export async function saveRow(key: EntityKey, input: Record<string, unknown>): Promise<Result<{ id: string; slug: string }>> {
  await assertAdmin();
  const e = ENTITIES[key];
  const id = isUuid(input.id) ? input.id : null;
  const fields = fieldsOf(e);
  const values: Record<string, unknown> = {};
  for (const f of fields) {
    const p = parse(f, input[f.name]);
    if (!p.ok) return { ok: false, error: p.error, field: f.name };
    values[f.name] = p.value;
  }
  values.slug = await freeSlug(e, (values.slug as string) || slugify(String(values.title_en || "")) || slugify(String(values.title_fa || "")), id);
  // a link is a full address, or a page of this site (a work that is sold in the shop: /shop/…)
  if (typeof values.link === "string" && values.link && !/^(https?:\/\/\S+|\/(?!\/)\S*)$/i.test(values.link)) return { ok: false, error: "پیوند باید با https:// آغاز شود، یا نشانی صفحه‌ای از همین سایت باشد (مثل ‎/shop/…).", field: "link" };
  // only printed books are counted
  if (key === "items" && values.kind !== "book") values.stock = null;

  const d = await db();
  const before = id ? (await d.query(`select * from ${e.table} where id = $1`, [id]))[0] : null;
  if (id && !before) return { ok: false, error: "این ردیف دیگر وجود ندارد." };

  if (key === "items" && before) {
    // the form carries the stock it was opened with: when the count was not touched, the stock as it is now
    // stays (orders placed while the form was open are not undone by saving a new price)
    if (typeof input.stock__was === "string") {
      const was = parse({ name: "stock", label: "", type: "int" } as Field, input.stock__was);
      if (was.ok && was.value === values.stock) values.stock = before.stock == null || values.kind !== "book" ? values.stock : Number(before.stock);
    }
    // a digital work that members hold, or that has parts, keeps a digital kind (it would leave their lists in the panel)
    if (isDigital(String(before.kind)) && !isDigital(String(values.kind))) {
      const held = await d.query<{ members: number; parts: number }>(
        "select (select count(*) from sinanegar_access where item_id = $1)::int as members, (select count(*) from sinanegar_parts where item_id = $1)::int as parts",
        [id],
      );
      const { members = 0, parts = 0 } = held[0] ?? {};
      if (members || parts)
        return {
          ok: false,
          error: `این اثر دیجیتال ${members ? `برای ${faNum(members)} عضو باز است` : ""}${members && parts ? " و " : ""}${parts ? `${faNum(parts)} بخش دارد` : ""}؛ نوع آن به کتاب چاپی یا خدمت برنمی‌گردد. برای کالای تازه، ردیفی تازه بسازید.`,
          field: "kind",
        };
    }
  }

  // only pictures and files that really exist (and are of the right kind) are attached
  const wanted = mediaIds(e, { ...values, specs: null });
  const known = await mediaByIds(wanted);
  for (const f of fields) {
    if (f.type === "image") values[f.name] = known.get(values[f.name] as string)?.kind === "image" ? values[f.name] : null;
    if (f.type === "file") values[f.name] = known.get(values[f.name] as string)?.kind === "file" ? values[f.name] : null;
    if (f.type === "images") values[f.name] = (values[f.name] as string[]).filter((m) => known.get(m)?.kind === "image");
  }

  const cols = fields.map((f) => f.name);
  const params = cols.map((c) => values[c]);
  const ph = fields.map((f, i) => `$${i + 1}${CAST[f.type] ?? ""}`);
  let saved: string;
  if (id) {
    const stamp = key === "posts" ? ", published_at = case when published and published_at is null then now() else published_at end" : "";
    await d.query(`update ${e.table} set ${cols.map((c, i) => `${c} = ${ph[i]}`).join(", ")}, updated_at = now() where id = $${cols.length + 1}`, [...params, id]);
    if (stamp) await d.query(`update ${e.table} set updated_at = updated_at${stamp} where id = $1`, [id]);
    saved = id;
  } else {
    const rows = await d.query<{ id: string }>(`insert into ${e.table} (${cols.join(", ")}) values (${ph.join(", ")}) returning id`, params);
    saved = String(rows[0].id);
    if (key === "posts") await d.query(`update ${e.table} set published_at = now() where id = $1 and published`, [saved]);
  }
  if (before) {
    const keep = new Set(mediaIds(e, { ...values, specs: null }));
    await removeMedia(mediaIds(e, before).filter((m) => !keep.has(m)));
  }
  return { ok: true, id: saved, slug: String(values.slug), message: "ذخیره شد." };
}

export async function deleteRow(key: EntityKey, id: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "شناسه نادرست است." };
  const e = ENTITIES[key];
  const d = await db();
  if (key === "items") {
    // a work on members' shelves is not deleted: it would vanish from «کتابخانۀ من» for good
    const held = await d.query<{ n: number }>("select count(*)::int as n from sinanegar_access where item_id = $1", [id]);
    const n = Number(held[0]?.n || 0);
    if (n)
      return {
        ok: false,
        error: `این اثر برای ${faNum(n)} عضو باز است و با پاک‌شدن از کتابخانۀ آنان نیز برداشته می‌شود. برای برداشتن از فروشگاه، «در سایت نمایش داده شود» را خاموش کنید؛ در کتابخانۀ اعضا می‌ماند.`,
      };
    // the stored files of a digital work go with it (its parts follow by cascade)
    await dropPartFiles(id);
  }
  const rows = await d.query(`delete from ${e.table} where id = $1 returning *`, [id]);
  if (rows[0]) await removeMedia(mediaIds(e, rows[0]));
  return { ok: true, message: "پاک شد." };
}

/** a list row's switch writes its own column only */
export async function setFlag(key: EntityKey, id: string, field: string, value: boolean): Promise<Result> {
  await assertAdmin();
  const e = ENTITIES[key];
  const f = fieldsOf(e).find((x) => x.name === field && x.type === "bool");
  if (!f || !isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  const stamp = key === "posts" && field === "published" ? ", published_at = case when $1::boolean and published_at is null then now() else published_at end" : "";
  await d.query(`update ${e.table} set ${f.name} = $1::boolean, updated_at = now()${stamp} where id = $2`, [value, id]);
  return { ok: true };
}
