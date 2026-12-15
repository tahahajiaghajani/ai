import type { Metadata, Viewport } from "next";
import { COPY } from "@/content/copy";
import { env } from "@/lib/env";
import { href, type Lang } from "@/lib/i18n";

export const siteViewport: Viewport = { themeColor: "#ffffff", colorScheme: "light", width: "device-width", initialScale: 1 };

/** what every page of one language inherits */
export function siteMetadata(lang: Lang): Metadata {
  const c = COPY[lang];
  return {
    metadataBase: new URL(env.siteUrl),
    title: { default: `${c.brand} — ${c.tagline}`, template: `%s — ${c.brandShort}` },
    description: c.meta.description,
    applicationName: c.brand,
    formatDetection: { telephone: false, email: false, address: false },
    openGraph: { type: "website", siteName: c.brand, locale: lang === "fa" ? "fa_IR" : "en_GB", images: [{ url: "/og.png", width: 1200, height: 630, alt: c.brand }] },
    twitter: { card: "summary_large_image" },
  };
}

/**
 * A page's own title and description, its canonical address and its twin in the other language.
 * `image` is a picture of our own (/media/… or /photos/…) for link previews.
 */
export function pageMeta(lang: Lang, path: string, title: string, description?: string, image?: string): Metadata {
  const c = COPY[lang];
  const text = description?.replace(/\s+/g, " ").trim().slice(0, 200) || c.meta.description;
  return {
    title,
    description: text,
    alternates: { canonical: href(lang, path), languages: { fa: href("fa", path), en: href("en", path), "x-default": href("fa", path) } },
    openGraph: {
      type: "website",
      siteName: c.brand,
      locale: lang === "fa" ? "fa_IR" : "en_GB",
      title: `${title} — ${c.brandShort}`,
      description: text,
      url: href(lang, path),
      images: [image ? { url: image } : { url: "/og.png", width: 1200, height: 630, alt: c.brand }],
    },
  };
}
