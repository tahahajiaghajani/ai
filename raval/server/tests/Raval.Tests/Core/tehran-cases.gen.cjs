// Generates tehran-cases.json (next to this file): Tehran's clock from the system's IANA tzdata (zdump), offsets rounded to
// whole minutes, and the Jalali calendar of the 33-year arithmetic (web/src/lib/jalali.ts, core.g2j, Jalali.ToJalali).
// Usage (Linux, with zdump): node tehran-cases.gen.cjs tehran-cases.json. Tehran's clock is fixed since 1401 (2022); run it
// again only when a tzdata release corrects Tehran's history, and update the tables of Core/Persian/TehranClock.cs,
// Migrations (core.tehran_offset) and web/src/lib/jalali.ts with it — the tests compare all three with this file. Add the
// correction to TehranCases.IanaCorrections (TehranTimeTests.cs) too: PostgreSQL's own data on Windows lags behind.
const { execFileSync } = require("child_process");
const fs = require("fs");

const out = process.argv[2];
const tzVersion = (() => {
  try { return fs.readFileSync("/usr/share/zoneinfo/tzdata.zi", "utf8").split("\n")[0].replace(/^# version /, ""); } catch { return "?"; }
})();

// ------------------------------------------------------------------ clock
const MONTHS = { Jan: 0, Feb: 1, Mar: 2, Apr: 3, May: 4, Jun: 5, Jul: 6, Aug: 7, Sep: 8, Oct: 9, Nov: 10, Dec: 11 };
const lines = execFileSync("zdump", ["-v", "-c", "1800,2100", "Asia/Tehran"], { encoding: "utf8" }).split("\n");
const rows = [];
for (const line of lines) {
  const m = /^Asia\/Tehran\s+\w+ (\w+)\s+(\d+) (\d+):(\d+):(\d+) (\d+) UT = .* gmtoff=(-?\d+)/.exec(line);
  if (!m) continue;
  const at = Date.UTC(+m[6], MONTHS[m[1]], +m[2], +m[3], +m[4], +m[5]);
  rows.push({ at, gmtoff: +m[7] });
}
// zdump prints each transition as the second before it and the transition itself
const initialOffset = Math.round(rows[0].gmtoff / 60);
const transitions = [];
let prev = initialOffset;
for (let i = 1; i < rows.length; i += 2) {
  const off = Math.round(rows[i].gmtoff / 60);
  if (rows[i].at - rows[i - 1].at !== 1000) throw new Error("unpaired zdump line near " + new Date(rows[i].at).toISOString());
  if (off === prev) continue; // LMT → TMT (1916): same offset
  transitions.push({ at: rows[i].at, offset: off });
  prev = off;
}

const iso = (ms) => new Date(ms).toISOString().replace(".000Z", "Z");
const wallIso = (ms) => new Date(ms).toISOString().slice(0, 19);
function offsetAt(ms) {
  let o = initialOffset;
  for (const t of transitions) if (ms >= t.at) o = t.offset;
  return o;
}
/** The rule of Jalali.FromTehran, fromTehran and core.tehran_instant: the offset at the instant the wall time gives with the
 * offset at the wall time read as UTC — a skipped time reads with the offset before the change, a repeated one with the
 * offset after it. */
const fromTehran = (wall) => wall - offsetAt(wall - offsetAt(wall) * 60000) * 60000;

const instants = [];
const add = (at, note) => instants.push({ at: iso(at), offset: offsetAt(at), tehran: wallIso(at + offsetAt(at) * 60000), ...(note ? { note } : {}) });
add(Date.UTC(1821, 2, 21, 12), "1200/01/01: local mean time, +03:25:44 read as +03:26");
add(Date.UTC(1930, 5, 15, 20, 34, 10), "+03:26: 00:00:10 on 1309/03/26 (PostgreSQL's own clock: 23:59:54 the day before)");
add(Date.UTC(1930, 5, 15, 20, 33, 59));
for (const t of transitions) {
  add(t.at - 60000);
  add(t.at - 1000);
  add(t.at);
  add(t.at + 60000);
}
add(Date.UTC(2023, 5, 15, 20, 0), "no daylight saving since 1401: 23:30");
add(Date.UTC(2025, 11, 1, 20, 30));
add(Date.UTC(2040, 6, 1, 12));
add(Date.UTC(2322, 2, 21, 12), "1700/12/30");

const walls = [];
const addWall = (wall, kind) => {
  const at = fromTehran(wall);
  if (walls.some((w) => w.tehran === wallIso(wall))) return;
  walls.push({ tehran: wallIso(wall), at: iso(at), kind });
};
addWall(Date.UTC(1930, 5, 16, 0, 0), "plain");
addWall(Date.UTC(1935, 5, 13, 0, 0), "plain"); // midnight of 1314/03/23 still had +03:26: the clocks jumped at 00:00:16
let before = initialOffset;
for (const t of transitions) {
  const b = before, a = t.offset;
  const lo = t.at + Math.min(a, b) * 60000, hi = t.at + Math.max(a, b) * 60000; // the wall times skipped or repeated
  const kind = a > b ? "skipped" : "repeated";
  addWall(lo - 60000, "plain");
  addWall(lo, kind);
  addWall(lo + Math.floor((hi - lo) / 2 / 60000) * 60000, kind);
  addWall(hi - 60000, kind);
  addWall(hi, "plain");
  before = a;
}
addWall(Date.UTC(2025, 11, 2, 0, 0), "plain");

// ------------------------------------------------------------------ calendar (web/src/lib/jalali.ts)
const div = (a, b) => ~~(a / b);
function toJalaali(gy, gm, gd) {
  const g_d_m = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334];
  const gy2 = gm > 2 ? gy + 1 : gy;
  let days = 355666 + 365 * gy + div(gy2 + 3, 4) - div(gy2 + 99, 100) + div(gy2 + 399, 400) + gd + g_d_m[gm - 1];
  let jy = -1595 + 33 * div(days, 12053);
  days %= 12053;
  jy += 4 * div(days, 1461);
  days %= 1461;
  if (days > 365) { jy += div(days - 1, 365); days = (days - 1) % 365; }
  const jm = days < 186 ? 1 + div(days, 31) : 7 + div(days - 186, 30);
  const jd = 1 + (days < 186 ? days % 31 : (days - 186) % 30);
  return { jy, jm, jd };
}
function toGregorian(jy, jm, jd) {
  jy += 1595;
  let days = -355668 + 365 * jy + div(jy, 33) * 8 + div((jy % 33) + 3, 4) + jd + (jm < 7 ? (jm - 1) * 31 : (jm - 7) * 30 + 186);
  let gy = 400 * div(days, 146097);
  days %= 146097;
  if (days > 36524) { gy += 100 * div(--days, 36524); days %= 36524; if (days >= 365) days++; }
  gy += 4 * div(days, 1461);
  days %= 1461;
  if (days > 365) { gy += div(days - 1, 365); days = (days - 1) % 365; }
  let gd = days + 1;
  const sal_a = [0, 31, (gy % 4 === 0 && gy % 100 !== 0) || gy % 400 === 0 ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
  let gm = 0;
  for (gm = 0; gm < 13 && gd > sal_a[gm]; gm++) gd -= sal_a[gm];
  return { gy, gm, gd };
}
const pad = (n, w = 2) => String(n).padStart(w, "0");
const gIso = (g) => `${pad(g.gy, 4)}-${pad(g.gm)}-${pad(g.gd)}`;
const jText = (y, m, d) => `${pad(y, 4)}/${pad(m)}/${pad(d)}`;

const firstDays = {};
for (let y = 1200; y <= 1701; y++) firstDays[y] = gIso(toGregorian(y, 1, 1));
const leapYears = [];
for (let y = 1200; y <= 1700; y++) {
  const len = (Date.parse(firstDays[y + 1]) - Date.parse(firstDays[y])) / 86400000;
  if (len === 366) leapYears.push(y);
  else if (len !== 365) throw new Error("year " + y + " has " + len + " days");
}
const dates = [];
const addDate = (jy, jm, jd, note) => {
  const g = toGregorian(jy, jm, jd);
  const back = toJalaali(g.gy, g.gm, g.gd);
  if (back.jy !== jy || back.jm !== jm || back.jd !== jd) throw new Error("no such day " + jText(jy, jm, jd));
  dates.push({ jalali: jText(jy, jm, jd), gregorian: gIso(g), ...(note ? { note } : {}) });
};
addDate(1200, 1, 1);
addDate(1210, 1, 1, "react-date-object's persian calendar starts 1210 a day later");
addDate(1309, 3, 26);
addDate(1314, 3, 23, "the day Tehran's clock left its local mean time");
addDate(1342, 1, 1, "react-date-object's persian calendar starts 1342 a day later");
addDate(1357, 11, 22);
addDate(1399, 12, 30);
addDate(1400, 1, 1);
addDate(1400, 1, 2, "the clocks went forward at its midnight");
addDate(1401, 6, 30, "the last change of the clocks");
addDate(1403, 12, 30);
addDate(1404, 1, 1);
addDate(1404, 12, 29);
addDate(1405, 9, 10);
addDate(1408, 12, 30);
addDate(1502, 12, 30, ".NET's PersianCalendar: 1502 is no leap year, 1503 is");
addDate(1503, 1, 1);
addDate(1503, 12, 29);
addDate(1504, 1, 1);
addDate(1535, 12, 30, ".NET's PersianCalendar: 1535 is no leap year, 1536 is");
addDate(1536, 1, 1);
addDate(1536, 12, 29);
addDate(1537, 1, 1);
addDate(1600, 12, 29);
addDate(1700, 12, 29);
addDate(1700, 12, 30);
const missing = [[1404, 12, 30], [1503, 12, 30], [1536, 12, 30], [1700, 13, 1], [1400, 7, 31]].map(([y, m, d]) => jText(y, m, d));

// ------------------------------------------------------------------ write, one entry per line
const j = (v) => JSON.stringify(v);
const text = `{
  "about": "Tehran's clock and the Jalali calendar, one data set for the server (Core/Persian: Jalali, TehranClock), SQL (core.tehran_time, core.tehran_instant, core.g2j, core.j2g) and the browser (web/src/lib/jalali.ts). Read by tests/Raval.Tests/Core/TehranTimeTests.cs (C# and SQL) and web/src/lib/jalali.test.ts; generated by tehran-cases.gen.cjs.",
  "clock": {
    "about": "Minutes Tehran is ahead of UTC: initialOffset until the first transition, then each transition's offset from its instant on. IANA Asia/Tehran (tzdata ${tzVersion}) in whole minutes (the local mean time +03:25:44 reads +03:26), daylight saving until it was abolished in 1401 (2022), +03:30 since.",
    "initialOffset": ${initialOffset},
    "transitions": [
${transitions.map((t) => `      ${j({ at: iso(t.at), offset: t.offset })}`).join(",\n")}
    ]
  },
  "instants": [
${instants.map((x) => `    ${j(x)}`).join(",\n")}
  ],
  "walls": {
    "about": "Tehran wall-clock times and their instants: a time the clocks skipped reads with the offset before the change, a time they repeated with the offset after it.",
    "cases": [
${walls.map((x) => `      ${j(x)}`).join(",\n")}
    ]
  },
  "calendar": {
    "about": "The 33-year arithmetic of the Jalali calendar. firstDays: the Gregorian date of 1 Farvardin of each year 1200-1701, which with the month lengths (31 x 6, 30 x 5, 29 or 30) fixes every day; leapYears: the years 1200-1700 whose Esfand has 30 days.",
    "dates": [
${dates.map((x) => `      ${j(x)}`).join(",\n")}
    ],
    "noSuchDays": ${j(missing)},
    "leapYears": ${j(leapYears)},
    "firstDays": {
${Object.entries(firstDays).map(([y, d]) => `      "${y}": "${d}"`).join(",\n")}
    }
  }
}
`;
JSON.parse(text);
fs.writeFileSync(out, text);
console.log(`transitions ${transitions.length}, instants ${instants.length}, walls ${walls.length}, leap years ${leapYears.length}, tzdata ${tzVersion}`);
