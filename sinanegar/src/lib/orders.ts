import "server-only";
import { db, iso, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import { randomCode } from "@/lib/crypto";
import { env } from "@/lib/env";
import { faNum, grouped, type Lang } from "@/lib/i18n";
import { isUuid } from "@/lib/media";
import { isDigital, ORDER_STATUSES, type OrderLine, type OrderStatus, type Result } from "@/lib/types";

/**
 * Orders are registered, not paid: the visitor fills a basket, leaves a name and a phone number, and the manager
 * calls back. Prices and stock are read from the database at that moment — nothing the browser sends about them
 * is believed — and stock (where counted) is taken inside the same transaction.
 * A digital work is ordered once and only by a signed-in member: the order carries the member, and when the
 * manager has settled it the work is opened in that member's library (src/lib/access.ts).
 */
export type Order = {
  id: string;
  code: string;
  status: OrderStatus;
  name: string;
  phone: string;
  email: string;
  address: string;
  postal: string;
  note: string;
  lines: OrderLine[];
  total: number;
  quoted: number;
  lang: Lang;
  adminNote: string;
  /** the member who placed it while signed in; null for a guest */
  memberId: string | null;
  createdAt: string;
  updatedAt: string;
};

export type OrderInput = { lines: { id: string; qty: number }[]; name: string; phone: string; email: string; address: string; postal: string; note: string; lang: Lang; memberId?: string | null };

function toOrder(r: Row): Order {
  return {
    id: String(r.id),
    code: String(r.code),
    status: r.status as OrderStatus,
    name: String(r.name),
    phone: String(r.phone),
    email: String(r.email),
    address: String(r.address),
    postal: String(r.postal),
    note: String(r.note),
    lines: (r.lines as OrderLine[]) || [],
    total: Number(r.total),
    quoted: Number(r.quoted),
    lang: r.lang === "en" ? "en" : "fa",
    adminNote: String(r.admin_note),
    memberId: r.member_id ? String(r.member_id) : null,
    createdAt: iso(r.created_at),
    updatedAt: iso(r.updated_at),
  };
}

const CEILING = 2_000_000_000;

export async function placeOrder(input: OrderInput): Promise<Result<{ code: string; order: Order }>> {
  const fa = input.lang === "fa";
  const wanted = new Map<string, number>();
  for (const line of input.lines) {
    if (!isUuid(line.id)) continue;
    const qty = Math.floor(Number(line.qty));
    if (!(qty >= 1 && qty <= 99)) continue;
    wanted.set(line.id, Math.min(99, (wanted.get(line.id) || 0) + qty));
  }
  if (!wanted.size || wanted.size > 40) return { ok: false, error: fa ? "سبد شما خالی است." : "Your basket is empty." };

  const d = await db();
  try {
    return await d.tx(async (t) => {
      const rows = await t.query("select * from sinanegar_items where id = any($1::uuid[]) and published for update", [[...wanted.keys()]]);
      if (rows.length !== wanted.size) return { ok: false as const, error: fa ? "یکی از اقلام سبد دیگر در فروشگاه نیست. سبد را بازبینی کنید." : "An item in your basket is no longer available. Please review it." };
      const lines: OrderLine[] = [];
      let total = 0;
      let quoted = 0;
      const member = isUuid(input.memberId) ? input.memberId : null;
      const digital = rows.filter((r) => isDigital(String(r.kind)));
      if (digital.length && !member) return { ok: false as const, error: fa ? "برای سفارش اثر دیجیتال، نخست وارد شوید یا عضو شوید تا اثر در کتابخانۀ شما باز شود." : "To order a digital work, please sign in or join first, so it can be opened in your library." };
      if (digital.length) {
        const owned = await t.query<{ item_id: string }>("select item_id from sinanegar_access where member_id = $1 and item_id = any($2::uuid[])", [member, digital.map((r) => r.id)]);
        const hit = digital.find((r) => owned.some((x) => String(x.item_id) === String(r.id)));
        if (hit) return { ok: false as const, error: fa ? `«${hit.title_fa}» هم‌اکنون در کتابخانۀ شماست؛ آن را از سبد بردارید.` : `“${hit.title_en || hit.title_fa}” is already in your library; please remove it from the basket.` };
      }
      for (const r of rows) {
        // a digital work is one copy, whatever the browser asked for
        const qty = isDigital(String(r.kind)) ? 1 : wanted.get(String(r.id))!;
        const title = { fa: String(r.title_fa), en: String(r.title_en || "") };
        if (r.stock != null && Number(r.stock) < qty) {
          const left = Number(r.stock);
          return {
            ok: false as const,
            error: fa
              ? left > 0 ? `از «${title.fa}» تنها ${faNum(left)} نسخه مانده است.` : `«${title.fa}» تمام شده است.`
              : left > 0 ? `Only ${left} of “${title.en || title.fa}” left.` : `“${title.en || title.fa}” is out of stock.`,
          };
        }
        const price = r.price == null ? null : Number(r.price);
        if (price == null) quoted += 1;
        else total += price * qty;
        lines.push({ id: String(r.id), kind: r.kind as OrderLine["kind"], slug: String(r.slug), title, qty, price });
      }
      if (total > CEILING) return { ok: false as const, error: fa ? "جمع سفارش بیش از اندازه است؛ لطفاً با ما تماس بگیرید." : "The order total is too large; please contact us." };
      for (const line of lines) await t.query("update sinanegar_items set stock = stock - $1::int where id = $2 and stock is not null", [line.qty, line.id]);
      for (let attempt = 0; attempt < 6; attempt++) {
        const code = `SN-${randomCode(6)}`;
        const ins = await t.query(
          `insert into sinanegar_orders (code, name, phone, email, address, postal, note, lines, total, quoted, lang, member_id)
           values ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10, $11, $12) on conflict (code) do nothing returning *`,
          [code, input.name, input.phone, input.email, input.address, input.postal, input.note, JSON.stringify(lines), total, quoted, input.lang, member],
        );
        if (ins[0]) return { ok: true as const, code, order: toOrder(ins[0]) };
      }
      throw new Error("no_code");
    });
  } catch (e) {
    console.error("[sinanegar] order:", e instanceof Error ? e.message : e);
    return { ok: false, error: fa ? "ثبت سفارش انجام نشد. کمی بعد دوباره بیازمایید." : "The order could not be registered. Please try again shortly." };
  }
}

/** what a customer sees when following an order: never the address or the manager's note */
export type OrderTrace = { code: string; status: OrderStatus; createdAt: string; lines: OrderLine[]; total: number; quoted: number };

export async function traceOrder(code: string, phone: string): Promise<OrderTrace | null> {
  const d = await db();
  const rows = await d.query("select * from sinanegar_orders where code = $1 and phone = $2", [code, phone]);
  if (!rows[0]) return null;
  const o = toOrder(rows[0]);
  return { code: o.code, status: o.status, createdAt: o.createdAt, lines: o.lines, total: o.total, quoted: o.quoted };
}

/** the customer's own orders, newest first (for «حساب من») */
export async function memberOrders(memberId: string): Promise<OrderTrace[]> {
  if (!isUuid(memberId)) return [];
  const d = await db();
  const rows = await d.query("select * from sinanegar_orders where member_id = $1 order by created_at desc limit 100", [memberId]);
  return rows.map(toOrder).map((o) => ({ code: o.code, status: o.status, createdAt: o.createdAt, lines: o.lines, total: o.total, quoted: o.quoted }));
}

export function orderMessage(o: Order): string {
  const out = [`🧾 سفارش تازه — ${o.code}`, `نام: ${o.name}`, `تلفن: ${o.phone}`];
  if (o.email) out.push(`ایمیل: ${o.email}`);
  if (o.memberId) out.push("عضو سایت");
  out.push("");
  for (const x of o.lines) out.push(`• ${x.title.fa}${isDigital(x.kind) ? " (دیجیتال)" : ""} × ${faNum(x.qty)}${x.price == null ? " — قیمت پس از بررسی" : x.price === 0 ? " — رایگان" : ` — ${grouped(x.price * x.qty, "fa")} تومان`}`);
  out.push(`جمع: ${grouped(o.total, "fa")} تومان${o.quoted ? ` (+ ${faNum(o.quoted)} قلم با قیمت توافقی)` : ""}`);
  if (o.address) out.push("", `نشانی: ${o.address}${o.postal ? ` — کد پستی ${o.postal}` : ""}`);
  if (o.note) out.push(`توضیح: ${o.note}`);
  out.push("", `${env.siteUrl}/admin/orders/${o.id}`);
  return out.join("\n");
}

// ───────── the panel ─────────

export async function adminOrders(status?: string): Promise<Order[]> {
  await assertAdmin();
  const d = await db();
  const ok = (ORDER_STATUSES as readonly string[]).includes(status || "");
  const rows = ok
    ? await d.query("select * from sinanegar_orders where status = $1 order by created_at desc limit 500", [status])
    : await d.query("select * from sinanegar_orders order by created_at desc limit 500");
  return rows.map(toOrder);
}

/** the orders of one member, for the member's page in the panel */
export async function adminOrdersOf(memberId: string): Promise<Order[]> {
  await assertAdmin();
  if (!isUuid(memberId)) return [];
  const d = await db();
  return (await d.query("select * from sinanegar_orders where member_id = $1 order by created_at desc limit 200", [memberId])).map(toOrder);
}

export async function adminOrder(id: string): Promise<Order | null> {
  await assertAdmin();
  if (!isUuid(id)) return null;
  const d = await db();
  const rows = await d.query("select * from sinanegar_orders where id = $1", [id]);
  return rows[0] ? toOrder(rows[0]) : null;
}

/** cancelling gives counted stock back (once); un-cancelling takes it again when there is enough */
export async function setOrderStatus(id: string, status: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id) || !(ORDER_STATUSES as readonly string[]).includes(status)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  return d.tx(async (t) => {
    const rows = await t.query("select * from sinanegar_orders where id = $1 for update", [id]);
    if (!rows[0]) return { ok: false as const, error: "سفارش پیدا نشد." };
    const o = toOrder(rows[0]);
    if (o.status === status) return { ok: true as const };
    const delta = status === "cancelled" ? 1 : o.status === "cancelled" ? -1 : 0;
    if (delta !== 0) {
      for (const line of o.lines) {
        if (delta < 0) {
          const s = await t.query<{ stock: number | null; title_fa: string }>("select stock, title_fa from sinanegar_items where id = $1 for update", [line.id]);
          if (s[0] && s[0].stock != null && Number(s[0].stock) < line.qty) return { ok: false as const, error: `موجودی «${s[0].title_fa}» برای بازگرداندن این سفارش کافی نیست.` };
        }
        await t.query("update sinanegar_items set stock = stock + $1::int where id = $2 and stock is not null", [delta * line.qty, line.id]);
      }
    }
    await t.query("update sinanegar_orders set status = $1, updated_at = now() where id = $2", [status, id]);
    return { ok: true as const, message: "وضعیت سفارش ثبت شد." };
  });
}

export async function setOrderNote(id: string, note: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  await d.query("update sinanegar_orders set admin_note = $1, updated_at = now() where id = $2", [note.slice(0, 4000), id]);
  return { ok: true, message: "یادداشت ذخیره شد." };
}
