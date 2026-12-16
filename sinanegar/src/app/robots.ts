import type { MetadataRoute } from "next";
import { env } from "@/lib/env";

/**
 * /robots.txt: the site is open to crawlers; the panel, the basket, order tracking, the members' pages and the API are not.
 * Written on each request, not at build time: it names the site's address, which a build made before the
 * variables were set does not know.
 */
export const dynamic = "force-dynamic";

export default function robots(): MetadataRoute.Robots {
  return {
    rules: [{ userAgent: "*", allow: "/", disallow: ["/admin", "/api", ...["/cart", "/track", "/account", "/library", "/read"].flatMap((p) => [p, `/en${p}`])] }],
    sitemap: `${env.siteUrl}/sitemap.xml`,
  };
}
