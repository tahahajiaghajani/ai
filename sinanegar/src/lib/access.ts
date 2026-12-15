import "server-only";
import { db, iso, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import type { L, Lang } from "@/lib/i18n";
import { isUuid } from "@/lib/media";
import { DIGITAL_KINDS, isDigital, type ItemKind, type OrderLine, type Result } from "@/lib/types";

/**
 * Who may open which digital work. A work is opened for a member in one of three ways: the manager opens it in
 * the panel («اعضا»), the manager opens the digital lines of a member's order with one button, or — when the
 * work is free (price 0) — the member takes it into their own library. Closing it again is the manager's alone.
 */
export type AccessSource = "admin" | "order" | "free";

export async function accessSet(memberId: string): Promise<Set<string>> {
  if (!isUuid(memberId)) return new Set();
  const d = await db();
  const rows = await d.query<{ item_id: string }>("select item_id from sinanegar_access where member_id = $1", [memberId]);
  return new Set(rows.map((r) => String(r.item_id)));
}

export async function hasAccess(memberId: string, itemId: string): Promise<boolean> {
  if (!isUuid(memberId) || !isUuid(itemId)) return false;
  const d = await db();
  return (await d.query("select 1 from sinanegar_access where member_id = $1 and item_id = $2", [memberId, itemId])).length > 0;
}

/** a member takes a free digital work (published, price 0) into their library */
export async function claimFree(memberId: string, itemId: string, lang: Lang): Promise<Result> {
  const fa = lang === "fa";
  if (!isUuid(memberId) || !isUuid(itemId)) return { ok: false, error: fa ? "درخواست نادرست است." : "Invalid request." };
  const d = await db();
  const rows = await d.query("select kind, price from sinanegar_items where id = $1 and published", [itemId]);
  const it = rows[0];
  if (!it || !isDigital(String(it.kind)) || it.price == null || Number(it.price) !== 0) return { ok: false, error: fa ? "این اثر رایگان نیست." : "This work is not free." };
  await d.query("insert into sinanegar_access (member_id, item_id, source) values ($1, $2, 'free') on conflict do nothing", [memberId, itemId]);
  return { ok: true, message: fa ? "به کتابخانۀ شما افزوده شد." : "Added to your library." };
}

// ───────── the panel ─────────

export type Grant = { itemId: string; source: AccessSource; orderId: string | null; createdAt: string };

/** what is open for one member */
export async function adminGrants(memberId: string): Promise<Grant[]> {
  await assertAdmin();
  if (!isUuid(memberId)) return [];
  const d = await db();
  const rows = await d.query("select * from sinanegar_access where member_id = $1 order by created_at desc", [memberId]);
  return rows.map((r) => ({ itemId: String(r.item_id), source: r.source as AccessSource, orderId: r.order_id ? String(r.order_id) : null, createdAt: iso(r.created_at) }));
}

/** the manager opens a digital work for a member, or closes it again */
export async function adminSetAccess(memberId: string, itemId: string, open: boolean): Promise<Result> {
  await assertAdmin();
  if (!isUuid(memberId) || !isUuid(itemId)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  if (!open) {
    await d.query("delete from sinanegar_access where member_id = $1 and item_id = $2", [memberId, itemId]);
    return { ok: true, message: "بسته شد." };
  }
  const item = (await d.query("select kind from sinanegar_items where id = $1", [itemId]))[0];
  if (!item || !isDigital(String(item.kind))) return { ok: false, error: "تنها اثر دیجیتال را می‌توان برای عضو باز کرد." };
  if (!(await d.query("select 1 from sinanegar_members where id = $1", [memberId])).length) return { ok: false, error: "این عضو دیگر وجود ندارد." };
  await d.query("insert into sinanegar_access (member_id, item_id, source) values ($1, $2, 'admin') on conflict do nothing", [memberId, itemId]);
  return { ok: true, message: "باز شد." };
}

/** one button on an order: every digital work in it is opened for the member who placed it */
export async function adminOpenOrder(orderId: string): Promise<Result<{ opened: number }>> {
  await assertAdmin();
  if (!isUuid(orderId)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  const o = (await d.query("select id, member_id, lines, status from sinanegar_orders where id = $1", [orderId]))[0];
  if (!o) return { ok: false, error: "سفارش پیدا نشد." };
  if (!o.member_id) return { ok: false, error: "این سفارش بدون عضویت ثبت شده است؛ اثر را از صفحۀ خودِ عضو باز کنید." };
  if (o.status === "cancelled") return { ok: false, error: "این سفارش لغو شده است." };
  const ids = ((o.lines as OrderLine[]) || []).filter((x) => isDigital(x.kind)).map((x) => x.id).filter(isUuid);
  if (!ids.length) return { ok: false, error: "در این سفارش اثر دیجیتالی نیست." };
  const rows = await d.query(
    `insert into sinanegar_access (member_id, item_id, source, order_id)
     select $1, i.id, 'order', $2 from sinanegar_items i where i.id = any($3::uuid[]) and i.kind = any($4::text[])
     on conflict (member_id, item_id) do nothing returning item_id`,
    [o.member_id, o.id, ids, [...DIGITAL_KINDS]],
  );
  return { ok: true, opened: rows.length, message: rows.length ? "آثار دیجیتال این سفارش برای عضو باز شد." : "این آثار پیش‌تر برای عضو باز بوده است." };
}

export type DigitalRow = { id: string; kind: ItemKind; slug: string; title: L; published: boolean; price: number | null; parts: number; members: number };

/** every digital work of the shop (published or not), with how many parts it has and how many members hold it */
export async function adminDigitalItems(): Promise<DigitalRow[]> {
  await assertAdmin();
  const d = await db();
  const rows = await d.query(
    `select i.id, i.kind, i.slug, i.title_fa, i.title_en, i.published, i.price,
       (select count(*) from sinanegar_parts p where p.item_id = i.id) as parts,
       (select count(*) from sinanegar_access a where a.item_id = i.id) as members
     from sinanegar_items i where i.kind = any($1::text[]) order by i.sort asc, i.created_at desc limit 2000`,
    [[...DIGITAL_KINDS]],
  );
  return rows.map((r: Row) => ({
    id: String(r.id),
    kind: r.kind as ItemKind,
    slug: String(r.slug),
    title: { fa: String(r.title_fa), en: String(r.title_en || "") },
    published: !!r.published,
    price: r.price == null ? null : Number(r.price),
    parts: Number(r.parts || 0),
    members: Number(r.members || 0),
  }));
}

export type Holder = { id: string; name: string; phone: string; source: AccessSource; createdAt: string };

/** the members one work is open for */
export async function adminHolders(itemId: string): Promise<Holder[]> {
  await assertAdmin();
  if (!isUuid(itemId)) return [];
  const d = await db();
  const rows = await d.query(
    `select m.id, m.name, m.phone, a.source, a.created_at from sinanegar_access a join sinanegar_members m on m.id = a.member_id
     where a.item_id = $1 order by a.created_at desc limit 1000`,
    [itemId],
  );
  return rows.map((r) => ({ id: String(r.id), name: String(r.name), phone: String(r.phone), source: r.source as AccessSource, createdAt: iso(r.created_at) }));
}
