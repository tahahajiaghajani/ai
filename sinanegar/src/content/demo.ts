import type { Item, Post, Work } from "@/lib/types";
import { seedPic } from "@/content/photos";

/**
 * What the site shows while no database is connected (a preview): every entry is marked «نمونه» on the page.
 * The services are the owner's own list and are also written into a new database once (src/lib/seed.ts);
 * the sample books carry no price — nothing here states a fact the owner did not give.
 */
const none = { fa: "", en: "" };
const sampleNote = {
  fa: "نمونۀ نمایشی است؛ مشخصات، تصویر جلد و قیمت از پنل مدیریت وارد می‌شود.",
  en: "A sample entry; details, cover and price are entered in the admin panel.",
};

export const SERVICE_SEEDS: { slug: string; title: { fa: string; en: string }; byline: { fa: string; en: string }; summary: { fa: string; en: string } }[] = [
  {
    slug: "editing",
    title: { fa: "ویرایش", en: "Editing" },
    byline: { fa: "خدمات نشر", en: "Publishing services" },
    summary: { fa: "ویرایش و بازخوانی متن، پیش از آن‌که به چاپ سپرده شود. حجم و موضوع اثر را بنویسید تا زمان و هزینه را اعلام کنیم.", en: "Editing and proofreading before a text goes to press. Tell us the length and subject; we will reply with time and cost." },
  },
  {
    slug: "translation",
    title: { fa: "ترجمه", en: "Translation" },
    byline: { fa: "خدمات نشر", en: "Publishing services" },
    summary: { fa: "ترجمۀ متن‌های علمی، ادبی و فرهنگی. زبان مبدأ و مقصد و حجم متن را بنویسید.", en: "Translation of scholarly, literary and cultural texts. Tell us the languages and the length." },
  },
  {
    slug: "typesetting",
    title: { fa: "حروف‌نگاری و صفحه‌آرایی", en: "Typesetting and page layout" },
    byline: { fa: "خدمات نشر", en: "Publishing services" },
    summary: { fa: "حروف‌نگاری و صفحه‌آرایی کتاب، فرهنگ و نشریه؛ از متن خام تا نسخۀ آمادۀ چاپ.", en: "Typesetting and layout of books, dictionaries and journals — from raw text to print-ready pages." },
  },
  {
    slug: "cover-design",
    title: { fa: "طراحی جلد", en: "Cover design" },
    byline: { fa: "خدمات نشر", en: "Publishing services" },
    summary: { fa: "طراحی جلد کتاب، هماهنگ با متن و مخاطب اثر.", en: "Book cover design, in keeping with the text and its readers." },
  },
  {
    slug: "content",
    title: { fa: "آماده‌سازی و تولید محتوا", en: "Preparation and content production" },
    byline: { fa: "خدمات نشر", en: "Publishing services" },
    summary: { fa: "تألیف، آماده‌سازی و تولید محتوا برای کتاب، نشریه و رسانه‌های دیجیتال.", en: "Writing, preparing and producing content for books, journals and digital media." },
  },
  {
    slug: "digital",
    title: { fa: "طراحی سایت و اپلیکیشن", en: "Website and application design" },
    byline: { fa: "خدمات دیجیتال", en: "Digital services" },
    summary: { fa: "طراحی سایت، طراحی و توسعۀ اپلیکیشن و راهکارهای دیجیتال؛ محتوا، زبان، طراحی و فناوری در یک محصول.", en: "Websites, application design and development, digital solutions — content, language, design and technology in one product." },
  },
];

const service = (s: (typeof SERVICE_SEEDS)[number], i: number): Item => ({
  id: `demo-service-${i}`,
  kind: "service",
  slug: s.slug,
  title: s.title,
  byline: s.byline,
  summary: s.summary,
  body: none,
  price: null,
  oldPrice: null,
  available: true,
  specs: {},
  cover: null,
  gallery: [],
  featured: i < 3,
  parts: [],
  demo: true,
});

const book = (i: number, slug: string, fa: string, en: string, genreFa: string, genreEn: string): Item => ({
  id: `demo-book-${i}`,
  kind: "book",
  slug,
  title: { fa, en },
  byline: { fa: `سینا حاجی‌آقاجانی · ${genreFa}`, en: `Sina Haji-Aghajani · ${genreEn}` },
  summary: sampleNote,
  body: none,
  price: null,
  oldPrice: null,
  available: true,
  specs: { author: "سینا حاجی‌آقاجانی" },
  cover: null,
  gallery: [],
  featured: true,
  parts: [],
  demo: true,
});

