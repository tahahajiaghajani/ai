import type { SpecKey } from "@/lib/types";

/**
 * One description of the three managed collections (shop, published works, «رویدادها»). The panel draws its
 * forms from it and the server validates and stores with it, so a field is added in one place.
 * A field's `name` is its column.
 */
export type FieldType = "text" | "area" | "rich" | "slug" | "int" | "bool" | "select" | "image" | "images" | "file" | "date" | "tags" | "specs";

export type Field = {
  name: string;
  label: string;
  type: FieldType;
  max?: number;
  required?: boolean;
  options?: [string, string][];
  hint?: string;
  ltr?: boolean;
  /** half width on wide screens */
  half?: boolean;
  /** shown only while another field has one of these values */
  when?: [string, string[]];
};

export type Group = { title: string; fields: Field[] };
export type EntityKey = "items" | "works" | "posts";

export type Entity = {
  key: EntityKey;
  table: string;
  /** cache tag of the public pages that show it */
  tag: string;
  /** the select field that splits the list into tabs */
  split?: string;
  title: string;
  one: string;
  groups: Group[];
};

const titles = (fa = "عنوان"): Field[] => [
  { name: "title_fa", label: fa, type: "text", max: 200, required: true, half: true },
  { name: "title_en", label: `${fa} (انگلیسی)`, type: "text", max: 200, ltr: true, half: true },
];

const slug: Field = { name: "slug", label: "نشانی صفحه", type: "slug", max: 80, ltr: true, hint: "اگر خالی بماند از روی عنوان ساخته می‌شود؛ فقط حروف لاتین، عدد و خط تیره." };

const pictures: Group = {
  title: "تصویرها",
  fields: [
    { name: "cover", label: "تصویر اصلی", type: "image" },
    { name: "gallery", label: "تصویرهای بیشتر", type: "images", hint: "ترتیب را با کشیدن یا دکمه‌های کنار هر تصویر عوض کنید." },
  ],
};

export const ITEM_KIND_LABELS: [string, string][] = [
  ["book", "کتاب چاپی"],
  ["audio", "کتاب صوتی"],
  ["podcast", "پادکست"],
  ["ebook", "کتاب دیجیتال"],
  ["digital", "اثر دیجیتال دیگر"],
  ["service", "خدمت"],
];

export const WORK_TYPE_LABELS: [string, string][] = [
  ["book", "کتاب"],
  ["article", "مقاله"],
  ["audio", "کتاب صوتی"],
  ["podcast", "پادکست"],
  ["ebook", "کتاب دیجیتال"],
  ["library", "کتابخانۀ دیجیتال"],
];

export const SPEC_LABELS: Record<SpecKey, { fa: string; en: string }> = {
  author: { fa: "نویسنده", en: "Author" },
  translator: { fa: "مترجم", en: "Translator" },
  editor: { fa: "ویراستار", en: "Editor" },
  narrator: { fa: "گوینده", en: "Narrator" },
  publisher: { fa: "ناشر", en: "Publisher" },
  edition: { fa: "نوبت چاپ", en: "Edition" },
  year: { fa: "سال انتشار", en: "Year" },
  pages: { fa: "شمار صفحه‌ها", en: "Pages" },
  duration: { fa: "مدت", en: "Duration" },
  format: { fa: "قطع", en: "Format" },
  binding: { fa: "نوع جلد", en: "Binding" },
  printRun: { fa: "شمارگان", en: "Print run" },
  isbn: { fa: "شابک", en: "ISBN" },
  language: { fa: "زبان", en: "Language" },
};

