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

/** An older 12-digit code in groups of four (spaces, dashes or direction marks between them, or none), else exactly 4 digits. */
const CODE = String.raw`\d{4}(?:[\s\u200e\u200f-]?\d{4}){2}|\d{4}`;

/**
 * The code the site writes in its texts: right after a colon and a space or a direction mark («…شما: ‎4827», "code:
 * 4827") — so a date or a time before it (an inbox card's «۲۵ آذر ۱۴۰۵، ۸:۲۶»), or an address before it (Telegram
 * puts the shared link first), never wins; a port or a time right after a colon has no space before it.
 */
const AFTER_COLON = new RegExp(String.raw`[:\uff1a][\s\u200e\u200f]+(${CODE})(?!\d)`);

/**
 * Else a code standing on its own: never digits touching other digits (a date, a port, a site's address). No
 * lookbehind: older Safari cannot parse it.
 */
const CODE_TOKEN = new RegExp(String.raw`(?:^|\D)(${CODE})(?!\d)`);

/**
 * What a pasted text (or one a keyboard inserts as typing) puts into the field: the code right after a colon (where
 * every text the site writes puts it), else the first code standing on its own in it — the code of a whole message,
 * not the digits of its date, its «اعتبار تا …» line or its address — else every digit, as codeDigits. For digits
 * alone it is codeDigits.
 */
export function pastedCode(raw: string): string {
  const s = latinDigits(String(raw ?? ""));
  const m = AFTER_COLON.exec(s) ?? CODE_TOKEN.exec(s);
  return m ? m[1].replace(/\D/g, "") : codeDigits(s);
}

/** Digits and what may separate a code's groups (spaces, dashes, direction marks) — no words, no colon. */
const DIGITS_ONLY = /^[\d\s\u200e\u200f-]*$/;

/**
 * What a paste makes of the field (`value`, `moreFor` as in keepsTyping; `sel` the field's selection): while «keep
 * typing» shows for the first group of an older code, the rest of that code («1930 5561») is added to it — a text of
 * digits and separators alone (so never a message, whose code comes after a colon, or a code among other words), that
 * fits in the cells left, pasted with the caret after the digits there — but never four digits that do not finish the
 * 12: those are a code of now on its own (the code copied from a message, or «Copy code», after a typo). Anything else
 * replaces what is there (pastedCode): such a code, a whole message, or a paste over selected digits (select-all, then
 * the code). null: fewer than 4 digits, left to the browser (it inserts them at the caret, as typing does).
 */
export function pasteInto(value: string, moreFor: string | null, raw: string, sel?: { start: number | null; end: number | null }): string | null {
  const s = latinDigits(String(raw ?? ""));
  const digits = s.replace(/\D/g, "");
  const atEnd = !sel || (sel.start === value.length && sel.end === value.length);
  const fits = value.length + digits.length <= LONG;
  const codeOfNow = digits.length === SHORT && value.length + SHORT !== LONG;
  if (digits && keepsTyping(moreFor, value) && atEnd && DIGITS_ONLY.test(s) && fits && !codeOfNow) return value + digits;
  const d = pastedCode(raw);
  return d.length >= SHORT ? d : null;
}

/**
 * What one change of the input that put four digits or more in at once makes of the field: a phone keyboard's
 * suggestion or clipboard chip, or SMS one-time-code autofill, commit their text as one input event (insertText,
 * insertReplacementText) with no paste event — read here from the value it leaves (`raw`, the input's value after the
 * change; `value` the digits before it, which it starts with when the text went in after them, where the caret always
 * is). Whatever the field shows — «keep typing», a wrong code's error, or a few digits typed — it is taken as a paste of
 * that text at the caret (pasteInto): a code of now (four digits on their own) or a message holding a code replaces the
 * digits there, while the rest of an older code is added to them: during «keep typing» as pasteInto adds it, and always
 * digits alone that make up the 12. null: fewer than four digits put in (typing), or a value that no longer starts with
 * the digits there (the input replaced them itself) — the change goes on as usual.
 */
export function insertInto(value: string, moreFor: string | null, raw: string): string | null {
  const s = latinDigits(String(raw ?? ""));
  if (!s.startsWith(value)) return null;
  const text = s.slice(value.length);
  const digits = text.replace(/\D/g, "");
  if (digits.length < SHORT) return null;
  // the rest of an older 12-digit code typed on (before its first group's «keep typing» came back, too)
  if (DIGITS_ONLY.test(text) && value.length + digits.length === LONG) return value + digits;
  return pasteInto(value, moreFor, text);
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
