import "server-only";
import { allow, count, forget } from "@/lib/rate-limit";
import { clientIp } from "@/lib/request";

/**
 * The quiet defences every public form shares (orders, requests, messages, joining, signing in): a field people
 * never see, the time it took to fill the form in, and a limit on how often one visitor may try. The time is
 * measured by a script, so a form sent without JavaScript is judged by the hidden field and the limit alone:
 * a form must still work as a plain post.
 */

/** `trap` is the hidden field (must stay empty); `elapsedMs` the time between the form appearing and its sending */
export function looksAutomated(trap: unknown, elapsedMs: unknown): boolean {
  if (typeof trap === "string" && trap.trim() !== "") return true;
  const ms = Number(elapsedMs);
  return !Number.isFinite(ms) || ms < 1500;
}

/**
 * The same check for a form sent with the <Guard /> of components/ui/form.tsx inside it. Without JavaScript, or
 * when the form is sent before the page woke up, the script never measured the time: then the moment the server
 * drew the form stands in for it where the page carries one (a hidden `shown`, on pages drawn per request), and
 * with neither only the hidden field speaks.
 */
export function guarded(form: FormData): boolean {
  const trap = form.get("website");
  const elapsed = form.get("elapsed");
  if (elapsed != null) return looksAutomated(trap, elapsed);
  if (typeof trap === "string" && trap.trim() !== "") return true;
  const shown = Number(form.get("shown"));
  return Number.isFinite(shown) && shown > 0 && Date.now() - shown < 1500;
}

/** only the hidden field: for the forms a browser fills in by itself (signing in), where the time proves nothing */
export function trapped(form: FormData): boolean {
  const trap = form.get("website");
  return typeof trap === "string" && trap.trim() !== "";
}

/**
 * When the visitor's address is not known (no trusted header: see lib/request.ts) all such visitors are one
 * counter. It is then given this many times the limit of one visitor: still a ceiling for the whole site, but not
 * one that six customers in an hour would reach.
 */
export const SHARED = 20;

/**
 * True when this visitor has used up `limit` tries of `scope` within `windowSec`. With a `subject` (a member's
 * id, say) that subject has a counter of its own as well.
 */
export async function overLimit(scope: string, limit: number, windowSec: number, subject = ""): Promise<boolean> {
  const ip = await clientIp();
  if (!(await allow(scope, ip, ip === "unknown" ? limit * SHARED : limit, windowSec))) return true;
  return subject ? !(await allow(`${scope}:subject`, subject, limit, windowSec)) : false;
}

/**
 * For a password: only wrong tries are counted. `blocked` asks, before the password is looked at, whether this
 * visitor, this account or (with `ceiling`) everybody together has failed too often within the window; `failed`
 * counts one more wrong try. A right password is never counted, so nobody is locked out by their own signing in,
 * and the account's own counter is set well above one visitor's: a stranger at one address is stopped long before
 * the owner of the number is.
 */
export type TryRule = { scope: string; perVisitor: number; perSubject?: number; ceiling?: number; windowSec: number };

const visitorLimit = (rule: TryRule, ip: string) => (ip === "unknown" ? rule.perVisitor * SHARED : rule.perVisitor);

export async function blocked(rule: TryRule, subject = ""): Promise<boolean> {
  const ip = await clientIp();
  if ((await count(`${rule.scope}:fail`, ip, rule.windowSec)) >= visitorLimit(rule, ip)) return true;
  if (subject && rule.perSubject && (await count(`${rule.scope}:fail-subject`, subject, rule.windowSec)) >= rule.perSubject) return true;
  return !!rule.ceiling && (await count(`${rule.scope}:fail-all`, "", rule.windowSec)) >= rule.ceiling;
}

export async function failed(rule: TryRule, subject = ""): Promise<void> {
  const ip = await clientIp();
  await allow(`${rule.scope}:fail`, ip, visitorLimit(rule, ip), rule.windowSec);
  if (subject && rule.perSubject) await allow(`${rule.scope}:fail-subject`, subject, rule.perSubject, rule.windowSec);
  if (rule.ceiling) await allow(`${rule.scope}:fail-all`, "", rule.ceiling, rule.windowSec);
}

/** a right password: the account's wrong tries are forgotten (the visitor's and everybody's are not) */
export async function succeeded(rule: TryRule, subject = ""): Promise<void> {
  if (subject && rule.perSubject) await forget(`${rule.scope}:fail-subject`, subject);
}

/** the two doors with a password */
export const MEMBER_SIGNIN: TryRule = { scope: "member-signin", perVisitor: 10, perSubject: 40, windowSec: 600 };
export const ADMIN_SIGNIN: TryRule = { scope: "admin-login", perVisitor: 8, ceiling: 60, windowSec: 600 };
