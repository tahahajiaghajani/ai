import { faNum, latinDigits } from "@/lib/i18n";
import { clock, megabytes } from "@/lib/part-types";
import type { PartKind, Result } from "@/lib/types";

/** Small words and shapes of «آثار دیجیتال» (no server import: the client components use them too). */

/** the short mark of a part's kind in a list */
export const PART_MARK: Record<PartKind, string> = { audio: "شنیدنی", file: "پرونده", text: "خواندنی" };

/** «۳٫۸ مگابایت» from a number of bytes */
export function sizeFa(bytes: number): string {
  const s = megabytes(bytes);
  if (!s) return "";
  const [n, unit] = s.split(" ");
  return `${faNum(n).replace(".", "٫")} ${unit === "KB" ? "کیلوبایت" : "مگابایت"}`;
}

/** «۱:۰۲:۰۵» */
export const lengthFa = (seconds: number) => (seconds > 0 ? faNum(clock(seconds)) : "");

/** what the manager types as a length — «۴۲:۱۰», «1:05:30» or plain seconds — in seconds (0 when it is not one) */
export function typedSeconds(v: string): number {
  const t = latinDigits(v).trim();
  if (!t) return 0;
  if (!/^\d{1,6}(:\d{1,2}){0,2}$/.test(t)) return 0;
  return t.split(":").reduce((sum, part) => sum * 60 + Number(part), 0);
}

/** a first title from a file name: «01-chapter_one.mp3» → «01 chapter one» */
export const titleOf = (name: string) => name.replace(/\.[A-Za-z0-9]{1,5}$/, "").replace(/[-_]+/g, " ").replace(/\s+/g, " ").trim().slice(0, 200);

/** the host of a direct link, for the list (never the whole address in the row) */
export function hostOf(url: string): string {
  try {
    return new URL(url).host;
  } catch {
    return "";
  }
}

/** one part as the page hands it to the list (everything the manager may see; never where a stored file is) */
export type PartRow = {
  id: string;
  kind: PartKind;
  source: "upload" | "url" | "text";
  title_fa: string;
  title_en: string;
  url: string;
  body_fa: string;
  body_en: string;
  name: string;
  size: number;
  seconds: number;
  sample: boolean;
};

/**
 * What the actions of these pages answer to a form (a "use server" file exports nothing but actions). `at`
 * changes with every answer; a refusal carries back what was typed, for a form posted as a plain page.
 */
export type PartState = (Result<{ id?: string }> & { at: number; typed?: Record<string, string> }) | null;
