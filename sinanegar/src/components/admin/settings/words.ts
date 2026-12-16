import type { BotKind } from "@/lib/notify";
import type { ShopSettings } from "@/lib/settings";
import type { Contact, Pic, Result } from "@/lib/types";

/**
 * Shapes and small words that the settings pages share with their actions (a "use server" file exports nothing
 * but actions, so the shapes live here; no server import, client components read this file too).
 */

/** `at` changes with every answer; a refusal carries back what was typed, for a form posted as a plain page */
export type ContactState = ({ ok: true; message: string; saved: Contact; at: number } | { ok: false; error: string; field?: string; typed?: Contact; at: number }) | null;
export type ShopState = ({ ok: true; message: string; saved: ShopSettings; at: number } | { ok: false; error: string; field?: string; typed?: ShopSettings; at: number }) | null;

/** what a bot's card was last told: the answer of connecting, finding the chat, or the test message */
export type BotState = (Result & { at: number; op: string }) | null;

/**
 * One photograph as the editor holds it. `seed` names a built-in picture (p04 … p13) and `media` an uploaded one
 * that stands in its place; an entry the manager added has only `media`. `key` is the editor's own handle.
 */
export type Frame = { key: string; seed?: string; media?: string; pic: Pic | null; fa: string; en: string; hidden: boolean; inBook: boolean };
/** what the editor sends back: nothing about the picture but its names */
export type FrameInput = { seed?: string; media?: string; fa: string; en: string; hidden?: boolean };

export const CAPTION_MAX = 300;

export const BOT_NAMES: Record<BotKind, string> = { telegram: "تلگرام", bale: "بله" };

/** where each messenger's BotFather lives */
export const BOT_FATHER: Record<BotKind, { href: string; text: string }> = {
  telegram: { href: "https://t.me/BotFather", text: "@BotFather" },
  bale: { href: "https://ble.ir/botfather", text: "@botfather" },
};

/** an address typed without its scheme (t.me/name) gets one, so it is not mistaken for an id */
const withScheme = (v: string) => (/^[a-z0-9-]+(\.[a-z0-9-]+)+\//i.test(v) ? `https://${v}` : v);
const line = (v: string, max: number) => v.replace(/\s+/g, " ").trim().slice(0, max);
const lines = (v: string, max: number) => v.replace(/\r\n?/g, "\n").trim().slice(0, max);

/** The contact details as they are stored: trimmed, capped, links completed. The preview of the form uses the same. */
export function tidyContact(c: Contact): Contact {
  return {
    address: { fa: lines(c.address.fa, 400), en: lines(c.address.en, 400) },
    landline: line(c.landline, 40),
    mobile: line(c.mobile, 40),
    email: line(c.email, 200),
    instagram: withScheme(line(c.instagram, 200)),
    telegram: withScheme(line(c.telegram, 200)),
    bale: withScheme(line(c.bale, 200)),
    whatsapp: withScheme(line(c.whatsapp, 200)),
    hours: { fa: line(c.hours.fa, 200), en: line(c.hours.en, 200) },
    map: withScheme(line(c.map, 500)),
  };
}
