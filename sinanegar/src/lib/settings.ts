import "server-only";
import { db, hasDb } from "@/lib/db";
import type { L } from "@/lib/i18n";
import type { Contact } from "@/lib/types";

/** Everything the manager sets in the panel lives in sinanegar_settings (one JSON value per key). */

export type ShopSettings = { open: boolean; note: L };
/** a photograph of the gallery: `seed` names a built-in picture, `media` an uploaded one */
export type PhotoEntry = { seed?: string; media?: string; fa: string; en: string; hidden?: boolean };
export type BotState = { token: string; chat: string; name: string; title: string; on: boolean };
export type NotifySettings = { telegram: BotState; bale: BotState; orders: boolean; requests: boolean };

export type SettingsMap = {
  contact: Contact;
  shop: ShopSettings;
  photos: { list: PhotoEntry[] } | null;
  notify: NotifySettings;
};

const empty: L = { fa: "", en: "" };
const noBot: BotState = { token: "", chat: "", name: "", title: "", on: false };

export const DEFAULTS: SettingsMap = {
  contact: { address: empty, landline: "", mobile: "", email: "", instagram: "", telegram: "", bale: "", whatsapp: "", hours: empty, map: "" },
  shop: { open: true, note: empty },
  photos: null,
  notify: { telegram: noBot, bale: noBot, orders: true, requests: true },
};

function merge<T>(base: T, v: unknown): T {
  if (base === null || typeof base !== "object" || Array.isArray(base)) return (v === undefined || v === null ? base : v) as T;
  if (!v || typeof v !== "object") return base;
  const out: Record<string, unknown> = { ...(base as Record<string, unknown>) };
  for (const k of Object.keys(out)) out[k] = merge(out[k], (v as Record<string, unknown>)[k]);
  return out as T;
}

export async function readSetting<K extends keyof SettingsMap>(key: K): Promise<SettingsMap[K]> {
  if (!hasDb()) return DEFAULTS[key];
  const d = await db();
  const rows = await d.query<{ value: unknown }>("select value from sinanegar_settings where key = $1", [key]);
  return merge(DEFAULTS[key], rows[0]?.value);
}

export async function writeSetting<K extends keyof SettingsMap>(key: K, value: SettingsMap[K]): Promise<void> {
  const d = await db();
  await d.query(
    `insert into sinanegar_settings (key, value, updated_at) values ($1, $2::jsonb, now())
     on conflict (key) do update set value = excluded.value, updated_at = now()`,
    [key, JSON.stringify(value)],
  );
}
