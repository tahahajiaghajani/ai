import type { MetadataRoute } from "next";
import { getItems, getPosts, getWorks } from "@/lib/data";
import { env } from "@/lib/env";
import { href, LANGS } from "@/lib/i18n";

/**
 * /sitemap.xml: every public page in both languages with hreflang alternates, built from what is published
 * (sample content is left out). Refreshed hourly.
 */
export const revalidate = 3600;

const PAGES: { path: string; priority: number; changeFrequency: "daily" | "weekly" | "monthly" }[] = [
  { path: "/", priority: 1, changeFrequency: "weekly" },
  { path: "/about", priority: 0.8, changeFrequency: "monthly" },
  { path: "/services", priority: 0.8, changeFrequency: "monthly" },
  { path: "/works", priority: 0.8, changeFrequency: "weekly" },
  { path: "/shop", priority: 0.9, changeFrequency: "daily" },
  { path: "/events", priority: 0.7, changeFrequency: "weekly" },
  { path: "/collaborate", priority: 0.6, changeFrequency: "monthly" },
  { path: "/contact", priority: 0.5, changeFrequency: "monthly" },
];

export default async function sitemap(): Promise<MetadataRoute.Sitemap> {
  const base = env.siteUrl;
  const abs = (p: string) => `${base}${p}`;
  const both = (path: string, extra: Omit<MetadataRoute.Sitemap[number], "url" | "alternates">): MetadataRoute.Sitemap =>
    LANGS.map((lang) => ({
      url: abs(href(lang, path)),
      alternates: { languages: { fa: abs(href("fa", path)), en: abs(href("en", path)), "x-default": abs(href("fa", path)) } },
      ...extra,
    }));
  const [items, works, posts] = await Promise.all([getItems(), getWorks(), getPosts()]);
  return [
    ...PAGES.flatMap((p) => both(p.path, { changeFrequency: p.changeFrequency, priority: p.priority })),
    ...items.filter((i) => !i.demo).flatMap((i) => both(`/shop/${i.slug}`, { changeFrequency: "weekly", priority: 0.7 })),
    ...works.filter((w) => !w.demo).flatMap((w) => both(`/works/${w.slug}`, { changeFrequency: "monthly", priority: 0.6 })),
    ...posts.filter((p) => !p.demo).flatMap((p) => both(`/events/${p.slug}`, { changeFrequency: "monthly", priority: 0.6, lastModified: p.publishedAt || undefined })),
  ];
}
