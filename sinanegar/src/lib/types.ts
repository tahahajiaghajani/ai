import type { L } from "@/lib/i18n";

/** a picture ready for <img srcset> */
export type Pic = { src: string; srcset: string; w: number; h: number; blur?: string | null; id?: string };
export type FileRef = { id: string; url: string; name: string; size: number };

export const SPEC_KEYS = ["author", "translator", "editor", "narrator", "publisher", "edition", "year", "pages", "duration", "format", "binding", "printRun", "isbn", "language"] as const;
export type SpecKey = (typeof SPEC_KEYS)[number];
export type Specs = Partial<Record<SpecKey, string>>;

/** what the shop carries: a printed book, four kinds of digital work, and services to order */
export const ITEM_KINDS = ["book", "audio", "podcast", "ebook", "digital", "service"] as const;
export type ItemKind = (typeof ITEM_KINDS)[number];
export const DIGITAL_KINDS: readonly ItemKind[] = ["audio", "podcast", "ebook", "digital"];
/** a digital work is read or heard on the site by the members it has been opened for */
export const isDigital = (kind: string): boolean => (DIGITAL_KINDS as readonly string[]).includes(kind);

/** one part of a digital work: a chapter or episode to hear, a file to open, or pages to read on the site */
export const PART_KINDS = ["audio", "file", "text"] as const;
export type PartKind = (typeof PART_KINDS)[number];
/** what anyone may know about a part (never where its bytes are) */
export type PartInfo = { id: string; kind: PartKind; title: L; seconds: number; size: number; ext: string; sample: boolean };

export type Item = {
  id: string;
  kind: ItemKind;
  slug: string;
  title: L;
  byline: L;
  summary: L;
  body: L;
  /** toman; null = quoted after review; 0 = free */
  price: number | null;
  oldPrice: number | null;
  /** false only when stock is tracked and has run out (the count itself never leaves the server) */
  available: boolean;
  specs: Specs;
  cover: Pic | null;
  gallery: Pic[];
  featured: boolean;
  /** the parts of a digital work, in order (empty for books and services) */
  parts: PartInfo[];
  demo?: boolean;
};

export const WORK_TYPES = ["book", "article", "audio", "podcast", "ebook", "library"] as const;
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

/** a signed-in member, as the pages may know them */
export type Member = { id: string; name: string; phone: string; email: string };

export const ORDER_STATUSES = ["new", "confirmed", "processing", "sent", "done", "cancelled"] as const;
export type OrderStatus = (typeof ORDER_STATUSES)[number];
/** `counted`: the order holds stock of this line (taken when it was placed, given back when it is cancelled) */
export type OrderLine = { id: string; kind: ItemKind; slug: string; title: L; qty: number; price: number | null; counted?: boolean };

export const REQUEST_STATUSES = ["new", "seen", "answered", "closed"] as const;
export type RequestStatus = (typeof REQUEST_STATUSES)[number];
export const REQUEST_KINDS = ["edit", "translate", "write", "design", "publish", "digital", "org", "intl", "other", "message"] as const;
export type RequestKind = (typeof REQUEST_KINDS)[number];

/** what every Server Action answers */
export type Result<T = object> = ({ ok: true; message?: string } & T) | { ok: false; error: string; field?: string };
