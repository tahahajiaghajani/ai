import { date, faNum, latinDigits } from "@/lib/i18n";
import { ITEM_KIND_LABELS } from "@/lib/schema";
import type { Result } from "@/lib/types";

/** Small words and helpers that the pages of orders, requests and members share (no server import: client components use them too). */

export const EXPIRED = "نشست مدیریت پایان یافته است. در برگه‌ای دیگر دوباره وارد شوید و سپس همین کار را تکرار کنید.";
export const DOWN = "پایگاه‌داده پاسخ نداد. چند لحظۀ دیگر دوباره بیازمایید.";

/** a search that does not trip over the two spellings of «ی» and «ک», the half-space, capitals, or Persian digits */
export const fold = (s: string) => latinDigits(s).toLowerCase().replace(/ي/g, "ی").replace(/ك/g, "ک").replace(/[‌‍\s]+/g, " ").trim();

export const str = (v: unknown) => (typeof v === "string" ? v : "");

export const kindLabel = (kind: string) => ITEM_KIND_LABELS.find(([k]) => k === kind)?.[1] ?? kind;

const clock = new Intl.DateTimeFormat("fa-IR-u-nu-arabext", { hour: "2-digit", minute: "2-digit", hour12: false, timeZone: "Asia/Tehran" });

/** «۲۵ آذر ۱۴۰۵، ساعت ۱۴:۰۵» (Tehran) */
export function when(iso: string): string {
  const d = new Date(iso);
  if (!iso || Number.isNaN(d.getTime())) return "";
  return `${date("fa", iso)}، ساعت ${clock.format(d)}`;
}

/** how a work came to be open for a member */
export const SOURCE: Record<string, string> = { admin: "مدیر", order: "سفارش", free: "رایگان" };

export const count = (n: number, one: string) => `${faNum(n)} ${one}`;

/**
 * What the actions of these pages answer to a form (a "use server" file exports nothing but actions, so the shapes
 * live here). `at` changes with every answer, so the same sentence can be said twice in a row; a refusal carries
 * back what was typed, for a form that was posted as a plain page.
 */
export type OrderState = (Result<{ opened?: number }> & { at: number }) | null;
export type RequestState = (Result & { at: number }) | null;
export type MemberState = (Result<{ id?: string; password?: string; name?: string; phone?: string }> & { at: number; typed?: Record<string, string> }) | null;
