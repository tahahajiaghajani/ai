"use server";

import { refresh, updateTag } from "next/cache";
import { assertAdmin } from "@/lib/admin-auth";
import { latinDigits } from "@/lib/i18n";
import { isUuid, mediaByIds, removeMedia } from "@/lib/media";
import { connectBot, disconnectBot, findChat, notifyView, sendTest, setChat, setNotifyFlags, type BotKind } from "@/lib/notify";
import { readSetting, writeSetting, type PhotoEntry, type ShopSettings } from "@/lib/settings";
import type { Result } from "@/lib/types";
import { PHOTOS } from "@/content/photos";
import { DOWN, EXPIRED, str } from "@/components/admin/orders/words";
import { BOT_NAMES, CAPTION_MAX, tidyContact, type BotState, type ContactState, type FrameInput, type ShopState } from "@/components/admin/settings/words";

/**
 * The settings of the site: contact details, the shop's switch, the photographs with their captions, and the
 * notifier bots. Contact, shop and photographs are read by the public pages under the `settings` tag, so each
 * of those changes updates it; every change redraws the page the manager is on.
 */

const guard = async (): Promise<boolean> => assertAdmin().then(() => true, () => false);

function published() {
  updateTag("settings");
  refresh();
}

const text = (form: FormData, name: string) => str(form.get(name));
const lines = (form: FormData, name: string, max: number) => text(form, name).replace(/\r\n?/g, "\n").trim().slice(0, max);

const LINK = /^https?:\/\/[^\s]+$/i;
const HANDLE = /^@?[A-Za-z0-9._]{2,60}$/;
const digits = (v: string) => latinDigits(v).replace(/\D/g, "").length;
const isPhone = (v: string) => /^[\d\s+().-]+$/.test(latinDigits(v)) && digits(v) >= 5 && digits(v) <= 15;

const BAD_PHONE = "شماره را با رقم بنویسید؛ مانند ۰۲۱۱۲۳۴۵۶۷۸.";
const BAD_HANDLE = "شناسه را تنها (مانند sinanegar) یا نشانی کامل را با https:// بنویسید.";

/** «تماس با ما»: every channel; an empty one is simply not drawn on the site */
export async function saveContact(_: ContactState, form: FormData): Promise<ContactState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const c = tidyContact({
    address: { fa: text(form, "address_fa"), en: text(form, "address_en") },
    landline: text(form, "landline"),
    mobile: text(form, "mobile"),
    email: text(form, "email"),
    instagram: text(form, "instagram"),
    telegram: text(form, "telegram"),
    bale: text(form, "bale"),
    whatsapp: text(form, "whatsapp"),
    hours: { fa: text(form, "hours_fa"), en: text(form, "hours_en") },
    map: text(form, "map"),
  });
  const refuse = (field: string, error: string): ContactState => ({ ok: false, error, field, typed: c, at });
  if (c.landline && !isPhone(c.landline)) return refuse("landline", BAD_PHONE);
  if (c.mobile && !isPhone(c.mobile)) return refuse("mobile", BAD_PHONE);
  if (c.email && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(c.email)) return refuse("email", "نشانی ایمیل درست نیست؛ چیزی مانند info@example.com باید باشد.");
  for (const k of ["instagram", "telegram", "bale"] as const) if (c[k] && !LINK.test(c[k]) && !HANDLE.test(c[k])) return refuse(k, BAD_HANDLE);
  if (c.whatsapp && !LINK.test(c.whatsapp) && !isPhone(c.whatsapp)) return refuse("whatsapp", "شمارۀ واتساپ را با رقم بنویسید (مانند ۰۹۱۲۱۲۳۴۵۶۷) یا پیوند کامل را با https:// بگذارید.");
  if (c.map && !LINK.test(c.map)) return refuse("map", "پیوند نقشه باید نشانی کاملی باشد که با https:// آغاز می‌شود.");
  try {
    await writeSetting("contact", c);
  } catch {
    return { ok: false, error: DOWN, typed: c, at };
  }
  published();
  return { ok: true, message: "راه‌های تماس ذخیره شد.", saved: c, at };
}

/** whether the shop takes orders, and the sentence shown while it does not */
export async function saveShop(_: ShopState, form: FormData): Promise<ShopState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const s: ShopSettings = { open: form.get("open") === "on", note: { fa: lines(form, "note_fa", 400), en: lines(form, "note_en", 400) } };
  try {
    await writeSetting("shop", s);
  } catch {
    return { ok: false, error: DOWN, typed: s, at };
  }
  published();
  return { ok: true, message: s.open ? "ذخیره شد؛ ثبت سفارش باز است." : "ذخیره شد؛ ثبت سفارش بسته است.", saved: s, at };
}

const caption = (v: unknown) => str(v).replace(/\s+/g, " ").trim().slice(0, CAPTION_MAX);

/**
 * «قاب‌ها و عکس‌ها»: the whole list in the manager's order. A built-in picture is never lost: one that is
 * missing from the list comes back at its end, out of the album. A picture that was replaced or deleted
 * leaves the store too.
 */
