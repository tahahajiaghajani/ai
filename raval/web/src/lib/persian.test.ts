// The browser's search form of Persian text is the server's (PersianText.Normalize) and SQL's (core.fa_normalize): the
// cases of server/tests/Raval.Tests/Core/normalize-cases.json, which PersianNormalizeTests runs in C# and in SQL — hamza
// carriers («مسئول/مسؤول/مسوول», «رئیس/رییس», «مسائل/مسایل», «پائیز/پاییز»), Arabic letters, marks, digits and half spaces
// (a case's «index» is the documents' server-side search form, which the browser does not compute).
// Run: npx vitest run src/lib/persian.test.ts
import { describe, expect, it } from "vitest";
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { normalize } from "./persian";

interface Shared {
  cases: { text: string; normal: string; index?: string; why?: string }[];
  groups: string[][];
}

// the test file's own location when it is a file: URL, else the project folder vitest runs in (raval/web)
const CASES = "server/tests/Raval.Tests/Core/normalize-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const shared = JSON.parse(readFileSync(where, "utf8")) as Shared;

const show = (s: string) => [...s].map((c) => (/[\u0020-\u007E\u0621-\u064A\u067E-\u06CC]/.test(c) ? c : `\\u${c.charCodeAt(0).toString(16).toUpperCase().padStart(4, "0")}`)).join("");

describe("search normalisation", () => {
  it("folds every case as the server and SQL do", () => {
    expect(shared.cases.length).toBeGreaterThan(20);
    for (const c of shared.cases) expect(show(normalize(c.text)), `${show(c.text)}${c.why ? ` (${c.why})` : ""}`).toBe(show(c.normal));
  });

  it("lets the spellings of a word find each other", () => {
    for (const group of shared.groups) expect(new Set(group.map(normalize)).size, group.join(" / ")).toBe(1);
  });

  it("leaves normalised text as it is", () => {
    for (const c of shared.cases) expect(normalize(c.normal)).toBe(c.normal);
    expect(normalize(null)).toBe("");
    expect(normalize(1405)).toBe("1405");
  });
});
