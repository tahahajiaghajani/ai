#!/usr/bin/env node
/**
 * Run after `npm run build` (CI does, on a build with no variables): the build's environment must decide nothing.
 *
 * The site may be built before its variables are set and started with them. So a page must never be
 * prerendered for ever — it would keep the sample content it was built with — and a page that belongs to one
 * visitor, or to the manager, must never be prerendered at all — it would answer every visitor as the build
 * saw the first one. Both were real defects once; this reads the build's manifest and fails when one returns.
 */
import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const file = path.join(root, ".next", "prerender-manifest.json");

if (!existsSync(file)) {
  console.error("[check-build] no build found — run `npm run build` first.");
  process.exit(1);
}
const routes = JSON.parse(readFileSync(file, "utf8")).routes;
if (!routes || typeof routes !== "object" || !Object.keys(routes).length) {
  console.error("[check-build] the build's manifest lists no page: its shape has changed, and this check must follow it.");
  process.exit(1);
}

/** the same for every visitor and every database: these may stay as they were built */
const FIXED = /^\/(_not-found|_global-error|favicon\.ico|icon\.svg|apple-icon\.png)$/;
/** one visitor's pages, the panel and the API: written per request, never at build time */
const PRIVATE = /^\/(en\/)?(account|library|read|admin|api)(\/|$)/;

const kept = [];
const baked = [];
for (const [route, r] of Object.entries(routes)) {
  if (PRIVATE.test(route)) baked.push(route);
  else if (r?.initialRevalidateSeconds === false && !FIXED.test(route)) kept.push(route);
}

if (kept.length) {
  console.error(
    `[check-build] prerendered for ever (a build without the database would keep its sample content):\n  ${kept.join("\n  ")}\n` +
      "  Read through src/lib/data.ts (it gives such a page a short life) and never read the environment in a page.",
  );
}
if (baked.length) {
  console.error(
    `[check-build] prerendered although it belongs to one visitor or to the manager:\n  ${baked.join("\n  ")}\n` +
      "  Its first await must read the request: currentMember(), requireMember(), requireAdminPage(), cookies() or searchParams.",
  );
}
if (kept.length || baked.length) process.exit(1);
console.log(`[check-build] ${Object.keys(routes).length} prerendered pages: none is kept for ever, none is a visitor's own.`);
