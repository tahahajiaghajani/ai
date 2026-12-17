import { latinDigits, type Lang } from "@/lib/i18n";
import type { Contact } from "@/lib/types";

/**
 * The contact channels as the pages show them. A channel the manager has not filled in is simply absent — no
 * empty title is ever drawn. Usernames may be typed with or without «@» or as a full address.
 */
export type ChannelKey = "address" | "landline" | "mobile" | "email" | "instagram" | "telegram" | "bale" | "whatsapp" | "hours";
export type Channel = { key: ChannelKey; label: string; text: string; href?: string; ltr?: boolean };

const LABELS: Record<ChannelKey, { fa: string; en: string }> = {
  address: { fa: "نشانی", en: "Address" },
  landline: { fa: "تلفن", en: "Telephone" },
  mobile: { fa: "همراه", en: "Mobile" },
  email: { fa: "ایمیل", en: "Email" },
  instagram: { fa: "اینستاگرام", en: "Instagram" },
  telegram: { fa: "تلگرام", en: "Telegram" },
  bale: { fa: "بله", en: "Bale" },
  whatsapp: { fa: "واتساپ", en: "WhatsApp" },
  hours: { fa: "ساعت کار", en: "Hours" },
};

const user = (v: string) =>
  v
    .trim()
    .replace(/^https?:\/\/[^/]+\//i, "")
    .replace(/^@/, "")
    .replace(/[/?#].*$/, "");

/** digits with the country code, for tel: and wa.me links */
function intl(v: string): string {
  let s = latinDigits(v).replace(/[^\d+]/g, "");
  if (s.startsWith("00")) s = `+${s.slice(2)}`;
  if (s.startsWith("0")) s = `+98${s.slice(1)}`;
  if (!s.startsWith("+")) s = `+${s}`;
  return s;
}

/** a full address whose path is not a plain handle: an invite link (t.me/+…, t.me/joinchat/…), a group, a post */
const notHandle = (raw: string) => /^https?:\/\/[^/]+\/(\+|joinchat\/|[^/?#]+\/[^/?#])/i.test(raw);

function social(v: string, base: string, label: string): { text: string; href: string; ltr: boolean } | null {
  const raw = v.trim();
  if (!raw) return null;
  const link = /^https?:\/\//i.test(raw);
  // an invite link has no name to show: the channel's own label stands in for «@+AbCd…»
  if (link && notHandle(raw)) return { text: label, href: raw, ltr: false };
  const name = user(raw);
  if (!name) return null;
  return { text: `@${name}`, href: link ? raw : `${base}${name}`, ltr: true };
}

export function channels(c: Contact, lang: Lang): Channel[] {
  const out: Channel[] = [];
  const add = (key: ChannelKey, text: string, href?: string, ltr?: boolean) => {
    if (text.trim()) out.push({ key, label: LABELS[key][lang], text: text.trim(), href, ltr });
  };
  const address = lang === "en" && c.address.en.trim() ? c.address.en : c.address.fa;
  add("address", address, /^https?:\/\//i.test(c.map.trim()) ? c.map.trim() : undefined);
  if (c.landline.trim()) add("landline", c.landline, `tel:${intl(c.landline)}`, true);
  if (c.mobile.trim()) add("mobile", c.mobile, `tel:${intl(c.mobile)}`, true);
  if (c.email.trim()) add("email", c.email, `mailto:${c.email.trim()}`, true);
  const page = (key: ChannelKey) => (lang === "fa" ? `صفحۀ ${LABELS[key].fa}` : `${LABELS[key].en} page`);
  const ig = social(c.instagram, "https://instagram.com/", page("instagram"));
  if (ig) add("instagram", ig.text, ig.href, ig.ltr);
  const tg = social(c.telegram, "https://t.me/", lang === "fa" ? "پیوستن در تلگرام" : "Join on Telegram");
  if (tg) add("telegram", tg.text, tg.href, tg.ltr);
  const bl = social(c.bale, "https://ble.ir/", lang === "fa" ? "پیوستن در بله" : "Join on Bale");
  if (bl) add("bale", bl.text, bl.href, bl.ltr);
  if (c.whatsapp.trim()) {
    const raw = c.whatsapp.trim();
    if (/^https?:\/\//i.test(raw)) add("whatsapp", lang === "fa" ? "گفت‌وگو در واتساپ" : "Chat on WhatsApp", raw);
    else add("whatsapp", raw, `https://wa.me/${intl(raw).slice(1)}`, true);
  }
  add("hours", lang === "en" && c.hours.en.trim() ? c.hours.en : c.hours.fa);
  return out;
}
