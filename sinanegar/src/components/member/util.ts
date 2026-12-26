import { fellBack, num, type L, type Lang } from "@/lib/i18n";
import { clock } from "@/lib/part-types";

/**
 * What a member form's action answers: the refusal (with the field it is about) or the good news. `values` hands
 * back what was typed — a form is cleared when its action returns, and nobody should write a name twice.
 */
export type FormState = { error?: string; field?: string; message?: string; values?: Record<string, string> } | null;

/** a phrase that had to stay Persian on an English page keeps its own language and direction */
export const own = (lang: Lang, l: L): { lang?: "fa"; dir?: "rtl" } => (fellBack(lang, l) ? { lang: "fa", dir: "rtl" } : {});

/** «۱:۰۲:۰۵» — a length or a position, in the page's digits */
export const timecode = (lang: Lang, seconds: number): string => num(lang, clock(seconds));
