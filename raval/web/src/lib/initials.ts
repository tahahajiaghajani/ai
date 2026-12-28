// The initials an avatar shows for a person (components/PersonAvatar): the first letters of the first and the last word of
// the name, leaving out the titles and honorifics written before it («دکتر کامران رستگار» → «کر», «سید محمد حسینی» → «مح»);
// Latin letters capital («Sara Amini» → «SA»); a name of one word its first letter. Nothing for a name without letters.
import { normalize } from "./persian";

/** Words written with a name that are not part of it, as normalize writes them (a dot after one is left out too). */
const HONORIFICS = new Set(
  ["دکتر", "مهندس", "سید", "سیده", "حاج", "حاجی", "حاجیه", "استاد", "آقا", "آقای", "خانم", "جناب", "سرکار", "پروفسور",
    "dr", "mr", "mrs", "ms", "miss", "prof", "eng"].map(normalize),
);

/** A letter: not the kashida (ـ), which only stretches the letters beside it. */
const LETTER = /(?!\u0640)\p{L}/u;

export function initials(name: string | null | undefined): string {
  const words = String(name ?? "").trim().split(/\s+/).filter((w) => LETTER.test(w));
  const named = words.filter((w) => !HONORIFICS.has(normalize(w).replace(/\.$/, "")));
  // a name that is only an honorific («دکتر») keeps it
  const use = named.length > 0 ? named : words;
  if (use.length === 0) return "";
  const first = (w: string) => w.match(LETTER)![0].toLocaleUpperCase("en");
  return use.length === 1 ? first(use[0]) : first(use[0]) + first(use[use.length - 1]);
}
