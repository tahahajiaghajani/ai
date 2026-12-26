#!/usr/bin/env node
/**
 * Starts the production server of a finished build on a plain Node host: `npm run build`, then `npm start`.
 *
 * The build is a self-contained server in `.next/standalone` (see `output` in next.config.ts). It does not carry
 * the public files and the static assets, so they are put beside it first. The server listens on PORT (3000) and
 * on every interface, unless HOST names one — HOSTNAME is not read, because a container sets it to its own name.
 * Vercel does not use this file.
 */
import { cpSync, existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const out = path.join(root, ".next", "standalone");
const server = path.join(out, "server.js");

if (!existsSync(server)) {
  console.error("[sinanegar] no build found — run `npm run build` first.");
  process.exit(1);
}

cpSync(path.join(root, "public"), path.join(out, "public"), { recursive: true });
cpSync(path.join(root, ".next", "static"), path.join(out, ".next", "static"), { recursive: true });

process.env.HOSTNAME = process.env.HOST || "0.0.0.0";
await import(pathToFileURL(server).href);
if (process.env.DATABASE_URL) redrawSamplePages().catch(() => undefined);

/**
 * A build made before the variables were set holds pages drawn from the sample content. Each of them redraws
 * itself on its first visit once it is a second old (see `brief` in src/lib/data.ts), but that one visit
 * still receives the old page. So, once the database is known, the server visits those pages itself, before
 * a reader does: twice, a little more than a second apart, because a server started right after its build
 * finds them too young to redraw the first time. The list comes from the build's own manifest: should that
 * file ever change its shape, nothing is visited here and the pages simply heal on their first real visit.
 */
async function redrawSamplePages() {
  const manifest = JSON.parse(readFileSync(path.join(out, ".next", "prerender-manifest.json"), "utf8"));
  const paths = Object.entries(manifest.routes ?? {})
    .filter(([, r]) => typeof r?.initialRevalidateSeconds === "number" && r.initialRevalidateSeconds <= 60)
    .map(([p]) => p);
  if (!paths.length) return;
  const host = process.env.HOST && !["0.0.0.0", "::"].includes(process.env.HOST) ? process.env.HOST : "127.0.0.1";
  const base = `http://${host.includes(":") ? `[${host}]` : host}:${process.env.PORT || 3000}`;
  const visit = async (p) => void (await (await fetch(base + p, { redirect: "manual" })).arrayBuffer());
  // the server needs a moment before it listens
  for (let i = 0; ; i++) {
    try {
      await visit(paths[0]);
      break;
    } catch {
      if (i >= 40) return;
      await new Promise((r) => setTimeout(r, 250));
    }
  }
  for (const pause of [0, 1500]) {
    await new Promise((r) => setTimeout(r, pause));
    for (const p of paths) await visit(p).catch(() => undefined);
  }
  console.log(`[sinanegar] this build was made before the database was known: ${paths.length} pages were redrawn from it.`);
}
