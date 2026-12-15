import { db, hasDb } from "@/lib/db";
import { safeEqual } from "@/lib/crypto";
import { env } from "@/lib/env";

/**
 * Called once a day (vercel.json → crons; on another host by any scheduler): one small query keeps a free
 * Supabase project from going to sleep, and the rate limiter's old counters are swept away. When CRON_SECRET is
 * set — Vercel sends it by itself — nobody else can call it.
 */
export const dynamic = "force-dynamic";

export async function GET(req: Request) {
  const secret = env.cronSecret;
  if (secret && !safeEqual(req.headers.get("authorization") || "", `Bearer ${secret}`)) return Response.json({ ok: false }, { status: 401 });
  if (!hasDb()) return Response.json({ ok: true, db: false });
  try {
    const d = await db();
    await d.query("delete from sinanegar_rate where start < now() - interval '2 days'");
    return Response.json({ ok: true, db: true });
  } catch {
    return Response.json({ ok: false, db: false }, { status: 503 });
  }
}
