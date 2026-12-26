// Iran's 31 provinces (ISO 3166-2:IR codes, the Statistical Centre of Iran's numbers): the option set a form's choice field
// and an org unit's «استان» take (value: the code, label: the Persian name), how a name matches one however it is written,
// and whether a report's grouping is by provinces (the map of Iran draws it). The same table and rules as the server's
// Modules/Reports/Provinces.cs: both read server/tests/Raval.Tests/Reports/province-cases.json.
import { normalize } from "./persian";

export interface Province {
  code: string;
  /** without «استان» */
  name: string;
  /** Natural Earth's (the bundled map's source) */
  en: string;
  /** other spellings people and other systems write */
  aliases: string[];
}

const P = (code: string, name: string, en: string, aliases: string[] = []): Province => ({ code, name, en, aliases });

export const PROVINCES: Province[] = [
  P("IR-00", "مرکزی", "Markazi"),
  P("IR-01", "گیلان", "Gilan", ["Guilan"]),
  P("IR-02", "مازندران", "Mazandaran", ["Mazanderan"]),
  P("IR-03", "آذربایجان شرقی", "East Azerbaijan", ["East Azarbaijan", "Azarbayjan-e Sharqi", "Azerbaijan Sharghi", "آذربایجان شرق"]),
  P("IR-04", "آذربایجان غربی", "West Azerbaijan", ["West Azarbaijan", "Azarbayjan-e Gharbi", "Azerbaijan Gharbi", "آذربایجان غرب"]),
  P("IR-05", "کرمانشاه", "Kermanshah", ["Kermanshahan"]),
  P("IR-06", "خوزستان", "Khuzestan", ["Khouzestan", "Khuzistan"]),
  P("IR-07", "فارس", "Fars"),
  P("IR-08", "کرمان", "Kerman"),
  P("IR-09", "خراسان رضوی", "Razavi Khorasan", ["Khorasan Razavi", "Khorasan-e Razavi"]),
  P("IR-10", "اصفهان", "Isfahan", ["Esfahan", "Ispahan"]),
  P("IR-11", "سیستان و بلوچستان", "Sistan and Baluchestan", ["Sistan and Baluchistan", "Sistan va Baluchestan", "Sistan-Baluchestan", "سیستان بلوچستان"]),
  P("IR-12", "کردستان", "Kurdistan", ["Kordestan", "Kurdestan"]),
  P("IR-13", "همدان", "Hamadan", ["Hamedan"]),
  P("IR-14", "چهارمحال و بختیاری", "Chaharmahal and Bakhtiari", ["Chahar Mahall and Bakhtiari", "Chaharmahal va Bakhtiari", "Chaharmahal-Bakhtiari", "چهارمحال بختیاری"]),
  P("IR-15", "لرستان", "Lorestan", ["Luristan"]),
  P("IR-16", "ایلام", "Ilam"),
  P("IR-17", "کهگیلویه و بویراحمد", "Kohgiluyeh and Boyer-Ahmad", ["Kohgiluyeh and Buyer Ahmad", "Kohgiluyeh va Boyer-Ahmad", "Kohkiluyeh and Boyer-Ahmad", "کهگیلویه بویراحمد"]),
  P("IR-18", "بوشهر", "Bushehr", ["Bushire"]),
  P("IR-19", "زنجان", "Zanjan"),
  P("IR-20", "سمنان", "Semnan"),
  P("IR-21", "یزد", "Yazd", ["Yezd"]),
  P("IR-22", "هرمزگان", "Hormozgan", ["Hormozgaan"]),
  P("IR-23", "تهران", "Tehran", ["Teheran"]),
  P("IR-24", "اردبیل", "Ardabil", ["Ardebil"]),
  P("IR-25", "قم", "Qom", ["Ghom", "Qum"]),
  P("IR-26", "قزوین", "Qazvin", ["Ghazvin"]),
  P("IR-27", "گلستان", "Golestan"),
  P("IR-28", "خراسان شمالی", "North Khorasan", ["Khorasan Shomali", "Khorasan-e Shomali"]),
  P("IR-29", "خراسان جنوبی", "South Khorasan", ["Khorasan Jonubi", "Khorasan-e Jonubi"]),
  P("IR-30", "البرز", "Alborz", ["Elburz"]),
];

/** The option set: the code as the value, the Persian name as the label. */
export const PROVINCE_OPTIONS = PROVINCES.map((p) => ({ value: p.code, label: p.name }));

/** Words a province's name may come with that say nothing of which one it is. */
const NOISE = new Set(["استان", "province"]);

/** A name as it is compared: normalised (`normalize`: yeh, kaf, alef, half-space, diacritics, case), without «استان», its
 * words run together (spaces, hyphens and the like dropped). */
export function provinceKey(text: unknown): string {
  return (normalize(text).match(/[\p{L}\p{Nd}]+/gu) ?? []).filter((w) => !NOISE.has(w)).join("");
}

const INDEX = (() => {
  const index = new Map<string, Province>();
  for (const p of PROVINCES)
    for (const name of [p.code, p.name, p.en, ...p.aliases]) {
      const key = provinceKey(name);
      const had = index.get(key);
      if (had && had !== p) throw new Error(`«${name}» names two provinces`);
      index.set(key, p);
    }
  return index;
})();

/** The province a text names, or null (a city, the old «خراسان», a bare number, anything else). */
export function matchProvince(text: unknown): Province | null {
  if (text === null || text === undefined || String(text).trim() === "") return null;
  return INDEX.get(provinceKey(text)) ?? null;
}

/** What a report result is made of, as far as provinces go (a QueryResult). */
interface Grouped {
  columns: { key: string; role: string; bucket?: string | null }[];
  rows: Record<string, any>[];
}

export interface ProvinceGrouping<R> {
  /** each row that names a province, and which */
  rows: { row: R; province: Province }[];
  /** the labels that named none (a warning under the map) */
  unmatched: string[];
}

/** The provinces of a result's groups: its single grouping (no time bucket) by provinces — at least three different ones,
 * and at least 80% of its groups (but «سایر» and empty ones) named a province by their label or value. Null when it is not. */
export function provinceGrouping<R extends Record<string, any>>(result: { columns: Grouped["columns"]; rows: R[] }): ProvinceGrouping<R> | null {
  const ds = result.columns.filter((c) => c.role === "dimension");
  if (ds.length !== 1 || ds[0].bucket) return null;
  const key = ds[0].key;
  const rows: { row: R; province: Province }[] = [];
  const unmatched: string[] = [];
  let considered = 0;
  for (const row of result.rows) {
    const value = row[key];
    if (row.isOther || value === null || value === undefined || String(value) === "") continue;
    considered++;
    const label = row[key + "Label"] ?? null;
    const p = matchProvince(label) ?? matchProvince(value);
    if (p) rows.push({ row, province: p });
    else unmatched.push(String(label ?? value));
  }
  const distinct = new Set(rows.map((x) => x.province.code)).size;
  return distinct >= 3 && rows.length >= 0.8 * considered ? { rows, unmatched } : null;
}
