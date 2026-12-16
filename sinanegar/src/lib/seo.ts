import type { Metadata, Viewport } from "next";
import { COPY } from "@/content/copy";
import { channels } from "@/lib/contact";
import { env } from "@/lib/env";
import { href, type Lang } from "@/lib/i18n";
import type { Contact } from "@/lib/types";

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

/** a page's canonical address and its twin in the other language (Persian is the one offered to everybody else) */
function twins(lang: Lang, path: string): NonNullable<Metadata["alternates"]> {
  return { canonical: href(lang, path), languages: { fa: href("fa", path), en: href("en", path), "x-default": href("fa", path) } };
}

/** the first page keeps the title and the preview of its layout and adds only its two addresses */
export function homeMeta(lang: Lang): Metadata {
  return { alternates: twins(lang, "/") };
}

/**
 * What a search engine may know about the house itself: its two names, its mark, and those public profiles the
 * manager has filled in — nothing that is not already printed on the page.
 */
export function houseJsonLd(lang: Lang, contact: Contact): string {
  const abs = (path: string) => new URL(path, env.siteUrl).toString();
  const profiles = channels(contact, lang)
    .filter((ch) => (ch.key === "instagram" || ch.key === "telegram" || ch.key === "bale") && ch.href)
    .map((ch) => ch.href);
  const data: Record<string, unknown> = {
    "@context": "https://schema.org",
    "@type": "Organization",
    name: COPY[lang].brand,
    alternateName: COPY[lang === "fa" ? "en" : "fa"].brand,
    url: abs(href(lang, "/")),
    logo: abs("/brand/logo.svg"),
  };
  if (profiles.length) data.sameAs = profiles;
  // «<» is escaped so that no text can ever close the script element
  return JSON.stringify(data).replace(/</g, "\\u003c");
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
    alternates: twins(lang, path),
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
