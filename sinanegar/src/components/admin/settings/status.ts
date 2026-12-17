import "server-only";
import { db, hasDb, pendingMigrations } from "@/lib/db";
import { env, SECRET_MIN } from "@/lib/env";
import { addressSource } from "@/lib/request";
import { faNum } from "@/lib/i18n";
import { membersEnabled } from "@/lib/members";
import { vaultHealth } from "@/lib/vault";

/**
 * The state of the installation, one line a thing, for «وضعیت سامانه». Asked on every request (never while
 * building), and nothing here ever carries a secret: a variable is only said to be set or not.
 */
export type Mark = "ok" | "warn" | "off";
export type StatusRow = { key: string; title: string; mark: Mark; state: string; text: string; vars: string[] };

const set = (name: string) => !!(process.env[name] || "").trim();
/** a store's own error text may quote an address: the page shows the words, not the address */
const plain = (detail: string) => detail.replace(/https?:\/\/\S+/gi, "…").slice(0, 200);

async function database(): Promise<StatusRow> {
  const base = { key: "db", title: "پایگاه‌داده", vars: ["DATABASE_URL", "DATABASE_SSL"] };
  if (!hasDb()) return { ...base, mark: "off", state: "پیکربندی نشده", text: "سایت با محتوای نمونه نمایش داده می‌شود و چیزی ذخیره نمی‌شود: نه سفارش، نه درخواست، نه عضو." };
  try {
    // the first query of a process also applies the table changes this database has not seen yet
    const d = await db();
    await d.query("select 1");
  } catch {
    return { ...base, mark: "warn", state: "پاسخ نمی‌دهد", text: "نشانی پایگاه‌داده گذاشته شده، ولی اتصال برقرار نشد. نشانی، گذرواژه و در دسترس بودن پایگاه را بازبینی کنید." };
  }
  const pending = await pendingMigrations();
  if (pending.length) return { ...base, mark: "warn", state: "وصل، با به‌روزرسانی‌های مانده", text: `${faNum(pending.length)} به‌روزرسانی جدول‌ها هنوز اعمال نشده است؛ با نخستین درخواست پس از راه‌اندازی دوباره اعمال می‌شود.` };
  return { ...base, mark: "ok", state: "وصل است", text: "جدول‌ها ساخته شده و به‌روزند؛ سایت خودش آن‌ها را می‌سازد و نو می‌کند." };
}

function pictures(): StatusRow {
  const fs = env.storage === "fs";
  return {
    key: "storage",
    title: "جای تصویرها",
    mark: "ok",
    state: fs ? "روی دیسک میزبان" : "درون پایگاه‌داده",
    text: fs ? "تصویرها و پرونده‌های کوچک در پوشه‌ای روی همین میزبان نگه داشته می‌شوند؛ از آن پوشه پشتیبان بگیرید." : "تصویرها و پرونده‌های کوچک در همان پایگاه‌داده می‌نشینند و با پشتیبان آن جابه‌جا می‌شوند (پیش‌فرض).",
    vars: ["STORAGE", "MEDIA_DIR"],
  };
}

async function digital(): Promise<StatusRow> {
  const h = await vaultHealth().catch(() => null);
  const base = { key: "vault", title: "مخزن آثار دیجیتال" };
  if (!h) return { ...base, mark: "warn", state: "ناشناخته", text: "وضعیت مخزن خوانده نشد.", vars: ["VAULT"] };
  const ceiling = `سقف هر پرونده ${faNum(Math.round(h.limit / 104857.6) / 10)} مگابایت است.`;
  if (h.kind === "local")
    return {
      ...base,
      mark: "warn",
      state: "همان جای تصویرها",
      text: `مخزن جداگانه‌ای وصل نیست؛ پرونده‌های آثار دیجیتال ${h.detail} نگه داشته می‌شوند. ${ceiling} برای کتاب صوتی و پرونده‌های بزرگ، مخزن Supabase یا S3 را وصل کنید.`,
      vars: ["SUPABASE_URL", "SUPABASE_SERVICE_ROLE_KEY", "S3_ENDPOINT", "S3_BUCKET", "S3_ACCESS_KEY_ID", "S3_SECRET_ACCESS_KEY", "VAULT_MAX_MB"],
    };
  const s3 = h.kind === "s3";
  const vars = s3 ? ["VAULT", "S3_ENDPOINT", "S3_BUCKET", "S3_ACCESS_KEY_ID", "S3_SECRET_ACCESS_KEY", "S3_REGION", "VAULT_MAX_MB"] : ["VAULT", "SUPABASE_URL", "SUPABASE_SERVICE_ROLE_KEY", "VAULT_BUCKET", "VAULT_MAX_MB"];
  const name = s3 ? "مخزن S3" : "Supabase Storage";
  if (!h.ok) return { ...base, mark: "warn", state: `${name}، بی‌پاسخ`, text: `مخزن پاسخ درستی نداد (${plain(h.detail)}). تا درست نشود، بارگذاری و پخش آثار دیجیتال کار نمی‌کند.`, vars };
  return { ...base, mark: "ok", state: `${name}، در دسترس`, text: `پرونده‌های آثار دیجیتال در مخزنی خصوصی نگه داشته می‌شوند و تنها از راه خود سایت به عضو می‌رسند. ${ceiling}`, vars };
}

