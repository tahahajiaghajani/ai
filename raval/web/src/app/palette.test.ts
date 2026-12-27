import { readdirSync, readFileSync } from "node:fs";
import { dirname, join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { theme as antdTheme } from "antd";
import { theme } from "./theme";

// One palette (docs/spec/DEMO.md §5): pages take their accents from the theme (app/theme.ts) through theme.useToken() or,
// in stylesheets, AntD's CSS variables — never colours of their own.
const src = join(dirname(fileURLToPath(import.meta.url)), "..");

function files(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((e) => {
    const path = join(dir, e.name);
    if (e.isDirectory()) return files(path);
    return /\.(tsx?|css)$/.test(e.name) && !/\.test\.tsx?$/.test(e.name) ? [path] : [];
  });
}

const sources = files(src).map((path) => ({ name: relative(src, path).split(sep).join("/"), text: readFileSync(path, "utf8") }));
const kind = (name: string) => (name.endsWith(".css") ? "css" : "ts");

/** The first look's accent and its tints, and AntD's default blue, which the theme replaced. */
const RETIRED = ["#1f4e8c", "#4a7bbf", "#e6f0ff", "#e8f0fb", "#eef4ff", "#f6f8fb", "#1677ff", "#e6f4ff"];

/** Where the look is defined: the theme's tokens and the one global stylesheet. */
const LOOK = ["app/theme.ts", "app/brand.css"];

/**
 * Colours that are data, not the app's look: what a chart, a figure, a file type or a person's choice is drawn in does not
 * follow the theme. Each file names the colours it may write, as colours() reads them ("all": the file is a palette); any
 * other colour a page writes fails, and so does a colour listed here that its file no longer writes, so that the list stays
 * true.
 */
const DATA_COLOURS: Record<string, "all" | string[]> = {
  // the colours people choose for board columns and workflow statuses
  "modules/forms/views/board.ts": "all",
  "modules/forms/workflow/model.ts": "all",
  // chart series, axes, the reports' status colours and the map's scale; the server's PDFs draw the same (ReportPdf.cs)
  "modules/reports/charts/options.ts": "all",
  // the colour tokens a report's visual gives its series and values, and the inks on them: the server's ChartPalette
  // (ChartColors.cs) has the same table, both read server/tests/Raval.Tests/Reports/chart-colors.json
  "modules/reports/charts/colors.ts": "all",
  // KPI cards' status colours and inks, the infographic's themes and figures: the same on the screen, in PNG and in PDF
  "modules/reports/reports.css": [
    "#257de0", "#1f2937", "#374151", "rgba(0,0,0,0.55)", "#f1fbf3", "#fffaeb", "#fdf2f2", "#d4f2d9", "#fdebb3", "#f8cfcf",
    "#dc3c3d", "#eef5fd", "#008a17", "#ecf7ee", "#6a4ce2", "#f1eefc", "#e76624", "#fdf1ea", "#475569", "#f1f5f9", "#d1d5db",
  ],
  // pictures people take away are drawn on white paper
  "modules/reports/charts/png.ts": ["#fff"],
  "modules/reports/charts/snapshot.ts": ["#ffffff"],
  // the AI usage page's charts: inks, grid, series, the requests' statuses and the shade under the pointer
  "modules/ai/admin/UsageTab.tsx": [
    "#191919", "#666666", "#e7e7e7", "#c2c2c2", "#257de0", "#f47230", "#0aac23", "#dc3c3d", "#fbb315", "#9c9c9c", "#ffffff", "rgba(0,0,0,0.04)",
  ],
  // the process map's activities and arrows, and the ink readable on the reports' warning amber
  "modules/analytics/charts.ts": ["#5c3d00", "#9aa4b2", "#eef5fd"],
  // BPMN diagrams' figures: each kind of element in its colours, the quiet tone of a case's diagram, labels' ink, the
  // shade under steps and the canvas's dots (the designer, the viewers and their tools read the same)
  "modules/process/bpmn/look.ts": "all",
  // file types as people know them (a PDF red, a sheet green) and folders
  "modules/documents/bits.tsx": ["#d4a017", "#c0392b", "#2b579a", "#217346", "#d24726", "#8e44ad"],
  // the ink a signature is drawn in is part of the signature's picture
  "components/forms/FormRenderer.tsx": ["#1a2b4c"],
};

/** CSS's colour keywords (transparent, currentColor and inherit are no colours of their own). */
const NAMED = (
  "aliceblue antiquewhite aqua aquamarine azure beige bisque black blanchedalmond blue blueviolet brown burlywood cadetblue " +
  "chartreuse chocolate coral cornflowerblue cornsilk crimson cyan darkblue darkcyan darkgoldenrod darkgray darkgreen darkgrey " +
  "darkkhaki darkmagenta darkolivegreen darkorange darkorchid darkred darksalmon darkseagreen darkslateblue darkslategray " +
  "darkslategrey darkturquoise darkviolet deeppink deepskyblue dimgray dimgrey dodgerblue firebrick floralwhite forestgreen " +
  "fuchsia gainsboro ghostwhite gold goldenrod gray green greenyellow grey honeydew hotpink indianred indigo ivory khaki " +
  "lavender lavenderblush lawngreen lemonchiffon lightblue lightcoral lightcyan lightgoldenrodyellow lightgray lightgreen " +
  "lightgrey lightpink lightsalmon lightseagreen lightskyblue lightslategray lightslategrey lightsteelblue lightyellow lime " +
  "limegreen linen magenta maroon mediumaquamarine mediumblue mediumorchid mediumpurple mediumseagreen mediumslateblue " +
  "mediumspringgreen mediumturquoise mediumvioletred midnightblue mintcream mistyrose moccasin navajowhite navy oldlace olive " +
  "olivedrab orange orangered orchid palegoldenrod palegreen paleturquoise palevioletred papayawhip peachpuff peru pink plum " +
  "powderblue purple rebeccapurple red rosybrown royalblue saddlebrown salmon sandybrown seagreen seashell sienna silver " +
  "skyblue slateblue slategray slategrey snow springgreen steelblue tan teal thistle tomato turquoise violet wheat white " +
  "whitesmoke yellow yellowgreen"
).split(" ");
const namedIn = (value: string) =>
  [...value.matchAll(/(?<![\w-])([a-z]+)(?![\w-])/gi)].map((m) => m[1].toLowerCase()).filter((w) => NAMED.includes(w));

/**
 * The colours a source writes — in hex, as rgb(), rgba(), hsl() or hsla() (lower case, no spaces), and by name: in a
 * stylesheet's declarations and in the strings of a component's style={{ … }} (elsewhere in code a name is a component's
 * preset, as a Tag's color="green", not a colour of the page's own). Comments aside, and AntD's CSS variables with their
 * fallbacks (the last test checks those).
 */
function colours(text: string, type: "css" | "ts" = "ts"): string[] {
  const code = text
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/(^|[^:"'`\\])\/\/.*$/gm, "$1")
    .replace(/var\(--ant-[a-z0-9-]+(?:,\s*(?:[^()]|\([^()]*\))+)?\)/gi, "");
  const found = [
    ...[...code.matchAll(/#[0-9a-f]{3,8}\b/gi)].map((m) => m[0].toLowerCase()),
    ...[...code.matchAll(/\b(?:rgba?|hsla?)\([^()]*\)/gi)].map((m) => m[0].toLowerCase().replace(/\s+/g, "")),
  ];
  if (type === "css")
    for (const m of code.matchAll(/(?<![\w-])[a-z-]+\s*:\s*([^;{}]+)/gi)) found.push(...namedIn(m[1].replace(/url\([^)]*\)|"[^"]*"|'[^']*'/g, "")));
  else
    for (const m of code.matchAll(/style=\{\{([^{}]*)\}\}/g))
      for (const str of m[1].matchAll(/"([^"]*)"|'([^']*)'|`([^`]*)`/g)) found.push(...namedIn(str[1] ?? str[2] ?? str[3]));
  return [...new Set(found)];
}

const allowed = (file: string, colour: string) => {
  const data = DATA_COLOURS[file];
  return data === "all" || !!data?.includes(colour);
};

const camel = (kebab: string) => kebab.replace(/-([a-z0-9])/g, (_, c: string) => c.toUpperCase());

describe("the app's palette", () => {
  it("has no accents of the first look left", () => {
    expect(sources.length).toBeGreaterThan(100);
    const found = sources.flatMap((f) => RETIRED.filter((c) => f.text.toLowerCase().includes(c) && !allowed(f.name, c)).map((c) => `${f.name}: ${c}`));
    expect(found).toEqual([]);
  });

  it("gives pages no colours of their own: the theme's tokens, or data named in DATA_COLOURS", () => {
    const found = sources
      .filter((f) => !LOOK.includes(f.name))
      .flatMap((f) => colours(f.text, kind(f.name)).filter((c) => !allowed(f.name, c)).map((c) => `${f.name}: ${c}`));
    expect(found).toEqual([]);
  });

  it("names in DATA_COLOURS only colours their files still write", () => {
    const stale = Object.entries(DATA_COLOURS).flatMap(([name, data]) => {
      const f = sources.find((s) => s.name === name);
      if (!f) return [`${name}: no such file`];
      const written = colours(f.text, kind(f.name));
      if (data === "all") return written.length ? [] : [`${name}: writes no colours`];
      return data.filter((c) => !written.includes(c)).map((c) => `${name}: ${c}`);
    });
    expect(stale).toEqual([]);
  });

  it("finds colours as a page writes them, not in comments or the CSS variables' fallbacks", () => {
    expect(colours(`a { color: #ABC; background: var(--ant-color-bg-container, #ffffff); } /* not #123456 */`, "css")).toEqual(["#abc"]);
    expect(colours(`const x = { color: "#d9d9d9" }; // was #eee\nconst url = "https://x/#fff";`)).toEqual(["#d9d9d9", "#fff"]);
    // colour functions, the CSS variables' fallbacks that are one aside
    expect(colours(`a { color: RGBA(0, 0, 0, 0.35); background: var(--ant-color-fill-tertiary, rgba(0,0,0,0.04)); box-shadow: 0 1px 2px hsl(220 10% 20% / 0.2); }`, "css"))
      .toEqual(["rgba(0,0,0,0.35)", "hsl(22010%20%/0.2)"]);
    expect(colours(`const box = { background: "rgb(250, 250, 250)", border: "1px dashed hsla(0, 0%, 0%, 0.08)" };`)).toEqual(["rgb(250,250,250)", "hsla(0,0%,0%,0.08)"]);
    // names: a stylesheet's values, a component's style — not property names, variables, selectors or a Tag's preset
    expect(colours(`.a:hover { white-space: nowrap; color: White; border: 1px solid var(--ant-purple-4, #b37feb); outline: 2px solid gold; }`, "css"))
      .toEqual(["white", "gold"]);
    expect(colours(`<span style={{ color: "white", border: "1px solid black" }} /><Tag color="green">ok</Tag>; const tag = { color: "red" };`))
      .toEqual(["white", "black"]);
  });

  it("reads the theme's tokens in stylesheets, with the theme's values to fall back on", () => {
    const token = antdTheme.getDesignToken(theme) as unknown as Record<string, unknown>;
    // a fallback may be a colour function: rgba(0,0,0,0.04)
    const uses = sources
      .flatMap((f) => [...f.text.matchAll(/var\(--ant-([a-z0-9-]+)(?:,\s*((?:[^()]|\([^()]*\))+))?\)/g)].map((m) => ({ file: f.name, key: camel(m[1]), fallback: m[2]?.trim() })));
    // the diagrams' highlights and the records page's views use them
    expect(uses.filter((u) => u.file === "modules/process/process.css").length).toBeGreaterThan(5);
    expect(uses.filter((u) => u.file === "modules/forms/views/views.css").length).toBeGreaterThan(5);
    for (const u of uses) {
      expect(typeof token[u.key], `${u.file}: --ant-${u.key} is no token of the theme`).toBe("string");
      // a stylesheet can be read outside AntD's scope of variables (body, prints, exported pictures): it says the value
      if (u.file.endsWith(".css") || u.fallback !== undefined)
        expect(u.fallback?.toLowerCase(), `${u.file}: the fallback of ${u.key}`).toBe(String(token[u.key]).toLowerCase());
    }
  });
});
