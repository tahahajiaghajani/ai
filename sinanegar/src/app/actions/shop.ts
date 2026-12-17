"use server";

import { updateTag } from "next/cache";
import { after } from "next/server";
import { COPY } from "@/content/copy";
import { getItems } from "@/lib/data";
import { hasDb } from "@/lib/db";
import { blocked, failed, guarded, overLimit, type TryRule } from "@/lib/guard";
import { latinDigits, phone, type L, type Lang } from "@/lib/i18n";
import { currentMember } from "@/lib/members";
import { notifyManager } from "@/lib/notify";
import { orderMessage, placeOrder, traceOrder, type OrderTrace } from "@/lib/orders";

/**
 * The shop's three questions: register this basket as an order, who is ordering (to fill the form in for a
 * member), and where an order stands. Prices, stock and the member are decided on the server — the browser sends
 * item ids and quantities only (see lib/orders.ts).
 */

const EMAIL = /^[^\s@]{1,64}@[^\s@]{1,190}\.[^\s@]{2,24}$/;
const langOf = (form: FormData): Lang => (form.get("lang") === "en" ? "en" : "fa");
/** one line of typed text: no control characters, no runs of spaces */
const text = (form: FormData, key: string, max: number): string => {
  const v = form.get(key);
  return typeof v === "string" ? v.replace(/[\u0000-\u001f\u007f]/g, " ").replace(/\s+/g, " ").trim().slice(0, max) : "";
};
/** several lines (the note): line breaks are kept */
const lines = (form: FormData, key: string, max: number): string => {
  const v = form.get(key);
  return typeof v === "string" ? v.replace(/\r\n?/g, "\n").replace(/[\u0000-\u0009\u000b-\u001f\u007f]/g, " ").trim().slice(0, max) : "";
};

function basket(form: FormData): { id: string; qty: number }[] {
  try {
    const v = JSON.parse(String(form.get("lines") || "[]"));
    if (!Array.isArray(v)) return [];
    return v.slice(0, 40).flatMap((x) => (x && typeof x.id === "string" && Number.isFinite(Number(x.qty)) ? [{ id: x.id as string, qty: Number(x.qty) }] : []));
  } catch {
    return [];
  }
}

/** what the receipt prints */
export type Receipt = { code: string; total: number; quoted: number; member: boolean; digital: boolean; lines: { title: L; qty: number; price: number | null }[] };
export type OrderState = { error?: string; field?: string; done?: Receipt } | null;

/** six orders an hour per visitor; an order refused (sold out, closed shop…) is not counted */
const ORDERS: TryRule = { scope: "order", perVisitor: 6, windowSec: 3600 };

export async function placeOrderAction(_prev: OrderState, form: FormData): Promise<OrderState> {
  const lang = langOf(form);
  const c = COPY[lang];
  if (!hasDb()) return { error: c.common.noDb };
  if (guarded(form)) return { error: c.account.again };

  const wanted = basket(form);
  const name = text(form, "name", 80);
  const mobile = phone(latinDigits(text(form, "phone", 30)));
  const email = text(form, "email", 254);
  const address = text(form, "address", 600);
  const postal = latinDigits(text(form, "postal", 20));
  // a printed book has to be sent somewhere (the catalogue is the cached one; the order itself reads the database)
  const books = new Set((await getItems()).filter((i) => i.kind === "book").map((i) => i.id));
  if (name.length < 2) return { error: c.cart.errName, field: "name" };
  if (!mobile) return { error: c.cart.errPhone, field: "phone" };
  if (email && !EMAIL.test(email)) return { error: c.cart.errEmail, field: "email" };
  if (wanted.some((l) => books.has(l.id)) && address.length < 8) return { error: c.cart.errAddress, field: "address" };

  if (await blocked(ORDERS)) return { error: c.common.tooManyHour };
  // who orders is read from the session, never from the form
  const member = await currentMember();
  const r = await placeOrder({ lines: wanted, name, phone: mobile, email, address, postal, note: lines(form, "note", 1000), lang, memberId: member?.id ?? null });
  if (!r.ok) return { error: r.error, field: r.field };
  await failed(ORDERS);
  const order = r.order;
  // the stock it took is shown by the cached shop pages («تمام شده» once the last copy is ordered)
  if (order.lines.some((l) => l.counted)) updateTag("shop");
  after(() => notifyManager("order", orderMessage(order)));
  return {
    done: {
      code: r.code,
      total: order.total,
      quoted: order.quoted,
      member: !!order.memberId,
      digital: order.lines.some((l) => l.kind !== "book" && l.kind !== "service"),
      lines: order.lines.map((l) => ({ title: l.title, qty: l.qty, price: l.price })),
    },
  };
}

/** for the order form: the signed-in member's own details, or null */
export async function whoAmIAction(): Promise<{ name: string; phone: string; email: string } | null> {
  const m = await currentMember();
  return m ? { name: m.name, phone: m.phone, email: m.email } : null;
}

export type TrackState = { error?: string; code?: string; phone?: string; trace?: OrderTrace } | null;

export async function trackAction(_prev: TrackState, form: FormData): Promise<TrackState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const typed = { code: text(form, "code", 20), phone: text(form, "phone", 30) };
  if (!hasDb()) return { error: c.common.noDb, ...typed };
  if (await overLimit("track", 20, 600)) return { error: c.common.tooMany, ...typed };
  // «sn-ab12cd», «AB12CD» and «SN AB12CD» all name the same order
  const bare = latinDigits(typed.code).toUpperCase().replace(/[^A-Z0-9]/g, "").replace(/^SN/, "");
  const mobile = phone(latinDigits(typed.phone));
  if (!bare || !mobile) return { error: c.track.notFound, ...typed };
  try {
    const trace = await traceOrder(`SN-${bare}`, mobile);
    return trace ? { trace, ...typed } : { error: c.track.notFound, ...typed };
  } catch {
    return { error: c.track.notFound, ...typed };
  }
}
