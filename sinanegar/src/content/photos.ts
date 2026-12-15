import type { L } from "@/lib/i18n";
import type { Pic } from "@/lib/types";

/**
 * The brand's own photographs (public/photos, greyscale WebP in two widths). Captions say only what the picture
 * itself shows — nobody is named here; the manager can rewrite every caption in the panel («قاب‌ها»).
 */
type Seed = { w: number; h: number; widths: number[]; caption: L };

export const PHOTOS: Record<string, Seed> = {
  p04: { w: 1280, h: 1006, widths: [640, 1280], caption: { fa: "از آلبوم سال‌های نخست", en: "From the album of the early years" } },
  p05: { w: 1280, h: 851, widths: [640, 1280], caption: { fa: "پشت میز کار؛ نسخه در برابر، واژه به واژه", en: "At the desk: the manuscript in front, word by word" } },
  p06: { w: 1280, h: 853, widths: [640, 1280], caption: { fa: "شب امضای «یادداشت میخائیل»", en: "The signing night of “Yāddāsht-e Mikhāil”" } },
  p07: { w: 1280, h: 851, widths: [640, 1280], caption: { fa: "شبی در کنار دوستان", en: "An evening among friends" } },
  p08: { w: 720, h: 1280, widths: [640, 720], caption: { fa: "دفتر کار، میان کتاب‌ها و کاغذها", en: "The office, among books and papers" } },
  p09: { w: 1078, h: 606, widths: [640, 1078], caption: { fa: "در قاب heute journal، شبکۀ ZDF", en: "On ZDF’s heute journal" } },
  p10: { w: 1280, h: 853, widths: [640, 1280], caption: { fa: "قاب یک دیدار", en: "A meeting, framed" } },
  p11: { w: 1280, h: 853, widths: [640, 1280], caption: { fa: "در برابر قفسۀ فرهنگ‌ها", en: "Before the shelves of dictionaries" } },
  p12: { w: 1280, h: 853, widths: [640, 1280], caption: { fa: "در حاشیۀ یک نشست", en: "On the margins of a gathering" } },
  p13: { w: 720, h: 1280, widths: [640, 720], caption: { fa: "گفت‌وگو در کتابخانه", en: "A conversation in the library" } },
};

/** the order of «قاب‌های ماندگار» until the manager arranges it */
export const GALLERY_ORDER = ["p07", "p10", "p12", "p08", "p13", "p11", "p06", "p05", "p04", "p09"];

export function seedPic(key: string): Pic | null {
  const p = PHOTOS[key];
  if (!p) return null;
  const url = (w: number) => `/photos/${key}-${w}.webp`;
  return { src: url(p.widths[p.widths.length - 1]), srcset: p.widths.map((w) => `${url(w)} ${w}w`).join(", "), w: p.w, h: p.h };
}
