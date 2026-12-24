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

/** The first look's accent and its tints, and AntD's default blue, which the theme replaced. */
const RETIRED = ["#1f4e8c", "#4a7bbf", "#e6f0ff", "#e8f0fb", "#eef4ff", "#f6f8fb", "#1677ff", "#e6f4ff"];
/** Colours people choose for board columns and workflow statuses are data, not the app's accent. */
const DATA_PALETTES = ["modules/forms/views/board.ts", "modules/forms/workflow/model.ts"];

const camel = (kebab: string) => kebab.replace(/-([a-z0-9])/g, (_, c: string) => c.toUpperCase());

describe("the app's palette", () => {
  it("has no accents of the first look left", () => {
    expect(sources.length).toBeGreaterThan(100);
    const found = sources
      .filter((f) => !DATA_PALETTES.includes(f.name))
      .flatMap((f) => RETIRED.filter((c) => f.text.toLowerCase().includes(c)).map((c) => `${f.name}: ${c}`));
    expect(found).toEqual([]);
  });

  it("reads the theme's tokens in stylesheets, with the theme's values to fall back on", () => {
    const token = antdTheme.getDesignToken(theme) as unknown as Record<string, unknown>;
    const uses = sources
      .filter((f) => f.name.endsWith(".css"))
      .flatMap((f) => [...f.text.matchAll(/var\(--ant-([a-z0-9-]+)(?:,\s*([^)]+))?\)/g)].map((m) => ({ file: f.name, key: camel(m[1]), fallback: m[2]?.trim() })));
    // the diagrams' highlights and the records page's views use them
    expect(uses.filter((u) => u.file === "modules/process/process.css").length).toBeGreaterThan(5);
    expect(uses.filter((u) => u.file === "modules/forms/views/views.css").length).toBeGreaterThan(5);
    for (const u of uses) {
      expect(typeof token[u.key], `${u.file}: --ant-${u.key} is no token of the theme`).toBe("string");
      expect(u.fallback?.toLowerCase(), `${u.file}: the fallback of ${u.key}`).toBe(String(token[u.key]).toLowerCase());
    }
  });
});