/** one digital work, so the shop's digital shelf and the outline of its parts can be seen before anything is entered */
const audio: Item = {
  id: "demo-audio-1",
  kind: "audio",
  slug: "sample-audio-book",
  title: { fa: "کتاب صوتی نمونه", en: "A sample audiobook" },
  byline: { fa: "اثر دیجیتال · نمونۀ نمایشی", en: "Digital work · sample entry" },
  summary: {
    fa: "نمونه‌ای برای دیدن شکل آثار دیجیتال: فصل‌ها این‌جا فهرست می‌شوند، بخش «نمونه» را همه می‌شنوند و بقیه برای عضوی باز می‌شود که اثر را سفارش داده است.",
    en: "A sample to show the shape of a digital work: its chapters are listed here, the “sample” is open to everyone, and the rest is opened for the member who ordered it.",
  },
  body: none,
  price: null,
  oldPrice: null,
  available: true,
  specs: {},
  cover: null,
  gallery: [],
  featured: false,
  parts: [
    { id: "demo-part-1", kind: "audio", title: { fa: "فصل یکم", en: "Chapter one" }, seconds: 0, size: 0, ext: "mp3", sample: true },
    { id: "demo-part-2", kind: "audio", title: { fa: "فصل دوم", en: "Chapter two" }, seconds: 0, size: 0, ext: "mp3", sample: false },
    { id: "demo-part-3", kind: "file", title: { fa: "دفترچۀ همراه", en: "Companion booklet" }, seconds: 0, size: 0, ext: "pdf", sample: false },
  ],
  demo: true,
};

export const DEMO_ITEMS: Item[] = [
  book(1, "yaddasht-e-mikhail", "یادداشت میخائیل", "Yāddāsht-e Mikhāil", "رمان", "novel"),
  book(2, "hadis-e-sine-ye-sina", "حدیث سینۀ سینا", "Hadis-e Sine-ye Sina", "شعر", "poetry"),
  book(3, "owham-e-damangir", "اوهام دامنگیر", "Owhām-e Dāmangir", "شعر", "poetry"),
  book(4, "forsat-nabud", "فرصت نبود", "Forsat Nabud", "شعر", "poetry"),
  audio,
  ...SERVICE_SEEDS.map(service),
];

export const DEMO_WORKS: Work[] = [
  {
    id: "demo-work-1",
    type: "book",
    slug: "divan-e-hafez",
    title: { fa: "دیوان حافظ", en: "The Divan of Hafez" },
    byline: { fa: "به تصحیح دکتر سلیم نیساری", en: "Edited by Dr Salim Neysari" },
    summary: {
      fa: "تصحیحی که نتیجۀ پنجاه سال زحمت مستمر و به‌طور وسواس‌گونه‌ای دقیق بود و مصحح آن، پس از سال‌ها ترس از غلط‌های چاپی، انتشارش را به سینانگار سپرد.",
      en: "An edition that was the fruit of fifty years of continuous, almost obsessively precise labour — entrusted to Sinanegar by its editor after years of dreading printing errors.",
    },
    body: sampleNote,
    specs: { editor: "دکتر سلیم نیساری" },
    cover: null,
    gallery: [],
    file: null,
    link: "",
    demo: true,
  },
  {
    id: "demo-work-2",
    type: "book",
    slug: "name-ye-farhangestan",
    title: { fa: "نامۀ فرهنگستان", en: "Nāme-ye Farhangestān" },
    byline: { fa: "امور فنی نشریه", en: "Technical production of the journal" },
    summary: {
      fa: "انجام بی‌نقص امور فنی این نشریۀ وزین، نقطۀ اوج راهی بود که سینانگار با شعار «انجام کارهای دشوار» آغاز کرده بود.",
      en: "The flawless technical production of this distinguished journal was the height of the course Sinanegar began with its motto, “doing the difficult work”.",
    },
    body: sampleNote,
    specs: {},
    cover: null,
    gallery: [],
    file: null,
    link: "",
    demo: true,
  },
];

export const DEMO_POSTS: Post[] = [
  {
    id: "demo-post-1",
    slug: "signing-night",
    title: { fa: "شب امضای «یادداشت میخائیل»", en: "The signing night of “Yāddāsht-e Mikhāil”" },
    excerpt: { fa: "قابی از یک شب کتاب؛ این یادداشت نمونه است و متن رویدادها از پنل مدیریت نوشته می‌شود.", en: "A frame from an evening of books. This is a sample note; events are written in the admin panel." },
    body: {
      fa: "این یک رویداد نمونه است تا شکل صفحه دیده شود.\n\nدر پنل مدیریت می‌توانید برای هر رویداد عنوان، تاریخ، جای برگزاری، متن و یک یا چند تصویر بگذارید.\n\n> هر رویداد، سطری است در کارنامۀ یک ناشر.",
      en: "This is a sample event, here to show the shape of the page.\n\nIn the admin panel each event can have a title, a date, a place, a text and one or more pictures.",
    },
    place: none,
    date: "",
    publishedAt: "2026-12-01T08:00:00.000Z",
    tags: ["نمونه"],
    cover: seedPic("p06"),
    gallery: [seedPic("p07")!, seedPic("p10")!],
    pinned: false,
    demo: true,
  },
  {
    id: "demo-post-2",
    slug: "heute-journal",
    title: { fa: "در قاب heute journal", en: "On heute journal" },
    excerpt: { fa: "قابی از گفت‌وگو با شبکۀ ZDF؛ یادداشت نمونه.", en: "A frame from a conversation with ZDF. A sample note." },
    body: { fa: "این یک رویداد نمونه است تا شکل صفحه دیده شود.", en: "This is a sample event, here to show the shape of the page." },
    place: none,
    date: "",
    publishedAt: "2026-11-20T08:00:00.000Z",
    tags: ["نمونه"],
    cover: seedPic("p09"),
    gallery: [],
    pinned: false,
    demo: true,
  },
];
