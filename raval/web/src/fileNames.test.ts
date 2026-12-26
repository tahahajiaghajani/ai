// Windows — where Raval is built into its installer and runs — does not tell file names apart by case. Two paths that
// differ only in case are one file there (git cannot check both out), and two modules of one folder whose names differ
// only in case — «markdown.ts» beside «Markdown.tsx», or a folder «forms» beside «Forms.tsx» — are one module to an
// import there: «./markdown» finds «Markdown.tsx» and the build fails (TS1149, TS1261) while Linux builds it. Caught
// here, on every platform's tests.
import { readdirSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/** Folders that are built, installed or fetched, never committed. */
const SKIP = new Set(["node_modules", ".git", "bin", "obj", "dist", "coverage", "TestResults"]);
/** What an import without an extension may find: a script (its name without the extension) or a folder (its index). */
const MODULE = /\.(d\.ts|ts|tsx|mts|cts|js|jsx|mjs|cjs)$/;

type Entry = { path: string; name: string; dir: boolean };

function walk(dir: string, out: Entry[][] = []): Entry[][] {
  const here = readdirSync(dir, { withFileTypes: true })
    .filter((e) => !SKIP.has(e.name))
    .map((e) => ({ path: join(dir, e.name), name: e.name, dir: e.isDirectory() }));
  out.push(here);
  for (const e of here) if (e.dir) walk(e.path, out);
  return out;
}

/** Pairs in one folder whose keys are equal ignoring case and differ in case. */
function clashes(folders: Entry[][], key: (e: Entry) => string | null, root: string): string[] {
  const found: string[] = [];
  for (const entries of folders) {
    const seen = new Map<string, Entry[]>();
    for (const e of entries) {
      const k = key(e);
      if (k === null) continue;
      const same = seen.get(k.toLowerCase()) ?? [];
      for (const o of same) if (key(o) !== k) found.push(`${relative(root, o.path)} ↔ ${relative(root, e.path)}`);
      seen.set(k.toLowerCase(), [...same, e]);
    }
  }
  return found;
}

describe("file names", () => {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "../.."); // raval/
  const folders = walk(root);

  it("walks the product", () => {
    expect(folders.flat().length).toBeGreaterThan(500);
  });

  it("no two paths differ only in case", () => {
    expect(clashes(folders, (e) => e.name, root)).toEqual([]);
  });

  it("no two modules of a folder are one import apart only by case", () => {
    expect(clashes(folders, (e) => (e.dir ? e.name : MODULE.test(e.name) ? e.name.replace(MODULE, "") : null), root)).toEqual([]);
  });
});
