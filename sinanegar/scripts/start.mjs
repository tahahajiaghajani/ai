#!/usr/bin/env node
/**
 * Starts the production server of a finished build on a plain Node host: `npm run build`, then `npm start`.
 *
 * The build is a self-contained server in `.next/standalone` (see `output` in next.config.ts). It does not carry
 * the public files and the static assets, so they are put beside it first. The server listens on PORT (3000) and
 * on every interface, unless HOST names one — HOSTNAME is not read, because a container sets it to its own name.
 * Vercel does not use this file.
 */
import { cpSync, existsSync } from "node:fs";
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
