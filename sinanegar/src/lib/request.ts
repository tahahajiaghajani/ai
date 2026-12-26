import "server-only";
import { headers } from "next/headers";
import { env } from "@/lib/env";

/**
 * The visitor's address for rate limiting. Only a header that the platform itself overwrites is believed: the one
 * named in TRUSTED_PROXY_HEADER (a proxy of the owner's own), or — on Vercel and nowhere else —
 * `x-vercel-forwarded-for`. Off Vercel that header is whatever the visitor sent, so it is never read there, and
 * neither is `x-forwarded-for` anywhere. With no such header the address is "unknown": the limiter then counts
 * all such visitors together under a much higher ceiling (lib/guard.ts) and the system page says what to set.
 */
function trustedHeader(): string {
  return env.proxyHeader || (process.env.VERCEL ? "x-vercel-forwarded-for" : "");
}

export async function clientIp(): Promise<string> {
  const name = trustedHeader();
  if (!name) return "unknown";
  const v = (await headers()).get(name);
  return (v || "").split(",")[0].trim().slice(0, 64) || "unknown";
}

/** for «وضعیت سامانه»: where the visitor's address comes from, and whether this very request carried it */
export async function addressSource(): Promise<{ header: string; own: boolean; seen: boolean }> {
  const header = trustedHeader();
  return { header, own: !!env.proxyHeader, seen: !!header && !!((await headers()).get(header) || "").trim() };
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
