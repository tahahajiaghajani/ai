import { faNum } from "@/lib/persian";
import type { AiCapability, AiPriority } from "./types";

export const CAPABILITY_LABELS: Record<AiCapability, string> = {
  chat: "گفتگو",
  chatLarge: "گفتگوی دقیق (مدل بزرگ)",
  embed: "بردار معنایی (embedding)",
  rerank: "رتبه‌بندی دوباره (rerank)",
};

export const PRIORITY_LABELS: Record<AiPriority, string> = {
  interactive: "تعاملی",
  standard: "عادی",
  background: "پس‌زمینه",
  bulk: "انبوه",
};
export const PRIORITIES: AiPriority[] = ["interactive", "standard", "background", "bulk"];

export const PRIORITY_COLORS: Record<AiPriority, string> = {
  interactive: "blue",
  standard: "cyan",
  background: "default",
  bulk: "purple",
};

/** State of a runtime role or a capability → label and AntD tag color. */
export const STATE_LABELS: Record<string, { label: string; color: string }> = {
  ready: { label: "آماده", color: "green" },
  loading: { label: "در حال بارگذاری مدل", color: "processing" },
  idle: { label: "آماده (بارگذاری با نخستین درخواست)", color: "blue" },
  unloaded: { label: "خارج از حافظه (بارگذاری با نخستین درخواست)", color: "blue" },
  backoff: { label: "در حال راه‌اندازی دوباره", color: "orange" },
  failed: { label: "خطا", color: "red" },
  stopped: { label: "متوقف", color: "default" },
  off: { label: "خاموش", color: "default" },
  unavailable: { label: "در دسترس نیست", color: "red" },
  queued: { label: "در صف", color: "default" },
  paused: { label: "در انتظار آزاد شدن منابع", color: "orange" },
  running: { label: "در حال پاسخ", color: "processing" },
  waiting: { label: "در صف", color: "default" },
};

export const stateLabel = (s?: string | null) => STATE_LABELS[s ?? ""]?.label ?? s ?? "—";
export const stateColor = (s?: string | null) => STATE_LABELS[s ?? ""]?.color ?? "default";

export const PRESSURE_LABELS: Record<string, { label: string; color: string }> = {
  normal: { label: "عادی", color: "green" },
  high: { label: "زیاد", color: "orange" },
  critical: { label: "بحرانی", color: "red" },
};

/** Every feature AI calls are made for, by the exact key the call sends (server: AiSettings.KnownFeatures). */
export const FEATURE_LABELS: Record<string, string> = {
  assistant: "دستیار هوشمند (گفتگو)",
  "forms.generate": "ساخت فرم از توضیح",
  "forms.extract": "پرکردن فرم از سند",
  "process.generate": "ساخت فرایند از توضیح",
  "process.compose.structure": "ساخت کامل فرایند: طراحی مراحل و مسئولان",
  "process.compose.forms": "ساخت کامل فرایند: طراحی فرم‌ها و فیلدها",
  "process.compose.repair": "ساخت کامل فرایند: اصلاح خودکار",
  "process.compose.review": "ساخت کامل فرایند: بازبینی نهایی",
  "process.case_summary": "خلاصهٔ پرونده",
  "process.ai_task": "وظیفهٔ هوش مصنوعی در فرایند",
  "docs.ask": "پرسش از اسناد",
  "docs.search": "جست‌وجوی معنایی اسناد",
  "docs.rerank": "رتبه‌بندی دوبارهٔ نتایج جست‌وجوی اسناد",
  "docs.embed": "نمایه‌سازی معنایی اسناد",
  "docs.summary": "خلاصهٔ اسناد",
  "reports.nl": "گزارش‌ساز زبان طبیعی",
  "reports.narrative": "روایت و پیشنهاد گزارش‌ها",
  "reports.insights": "پیشنهادهای بهبود از بینش‌ها",
  "query.rql": "تبدیل پرسش فارسی به جست‌وجوی پیشرفته (RQL)",
};

/** Switches saved under earlier keys (current key → earlier key; server: AiSettings.LegacyFeatureKeys). */
export const LEGACY_FEATURE_KEYS: Record<string, string> = {
  "process.case_summary": "process.summary",
  "process.ai_task": "process.task",
};

/** Is a feature switched on in saved settings (missing = on; a switch saved under its earlier key still counts). */
export function featureOn(features: Record<string, boolean>, key: string): boolean {
  return features[key] ?? (LEGACY_FEATURE_KEYS[key] ? features[LEGACY_FEATURE_KEYS[key]] : undefined) ?? true;
}

export const featureLabel = (f: string) => FEATURE_LABELS[f] ?? f;

export const STATUS_LABELS: Record<string, string> = {
  ok: "موفق",
  error: "خطا",
  timeout: "پایان مهلت",
  rejected: "ردشده (شلوغی یا سهمیه)",
  cancelled: "لغوشده",
};

export const TIER_LABELS: Record<string, string> = {
  lite: "سبک (لپ‌تاپ)",
  standard: "استاندارد",
  large: "بزرگ",
};

export const BACKEND_LABELS: Record<string, string> = {
  cpu: "پردازنده (CPU)",
  cuda: "NVIDIA CUDA",
  vulkan: "Vulkan (AMD/Intel/NVIDIA)",
};

/** 1536 → «۱٫۵ گیگابایت»; 512 → «۵۱۲ مگابایت» */
export function sizeText(mb: number | null | undefined): string {
  if (mb === null || mb === undefined) return "—";
  if (mb >= 1024) return `${faNum(mb / 1024, 1)} گیگابایت`;
  return `${faNum(Math.round(mb))} مگابایت`;
}

export const bytesText = (bytes: number | null | undefined) => (bytes === null || bytes === undefined ? "—" : sizeText(bytes / 1048576));

/** Seconds → «۱ دقیقه و ۵ ثانیه» */
export function secondsText(s: number | null | undefined): string {
  if (s === null || s === undefined) return "—";
  const v = Math.max(0, Math.round(s));
  if (v < 60) return `${faNum(v)} ثانیه`;
  const m = Math.floor(v / 60);
  const r = v % 60;
  if (m < 60) return r ? `${faNum(m)} دقیقه و ${faNum(r)} ثانیه` : `${faNum(m)} دقیقه`;
  return `${faNum(Math.floor(m / 60))} ساعت و ${faNum(m % 60)} دقیقه`;
}

export const msText = (ms: number | null | undefined) =>
  ms === null || ms === undefined ? "—" : ms < 1000 ? `${faNum(Math.round(ms))} میلی‌ثانیه` : `${faNum(ms / 1000, 1)} ثانیه`;
