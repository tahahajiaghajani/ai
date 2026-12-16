import { latinDigits } from "@/lib/format";

/**
 * The rules of the code field (code-input.tsx), pure so they can be tested. Codes have 4 digits; a member may still
 * hold an older 12-digit one, which the field takes too: it shows one group of four cells, and three groups of four
 * once a fifth digit is typed or pasted.
 */

/** digits of a code issued now */
export const SHORT = 4;
/** digits of an older code (issued before December 2026, still accepted) */
export const LONG = 12;

/** Persian, Arabic-Indic or Latin digits, with spaces, dashes or a whole SMS around them → up to 12 digits. */
export function codeDigits(raw: string): string {
  return latinDigits(String(raw ?? "")).replace(/\D/g, "").slice(0, LONG);
}

/**
 * A code standing on its own in a text: an older 12-digit code in groups of four (spaces, dashes or direction marks
 * between them, or none), else exactly 4 digits; never digits touching other digits (a date, a port, a site's
 * address). No lookbehind: older Safari cannot parse it.
 */
const CODE_TOKEN = /(?:^|\D)(\d{4}(?:[\s\u200e\u200f-]?\d{4}){2}|\d{4})(?!\d)/;

/**
 * What a pasted text (or one a keyboard inserts as typing) puts into the field: the first code standing on its own in
 * it — the code of a whole message the site wrote, not the digits of its «اعتبار تا …» date or its address — else
 * every digit, as codeDigits. For digits alone it is codeDigits.
 */
export function pastedCode(raw: string): string {
  const s = latinDigits(String(raw ?? ""));
  const m = CODE_TOKEN.exec(s);
  return m ? m[1].replace(/\D/g, "") : codeDigits(s);
}

/**
 * Whether the field is in «keep typing» — the server answered `more` for these four digits (the first group of an
 * older 12-digit code) and the field still starts with them.
 */
export function keepsTyping(moreFor: string | null, value: string): boolean {
  return moreFor !== null && value.startsWith(moreFor);
}

/** How many cells the field shows for what is in it: 4, or 12 once there are more than 4 digits or while `more` (keepsTyping). */
export function cellCount(value: string, more = false): typeof SHORT | typeof LONG {
  return more || value.length > SHORT ? LONG : SHORT;
}

/** Whether what is in the field can be sent: exactly 4 digits, or exactly 12. */
export function sendable(value: string): boolean {
  return value.length === SHORT || value.length === LONG;
}

/**
 * Whether a change of the field sends the code by itself: when it reaches 4 digits by typing or pasting, and when it
 * reaches 12 — never when digits are deleted back to 4 (`prev` starts with `next`), and never for the same digits again.
 */
export function submitsOnChange(prev: string, next: string): boolean {
  return sendable(next) && !prev.startsWith(next);
}
