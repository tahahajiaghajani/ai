import "server-only";
import { unstable_cache } from "next/cache";
import { db, day, hasDb, iso, type Row } from "@/lib/db";
import type { L } from "@/lib/i18n";
import { fileOf, isUuid, mediaByIds, picOf, type Media } from "@/lib/media";
import { partsFor } from "@/lib/parts";
import { DEFAULTS, readSetting, type PhotoEntry, type ShopSettings } from "@/lib/settings";
import { isDigital, type Contact, type GalleryPhoto, type Item, type Pic, type Post, type Specs, type Work } from "@/lib/types";
import { DEMO_ITEMS, DEMO_POSTS, DEMO_WORKS } from "@/content/demo";
import { GALLERY_ORDER, PHOTOS, seedPic } from "@/content/photos";

/**
 * What the public pages read. Everything is cached with a tag («shop», «works», «posts», «settings») that the
 * panel's actions invalidate, so the pages stay static. With no database the built-in sample content is shown;
 * when the database cannot be reached a page gets an empty list instead of an error (and nothing is cached).
 *
 * A page drawn without the database must not be kept as it is. A prerendered page with no cached read in it
 * never expires, so a site built before its variables were set would show the sample content for ever (and a
 * page built while the database was away would stay empty for ten minutes). `brief()` is a cached read that
 * does nothing but give such a page a life of one second: its first visit once the database is there redraws
 * it, and from then on it lives by the tags and TTL like every other page. (One second, so that even a server
 * started right after its build finds these pages old: scripts/start.mjs visits them once for that reason.)
 */
const TTL = 600;
const BRIEF = 1;

const brief = unstable_cache(async () => 0, ["sn-brief"], { revalidate: BRIEF });

/** a stand-in for what the database would have said: the page that shows it is short-lived */
async function standIn<T>(value: T): Promise<T> {
  await brief();
  return value;
}

async function safe<T>(fn: () => Promise<T>, fallback: T): Promise<T> {
  try {
    return await fn();
  } catch (e) {
    console.error("[sinanegar] data:", e instanceof Error ? e.message : e);
    return standIn(fallback);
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
    // the outline of each digital work: titles and lengths only — never where a part's bytes are
    const parts = await partsFor(rows.filter((r) => isDigital(String(r.kind))).map((r) => String(r.id)), d);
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
      parts: parts.get(String(r.id)) || [],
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
  return hasDb() ? safe(loadItems, []) : standIn(DEMO_ITEMS);
}
export async function getItem(slug: string): Promise<Item | null> {
  return (await getItems()).find((i) => i.slug === slug) ?? null;
}
export async function getWorks(): Promise<Work[]> {
  return hasDb() ? safe(loadWorks, []) : standIn(DEMO_WORKS);
}
export async function getWork(slug: string): Promise<Work | null> {
  return (await getWorks()).find((w) => w.slug === slug) ?? null;
}
export async function getPosts(): Promise<Post[]> {
  return hasDb() ? safe(loadPosts, []) : standIn(DEMO_POSTS);
}
export async function getPost(slug: string): Promise<Post | null> {
  return (await getPosts()).find((p) => p.slug === slug) ?? null;
}

const loadContact = unstable_cache(async (): Promise<Contact> => readSetting("contact"), ["sn-contact"], { tags: ["settings"], revalidate: TTL });
const loadShop = unstable_cache(async (): Promise<ShopSettings> => readSetting("shop"), ["sn-shop"], { tags: ["settings"], revalidate: TTL });

export async function getContact(): Promise<Contact> {
  return hasDb() ? safe(loadContact, DEFAULTS.contact) : standIn(DEFAULTS.contact);
}
export async function getShop(): Promise<ShopSettings> {
  return hasDb() ? safe(loadShop, DEFAULTS.shop) : standIn(DEFAULTS.shop);
}

/**
 * The photographs. Every one of them — the frames of «قاب‌های ماندگار» and the pictures inside «the Sinanegar
 * book» alike — can be replaced and re-captioned in the panel («قاب‌ها»). A built-in picture keeps its `seed`
 * name (that is how a page of the book finds it); once the manager uploads another picture for it, `media`
 * takes its place. `hidden` only takes a frame out of the album.
 */
export type Frames = { album: GalleryPhoto[]; story: Record<string, GalleryPhoto> };

function defaultFrames(): Frames {
  const story: Record<string, GalleryPhoto> = {};
  for (const k of Object.keys(PHOTOS)) {
    const p = seedPic(k);
    if (p) story[k] = { pic: p, caption: PHOTOS[k].caption };
  }
  return { album: GALLERY_ORDER.flatMap((k) => (story[k] ? [story[k]] : [])), story };
}

export function framesFrom(list: PhotoEntry[], media: Map<string, Media>): Frames {
  const out = defaultFrames();
  const album: GalleryPhoto[] = [];
  for (const e of list) {
    const p = pic(e.media, media) ?? (e.seed ? seedPic(e.seed) : null);
    if (!p) continue;
    const photo: GalleryPhoto = { pic: p, caption: { fa: e.fa || "", en: e.en || "" } };
    if (e.seed && PHOTOS[e.seed]) out.story[e.seed] = photo;
    if (!e.hidden) album.push(photo);
  }
  return { album, story: out.story };
}

const loadFrames = unstable_cache(
  async (): Promise<Frames> => {
    const s = await readSetting("photos");
    if (!s?.list) return defaultFrames();
    return framesFrom(s.list, await mediaByIds(s.list.map((e) => e.media)));
  },
  ["sn-frames"],
  { tags: ["settings"], revalidate: TTL },
);

export async function getFrames(): Promise<Frames> {
  return hasDb() ? safe(loadFrames, defaultFrames()) : standIn(defaultFrames());
}

/** «قاب‌های ماندگار», in the manager's order */
export async function getGallery(): Promise<GalleryPhoto[]> {
  return (await getFrames()).album;
}

/** the pictures of the story pages by their built-in name (p04 … p13), as they are now */
export async function getStoryPhotos(): Promise<Record<string, GalleryPhoto>> {
  return (await getFrames()).story;
}
