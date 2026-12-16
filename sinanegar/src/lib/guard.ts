import "server-only";
import { allow } from "@/lib/rate-limit";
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

/**
 * True when this visitor has used up `limit` tries of `scope` within `windowSec`. With a `subject` (the phone
 * number being signed in to, say) that subject has a counter of its own as well.
 */
export async function overLimit(scope: string, limit: number, windowSec: number, subject = ""): Promise<boolean> {
  const ip = await clientIp();
  if (!(await allow(scope, ip, limit, windowSec))) return true;
  return subject ? !(await allow(`${scope}:subject`, subject, limit, windowSec)) : false;
}