export const ENTITIES: Record<EntityKey, Entity> = {
  items: {
    key: "items",
    table: "sinanegar_items",
    tag: "shop",
    split: "kind",
    title: "فروشگاه",
    one: "کالا یا خدمت",
    groups: [
      {
        title: "شناسه",
        fields: [
          { name: "kind", label: "نوع", type: "select", options: ITEM_KIND_LABELS, required: true, half: true, hint: "برای آثار دیجیتال، پس از ذخیره «محتوای اثر» را بیفزایید." },
          slug,
          ...titles(),
          { name: "byline_fa", label: "پدیدآور یا سطر زیر عنوان", type: "text", max: 200, half: true },
          { name: "byline_en", label: "پدیدآور یا سطر زیر عنوان (انگلیسی)", type: "text", max: 200, ltr: true, half: true },
        ],
      },
      {
        title: "قیمت و موجودی",
        fields: [
          { name: "price", label: "قیمت (تومان)", type: "int", half: true, hint: "خالی = «پس از بررسی اعلام می‌شود». صفر برای اثر دیجیتال = رایگان (هر عضو خودش آن را به کتابخانه‌اش می‌افزاید)." },
          { name: "old_price", label: "قیمت پیش از تخفیف (تومان)", type: "int", half: true },
          { name: "stock", label: "موجودی", type: "int", half: true, hint: "خالی = بدون شمارش موجودی.", when: ["kind", ["book"]] },
          { name: "sort", label: "ترتیب نمایش", type: "int", half: true, hint: "عدد کوچک‌تر، بالاتر." },
        ],
      },
      {
        title: "متن",
        fields: [
          { name: "summary_fa", label: "معرفی کوتاه", type: "area", max: 600 },
          { name: "summary_en", label: "معرفی کوتاه (انگلیسی)", type: "area", max: 600, ltr: true },
          { name: "body_fa", label: "شرح کامل", type: "rich", max: 40000 },
          { name: "body_en", label: "شرح کامل (انگلیسی)", type: "rich", max: 40000, ltr: true },
        ],
      },
      { title: "شناسنامۀ اثر", fields: [{ name: "specs", label: "شناسنامه", type: "specs", when: ["kind", ["book", "audio", "podcast", "ebook", "digital"]] }] },
      pictures,
      {
        title: "انتشار",
        fields: [
          { name: "published", label: "در سایت نمایش داده شود", type: "bool" },
          { name: "featured", label: "در صفحۀ نخست بیاید", type: "bool" },
        ],
      },
    ],
  },
  works: {
    key: "works",
    table: "sinanegar_works",
    tag: "works",
    split: "type",
    title: "آثار منتشرشده",
    one: "اثر",
    groups: [
      {
        title: "شناسه",
        fields: [
          { name: "type", label: "گونه", type: "select", options: WORK_TYPE_LABELS, required: true, half: true },
          slug,
          ...titles(),
          { name: "byline_fa", label: "پدیدآور", type: "text", max: 200, half: true },
          { name: "byline_en", label: "پدیدآور (انگلیسی)", type: "text", max: 200, ltr: true, half: true },
        ],
      },
      {
        title: "متن",
        fields: [
          { name: "summary_fa", label: "چند سطر دربارۀ اثر", type: "area", max: 900 },
          { name: "summary_en", label: "چند سطر دربارۀ اثر (انگلیسی)", type: "area", max: 900, ltr: true },
          { name: "body_fa", label: "توضیح بیشتر", type: "rich", max: 40000 },
          { name: "body_en", label: "توضیح بیشتر (انگلیسی)", type: "rich", max: 40000, ltr: true },
        ],
      },
      { title: "شناسنامه", fields: [{ name: "specs", label: "شناسنامه", type: "specs" }] },
      {
        title: "پرونده و پیوند",
        fields: [
          { name: "file", label: "پرونده (PDF مقاله، تا ۴ مگابایت)", type: "file" },
          { name: "link", label: "پیوند", type: "text", max: 500, ltr: true, hint: "نشانی کامل با https:// — یا نشانی همین اثر در فروشگاه سایت، مثل ‎/shop/nam-e-asar" },
        ],
      },
      pictures,
      {
        title: "انتشار",
        fields: [
          { name: "published", label: "در سایت نمایش داده شود", type: "bool" },
          { name: "sort", label: "ترتیب نمایش", type: "int", half: true, hint: "عدد کوچک‌تر، بالاتر." },
        ],
      },
    ],
  },
  posts: {
    key: "posts",
    table: "sinanegar_posts",
    tag: "posts",
    title: "رویدادها",
    one: "رویداد",
    groups: [
      { title: "شناسه", fields: [...titles(), slug] },
      {
        title: "زمان و جا",
        fields: [
          { name: "event_date", label: "تاریخ رویداد", type: "date", half: true, hint: "اختیاری." },
          { name: "place_fa", label: "جای برگزاری", type: "text", max: 200, half: true },
          { name: "place_en", label: "جای برگزاری (انگلیسی)", type: "text", max: 200, ltr: true, half: true },
          { name: "tags", label: "برچسب‌ها", type: "tags", half: true, hint: "با ویرگول جدا کنید." },
        ],
      },
      {
        title: "متن",
        fields: [
          { name: "excerpt_fa", label: "چکیده", type: "area", max: 500 },
          { name: "excerpt_en", label: "چکیده (انگلیسی)", type: "area", max: 500, ltr: true },
          { name: "body_fa", label: "متن", type: "rich", max: 60000 },
          { name: "body_en", label: "متن (انگلیسی)", type: "rich", max: 60000, ltr: true },
        ],
      },
      pictures,
      {
        title: "انتشار",
        fields: [
          { name: "published", label: "منتشر شود", type: "bool" },
          { name: "pinned", label: "بالای فهرست بماند", type: "bool" },
        ],
      },
    ],
  },
};

export const fieldsOf = (e: Entity): Field[] => e.groups.flatMap((g) => g.fields);
export const isEntityKey = (v: string): v is EntityKey => v === "items" || v === "works" || v === "posts";
