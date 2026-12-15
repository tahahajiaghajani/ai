import "server-only";
import { headers } from "next/headers";
import { env } from "@/lib/env";

/**
 * The visitor's address for rate limiting. Only a header that the platform itself sets is trusted: Vercel's
 * `x-vercel-forwarded-for`, or — on another host — the one named in TRUSTED_PROXY_HEADER. `x-forwarded-for` as
 * sent by the browser is never believed.
 */
export async function clientIp(): Promise<string> {
  const h = await headers();
  const v = h.get("x-vercel-forwarded-for") || (env.proxyHeader ? h.get(env.proxyHeader) : null);
  return (v || "").split(",")[0].trim() || "unknown";
}

/** same-origin check for route handlers that change something (Server Actions have their own) */
export async function sameOrigin(req: Request): Promise<boolean> {
  const origin = req.headers.get("origin");
  if (!origin) return req.headers.get("sec-fetch-site") === "same-origin";
  try {
    const host = req.headers.get("x-forwarded-host") || req.headers.get("host");
    return new URL(origin).host === host;
  } catch {
    return false;
  }
}