function members(): StatusRow {
  const on = membersEnabled();
  return {
    key: "members",
    title: "عضویت",
    mark: on ? "ok" : "off",
    state: on ? "باز است" : "بسته است",
    text: on ? "بازدیدکنندگان می‌توانند عضو شوند، وارد شوند و «کتابخانۀ من» را ببینند." : "عضویت به پایگاه‌داده و کلید سایت نیاز دارد؛ تا آن زمان صفحه‌های عضویت یادداشتی آرام نشان می‌دهند.",
    vars: ["DATABASE_URL", "APP_SECRET"],
  };
}

function secret(): StatusRow {
  const own = !!env.appSecret;
  const short = env.appSecretShort;
  return {
    key: "secret",
    title: "کلید سایت",
    mark: own ? "ok" : "warn",
    state: own ? "جداگانه گذاشته شده" : short ? "کوتاه‌تر از اندازه" : "گذاشته نشده",
    text: own
      ? "نشست اعضا با این کلید امضا می‌شود و نشست مدیر با این کلید و گذرواژۀ مدیریت با هم؛ توکن ربات‌ها نیز با آن مهر می‌شود."
      : `${short ? "کلیدی که گذاشته‌اید کوتاه است و به کار گرفته نمی‌شود. " : ""}عضویت تا گذاشتن کلیدی دست‌کم ${faNum(SECRET_MIN)} نویسه‌ای بسته می‌ماند؛ گذرواژۀ مدیریت جای آن نمی‌نشیند، چون هر کوکی عضو راهی برای آزمودن آن گذرواژه می‌شد. پس از گذاشتن کلید، توکن ربات‌ها را یک بار دیگر وارد کنید.`,
    vars: ["APP_SECRET"],
  };
}

/** where the limiter of the public forms reads the visitor's address from (lib/request.ts) */
async function visitors(): Promise<StatusRow> {
  const src = await addressSource();
  const base = { key: "proxy", title: "نشانی بازدیدکنندگان", vars: ["TRUSTED_PROXY_HEADER"] };
  if (!src.header)
    return {
      ...base,
      mark: "warn",
      state: "ناشناخته",
      text: "میزبان نشانی بازدیدکننده را نمی‌گوید، پس سقف تلاش‌ها (سفارش، درخواست، عضویت، ورود) برای همۀ بازدیدکنندگان یکی و بسیار بالاتر شمرده می‌شود. بیرون از Vercel نام سرآیندی را که پراکسی شما نشانی واقعی را در آن می‌نویسد (و هر مقدار آمده از مرورگر را رویش می‌نویسد)، در TRUSTED_PROXY_HEADER بگذارید.",
    };
  if (!src.seen)
    return { ...base, mark: "warn", state: "سرآیند نرسید", text: `سرآیند «${src.header}» در همین درخواست نبود؛ نام آن را با پیکربندی پراکسی بسنجید. تا آن زمان همۀ بازدیدکنندگان یک شمارنده دارند.` };
  return { ...base, mark: "ok", state: src.own ? "از پراکسی خودتان" : "از Vercel", text: "سقف تلاش‌ها برای هر بازدیدکننده جدا شمرده می‌شود." };
}

function address(): StatusRow {
  const own = set("SITE_URL");
  const url = env.siteUrl;
  const local = /^https?:\/\/(localhost|127\.|\[::1\])/i.test(url);
  return {
    key: "url",
    title: "نشانی سایت",
    mark: local || !own ? "warn" : "ok",
    state: url,
    text: local
      ? "این نشانی تنها روی همین دستگاه کار می‌کند. در سایت اصلی، دامنۀ نهایی را بگذارید تا پیوندهای موتورهای جست‌وجو و پیش‌نمایش‌ها درست باشند."
      : own
        ? "پیوندهای ثابت، نقشۀ سایت و پیش‌نمایش پیوندها با این نشانی ساخته می‌شوند."
        : "نشانی از میزبان گرفته شده است؛ پس از وصل‌کردن دامنه، همان را این‌جا بگذارید.",
    vars: ["SITE_URL"],
  };
}

function cron(): StatusRow {
  const on = set("CRON_SECRET");
  return {
    key: "cron",
    title: "فراخوانی روزانه",
    mark: on ? "ok" : "off",
    state: on ? "با کلید بسته شده" : "بدون کلید",
    text: on ? "نشانی فراخوانی روزانه (بیدار نگه‌داشتن پایگاه‌داده و پاک‌کردن شمارنده‌های کهنه) تنها با این کلید پاسخ می‌دهد." : "فراخوانی روزانه بی‌کلید هم کار می‌کند و زیانی ندارد؛ با گذاشتن کلید، تنها زمان‌بند خودتان می‌تواند آن را صدا بزند.",
    vars: ["CRON_SECRET"],
  };
}

export async function systemStatus(): Promise<StatusRow[]> {
  const [d, v, p] = await Promise.all([database(), digital(), visitors()]);
  return [d, pictures(), v, members(), secret(), p, address(), cron()];
}
