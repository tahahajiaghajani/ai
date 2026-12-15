import type { L } from "@/lib/i18n";

/** a picture ready for <img srcset> */
export type Pic = { src: string; srcset: string; w: number; h: number; blur?: string | null; id?: string };
export type FileRef = { id: string; url: string; name: string; size: number };

export const SPEC_KEYS = ["author", "translator", "editor", "publisher", "edition", "year", "pages", "format", "binding", "printRun", "isbn", "language"] as const;
export type SpecKey = (typeof SPEC_KEYS)[number];
export type Specs = Partial<Record<SpecKey, string>>;

export type ItemKind = "book" | "service";
export type Item = {
  id: string;
  kind: ItemKind;
  slug: string;
  title: L;
  byline: L;
  summary: L;
  body: L;
  /** toman; null = quoted after review */
  price: number | null;
  oldPrice: number | null;
  /** false only when stock is tracked and has run out (the count itself never leaves the server) */
  available: boolean;
  specs: Specs;
  cover: Pic | null;
  gallery: Pic[];
  featured: boolean;
  demo?: boolean;
};

export const WORK_TYPES = ["book", "article", "audio", "ebook", "library"] as const;
export type WorkType = (typeof WORK_TYPES)[number];
export type Work = {
  id: string;
  type: WorkType;
  slug: string;
  title: L;
  byline: L;
  summary: L;
  body: L;
  specs: Specs;
  cover: Pic | null;
  gallery: Pic[];
  file: FileRef | null;
  link: string;
  demo?: boolean;
};

export type Post = {
  id: string;
  slug: string;
  title: L;
  excerpt: L;
  body: L;
  place: L;
  /** `YYYY-MM-DD` of the event, or "" */
  date: string;
  publishedAt: string;
  tags: string[];
  cover: Pic | null;
  gallery: Pic[];
  pinned: boolean;
  demo?: boolean;
};

export type Contact = {
  address: L;
  landline: string;
  mobile: string;
  email: string;
  instagram: string;
  telegram: string;
  bale: string;
  whatsapp: string;
  hours: L;
  map: string;
};

export type GalleryPhoto = { pic: Pic; caption: L };

export const ORDER_STATUSES = ["new", "confirmed", "processing", "sent", "done", "cancelled"] as const;
export type OrderStatus = (typeof ORDER_STATUSES)[number];
export type OrderLine = { id: string; kind: ItemKind; slug: string; title: L; qty: number; price: number | null };

export const REQUEST_STATUSES = ["new", "seen", "answered", "closed"] as const;
export type RequestStatus = (typeof REQUEST_STATUSES)[number];
export const REQUEST_KINDS = ["edit", "translate", "write", "design", "publish", "digital", "org", "intl", "other", "message"] as const;
export type RequestKind = (typeof REQUEST_KINDS)[number];

/** what every Server Action answers */
export type Result<T = object> = ({ ok: true; message?: string } & T) | { ok: false; error: string; field?: string };