export async function savePhotos(list: FrameInput[]): Promise<Result> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  if (!Array.isArray(list) || list.length > 200) return { ok: false, error: "فهرست قاب‌ها خوانده نشد. صفحه را تازه کنید و دوباره بیازمایید." };
  const seeds = new Set<string>();
  const next: PhotoEntry[] = [];
  for (const e of list) {
    const seed = typeof e?.seed === "string" && Object.hasOwn(PHOTOS, e.seed) ? e.seed : undefined;
    const media = isUuid(e?.media) ? e.media : undefined;
    if (!seed && !media) return { ok: false, error: "قابی بی‌تصویر مانده است؛ برایش تصویری بگذارید یا آن را پاک کنید." };
    if (seed) {
      if (seeds.has(seed)) continue;
      seeds.add(seed);
    }
    next.push({ ...(seed ? { seed } : {}), ...(media ? { media } : {}), fa: caption(e.fa), en: caption(e.en), ...(e.hidden === true ? { hidden: true } : {}) });
  }
  for (const k of Object.keys(PHOTOS)) if (!seeds.has(k)) next.push({ seed: k, fa: PHOTOS[k].caption.fa, en: PHOTOS[k].caption.en, hidden: true });
  try {
    const wanted = next.flatMap((e) => (e.media ? [e.media] : []));
    const found = await mediaByIds(wanted);
    if (wanted.some((id) => found.get(id)?.kind !== "image")) return { ok: false, error: "یکی از تصویرها در دست نیست؛ آن را دوباره بارگذاری کنید." };
    const before = await readSetting("photos");
    await writeSetting("photos", { list: next });
    const keep = new Set(wanted);
    await removeMedia((before?.list ?? []).flatMap((e) => (e.media && !keep.has(e.media) ? [e.media] : []))).catch(() => undefined);
  } catch {
    return { ok: false, error: DOWN };
  }
  published();
  return { ok: true, message: "قاب‌ها ذخیره شد." };
}

// ───────── the notifier bots (none of the library's functions checks the manager: these do) ─────────

const kindOf = (v: unknown): BotKind | null => (v === "telegram" || v === "bale" ? v : null);
const UNKNOWN = "این پیام‌رسان شناخته نشد. صفحه را تازه کنید.";

/**
 * The steps of one bot's card, as a form (so each works as a plain post too): `op` is connect (with `token`),
 * find (the chat that last wrote to the bot), chat (a numeric id typed by hand) or test.
 */
export async function botStep(_: BotState, form: FormData): Promise<BotState> {
  const at = Date.now();
  const op = str(form.get("op"));
  if (!(await guard())) return { ok: false, error: EXPIRED, at, op };
  const kind = kindOf(form.get("kind"));
  if (!kind) return { ok: false, error: UNKNOWN, at, op };
  const name = BOT_NAMES[kind];
  try {
    let res: Result;
    if (op === "connect") {
      const r = await connectBot(kind, str(form.get("token")));
      res = r.ok ? { ok: true, message: `ربات ${r.name || name} شناخته شد. اکنون از حساب یا گروهی که باید پیام‌ها را بگیرد، پیامی برایش بفرستید.` } : { ...r, field: "token" };
    } else if (op === "find") {
      const r = await findChat(kind);
      res = r.ok ? { ok: true, message: `گفت‌وگوی «${r.title}» برگزیده شد. با یک پیام آزمایشی از درستی‌اش مطمئن شوید.` } : r;
    } else if (op === "chat") {
      const ok = await setChat(kind, latinDigits(str(form.get("chat"))).replace(/[\s‎‏]/g, ""));
      res = ok ? { ok: true, message: "شناسۀ گفت‌وگو ثبت شد. با یک پیام آزمایشی از درستی‌اش مطمئن شوید." } : { ok: false, error: "شناسۀ گفت‌وگو عددی است؛ مانند 123456789 (شناسۀ گروه با خط تیره آغاز می‌شود).", field: "chat" };
    } else if (op === "test") {
      const r = await sendTest(kind);
      res = r.ok ? { ok: true, message: `پیام آزمایشی به ${name} سپرده شد؛ گفت‌وگو را نگاه کنید.` } : r;
    } else res = { ok: false, error: UNKNOWN };
    if (res.ok) refresh();
    return { ...res, at, op };
  } catch {
    return { ok: false, error: DOWN, at, op };
  }
}

/** the bot is forgotten: its token, its chat, everything */
export async function dropBot(kind: BotKind): Promise<Result> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  const k = kindOf(kind);
  if (!k) return { ok: false, error: UNKNOWN };
  try {
    await disconnectBot(k);
  } catch {
    return { ok: false, error: DOWN };
  }
  refresh();
  return { ok: true, message: `ربات ${BOT_NAMES[k]} جدا شد.` };
}

/**
 * One switch of the bots page: `telegram` / `bale` pause or resume a bot, `orders` / `requests` say what is
 * sent. The library stores the four together, so the other three are read first and kept.
 */
export async function setNotifySwitch(which: "telegram" | "bale" | "orders" | "requests", on: boolean): Promise<Result> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  if (!["telegram", "bale", "orders", "requests"].includes(which)) return { ok: false, error: UNKNOWN };
  try {
    const v = await notifyView();
    const bot = kindOf(which);
    if (bot && on && !(v[bot].connected && v[bot].chat)) return { ok: false, error: "نخست ربات را وصل کنید و گفت‌وگو را برگزینید." };
    await setNotifyFlags({ orders: v.orders, requests: v.requests, telegram: v.telegram.on, bale: v.bale.on, [which]: on === true });
  } catch {
    return { ok: false, error: DOWN };
  }
  refresh();
  return { ok: true };
}
