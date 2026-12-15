import type { MetadataRoute } from "next";
import { env } from "@/lib/env";

/** /robots.txt: the site is open to crawlers; the panel, the basket, order tracking and the API are not. */
export const revalidate = 86400;

export default function robots(): MetadataRoute.Robots {
  return {
    rules: [{ userAgent: "*", allow: "/", disallow: ["/admin", "/api", "/cart", "/track", "/en/cart", "/en/track"] }],
    sitemap: `${env.siteUrl}/sitemap.xml`,
  };
}
