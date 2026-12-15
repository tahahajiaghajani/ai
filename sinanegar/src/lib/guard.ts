import "server-only";
import { allow } from "@/lib/rate-limit";
import { clientIp } from "@/lib/request";

/**
 * The quiet defences every public form shares (orders, requests, messages, joining, signing in): a field people
 * never see, the time it took to fill the form in, and a limit on how often one visitor may try.
 */

/** `trap` is the hidden field (must stay empty); `elapsedMs` the time between the form appearing and its sending */
export function looksAutomated(trap: unknown, elapsedMs: unknown): boolean {
  if (typeof trap === "string" && trap.trim() !== "") return true;
  const ms = Number(elapsedMs);
  return !Number.isFinite(ms) || ms < 1500;
}

/** the same check for a form sent with the <Guard /> of components/ui/form.tsx inside it */
export function guarded(form: FormData): boolean {
  return looksAutomated(form.get("website"), form.get("elapsed"));
}

/**
 * True when this visitor has used up `limit` tries of `scope` within `windowSec`. With a `subject` (the phone
 * number being signed in to, say) that subject has a counter of its own as well.
 */
export async function overLimit(scope: string, limit: number, windowSec: number, subject = ""): Promise<boolean> {
  const ip = await clientIp();
  if (!(await allow(scope, ip, limit, windowSec))) return true;
  return subject ? !(await allow(`${scope}:subject`, subject, limit, windowSec)) : false;
}
