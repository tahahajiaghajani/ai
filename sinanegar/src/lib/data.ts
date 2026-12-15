import "server-only";
import { unstable_cache } from "next/cache";
import { db, day, hasDb, iso, type Row } from "@/lib/db";
import type { L } from "@/lib/i18n";
import { fileOf, isUuid, mediaByIds, picOf, type Media } from "@/lib/media";
import { DEFAULTS, readSetting, type ShopSettings } from "@/lib/settings";
import type { Contact, GalleryPhoto, Item, Pic, Post, Specs, Work } from "@/lib/types";
import { DEMO_ITEMS, DEMO_POSTS, DEMO_WORKS } from "@/content/demo";
import { GALLERY_ORDER, PHOTOS, seedPic } from "@/content/photos";

/**
 * What the public pages read. Everything is cached with a tag («shop», «works», «posts», «settings») that the
 * panel's actions invalidate, so the pages stay static. With no database the built-in sample content is shown;
 * when the database cannot be reached a page gets an empty list instead of an error (and nothing is cached).
 */
const TTL = 600;

async function safe<T>(fn: () => Promise<T>, fallback: T): Promise<T> {
  try {
    return await fn();
  } catch (e) {
    console.error("[sinanegar] data:", e instanceof Error ? e.message : e);
    return fallback;
  }
}

const l = (r: Row, k: string): L => ({ fa: String(r[`${k}_fa`] ?? ""), en: String(r[`${k}_en`] ?? "") });
const specs = (v: unknown): Specs => (v && typeof v === "object" ? (v as Specs) : {});
const pics = (ids: unknown, m: Map<string, Media>): Pic[] =>
  (Array.isArray(ids) ? ids : []).map((id) => m.get(String(id))).flatMap((x) => (x ? [picOf(x)] : [])).filter((p): p is Pic => !!p);
const pic = (id: unknown, m: Map<string, Media>): Pic | null => {
  const x = isUuid(id) ? m.get(id) : undefined;
  return x ? picOf(x) : null;
};
const allMedia = (rows: Row[]) =>
  mediaByIds(rows.flatMap((r) => [r.cover as string, r.file as string, ...((r.gallery as string[] | null) || [])]));

const loadItems = unstable_cache(
  async (): Promise<Item[]> => {
    const d = await db();
    const rows = await d.query("select * from sinanegar_items where published order by sort asc, created_at desc limit 1000");
    const m = await allMedia(rows);
    return rows.map((r) => ({
      id: String(r.id),
      kind: r.kind as Item["kind"],
      slug: String(r.slug),
      title: l(r, "title"),
      byline: l(r, "byline"),
      summary: l(r, "summary"),
      body: l(r, "body"),
      price: r.price == null ? null : Number(r.price),
      oldPrice: r.old_price == null ? null : Number(r.old_price),
      available: r.stock == null || Number(r.stock) > 0,
      specs: specs(r.specs),
      cover: pic(r.cover, m),
      gallery: pics(r.gallery, m),
      featured: !!r.featured,
    }));
  },
  ["sn-items"],
  { tags: ["shop"], revalidate: TTL },
);

const loadWorks = unstable_cache(
  async (): Promise<Work[]> => {
    const d = await db();
    const rows = await d.query("select * from sinanegar_works where published order by sort asc, created_at desc limit 2000");
    const m = await allMedia(rows);
    return rows.map((r) => {
      const f = isUuid(r.file) ? m.get(r.file) : undefined;
      return {
        id: String(r.id),
        type: r.type as Work["type"],
        slug: String(r.slug),
        title: l(r, "title"),
        byline: l(r, "byline"),
        summary: l(r, "summary"),
        body: l(r, "body"),
        specs: specs(r.specs),
        cover: pic(r.cover, m),
        gallery: pics(r.gallery, m),
        file: f ? fileOf(f) : null,
        link: String(r.link || ""),
      };
    });
  },
  ["sn-works"],
  { tags: ["works"], revalidate: TTL },
);

const loadPosts = unstable_cache(
  async (): Promise<Post[]> => {
    const d = await db();
    const rows = await d.query("select * from sinanegar_posts where published order by pinned desc, coalesce(published_at, created_at) desc limit 1000");
    const m = await allMedia(rows);
    return rows.map((r) => ({
      id: String(r.id),
      slug: String(r.slug),
      title: l(r, "title"),
      excerpt: l(r, "excerpt"),
      body: l(r, "body"),
      place: l(r, "place"),
      date: day(r.event_date),
      publishedAt: iso(r.published_at || r.created_at),
      tags: ((r.tags as string[] | null) || []).map(String),
      cover: pic(r.cover, m),
      gallery: pics(r.gallery, m),
      pinned: !!r.pinned,
    }));
  },
  ["sn-posts"],
  { tags: ["posts"], revalidate: TTL },
);

export async function getItems(): Promise<Item[]> {
  return hasDb() ? safe(loadItems, []) : DEMO_ITEMS;
}
export async function getItem(slug: string): Promise<Item | null> {
  return (await getItems()).find((i) => i.slug === slug) ?? null;
}
export async function getWorks(): Promise<Work[]> {
  return hasDb() ? safe(loadWorks, []) : DEMO_WORKS;
}
export async function getWork(slug: string): Promise<Work | null> {
  return (await getWorks()).find((w) => w.slug === slug) ?? null;
}
export async function getPosts(): Promise<Post[]> {
  return hasDb() ? safe(loadPosts, []) : DEMO_POSTS;
}
export async function getPost(slug: string): Promise<Post | null> {
  return (await getPosts()).find((p) => p.slug === slug) ?? null;
}

const loadContact = unstable_cache(async (): Promise<Contact> => readSetting("contact"), ["sn-contact"], { tags: ["settings"], revalidate: TTL });
const loadShop = unstable_cache(async (): Promise<ShopSettings> => readSetting("shop"), ["sn-shop"], { tags: ["settings"], revalidate: TTL });

export async function getContact(): Promise<Contact> {
  return hasDb() ? safe(loadContact, DEFAULTS.contact) : DEFAULTS.contact;
}
export async function getShop(): Promise<ShopSettings> {
  return hasDb() ? safe(loadShop, DEFAULTS.shop) : DEFAULTS.shop;
}

function defaultGallery(): GalleryPhoto[] {
  return GALLERY_ORDER.flatMap((k) => {
    const p = seedPic(k);
    return p ? [{ pic: p, caption: PHOTOS[k].caption }] : [];
  });
}

const loadGallery = unstable_cache(
  async (): Promise<GalleryPhoto[]> => {
    const s = await readSetting("photos");
    if (!s?.list) return defaultGallery();
    const m = await mediaByIds(s.list.map((e) => e.media));
    return s.list.flatMap((e) => {
      if (e.hidden) return [];
      const p = e.seed ? seedPic(e.seed) : pic(e.media, m);
      return p ? [{ pic: p, caption: { fa: e.fa, en: e.en } }] : [];
    });
  },
  ["sn-gallery"],
  { tags: ["settings"], revalidate: TTL },
);

export async function getGallery(): Promise<GalleryPhoto[]> {
  return hasDb() ? safe(loadGallery, defaultGallery()) : defaultGallery();
}

/** the built-in pictures of the story pages keep their captions in code; the gallery's may be edited */
export function storyPhoto(key: string): GalleryPhoto | null {
  const p = seedPic(key);
  return p ? { pic: p, caption: PHOTOS[key].caption } : null;
}
