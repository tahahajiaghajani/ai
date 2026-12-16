// Draws the link-preview picture (public/og.png, 1200×630) and the touch icon (src/app/apple-icon.png, 180×180)
// from the brand's own logo and faces. Not part of the build: run it by hand after the logo or the slogan changes,
// on a machine that has Playwright:  node scripts/share/build_share.mjs
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const { chromium } = require("playwright");
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const font = (f) => `url("data:font/woff2;base64,${readFileSync(path.join(root, "public/fonts", f.replace(/\.woff2$/, ".v1.woff2"))).toString("base64")}") format("woff2")`;
const logo = readFileSync(path.join(root, "public/brand/logo.svg"), "utf8");
const icon = readFileSync(path.join(root, "src/app/icon.svg"), "utf8");

const og = `<!doctype html><html lang="fa" dir="rtl"><head><meta charset="utf-8"><style>
@font-face { font-family: Markazi; src: ${font("markazi-arabic.woff2")}; font-weight: 400 700; }
@font-face { font-family: Nahid; src: ${font("nahid.woff2")}; }
@font-face { font-family: Courier; src: ${font("courier.woff2")}; }
* { box-sizing: border-box; margin: 0; }
body { width: 1200px; height: 630px; background: #fff; color: #151514; font-family: Markazi, serif; position: relative; overflow: hidden; }
.frame { position: absolute; inset: 34px; border: 1px solid #dcdad5; }
.crop { position: absolute; width: 22px; height: 22px; border: 0 solid #151514; }
.crop.a { inset-block-start: 22px; inset-inline-start: 22px; border-block-start-width: 1px; border-inline-start-width: 1px; }
.crop.b { inset-block-start: 22px; inset-inline-end: 22px; border-block-start-width: 1px; border-inline-end-width: 1px; }
.crop.c { inset-block-end: 22px; inset-inline-start: 22px; border-block-end-width: 1px; border-inline-start-width: 1px; }
.crop.d { inset-block-end: 22px; inset-inline-end: 22px; border-block-end-width: 1px; border-inline-end-width: 1px; }
.row { position: absolute; inset: 34px; display: flex; align-items: center; gap: 56px; padding: 0 78px; }
.mark { width: 300px; flex: none; }
.mark svg { display: block; width: 100%; height: auto; }
.words { flex: 1; }
.kicker { font-family: Nahid, monospace; font-size: 22px; color: #75726c; letter-spacing: 0; }
h1 { font-size: 104px; line-height: 1.12; font-weight: 700; margin-block: 6px 14px; }
.rule { width: 132px; height: 3px; background: #f26522; margin-block: 0 22px; }
p { font-size: 44px; line-height: 1.5; color: #4a4844; }
p b { color: #c74e11; font-weight: 500; }
.latin { position: absolute; bottom: 54px; left: 112px; font-family: Courier, monospace; font-size: 21px; color: #75726c; direction: ltr; }
.folio { position: absolute; bottom: 54px; right: 112px; font-family: Nahid, monospace; font-size: 21px; color: #b3b0aa; }
</style></head><body>
<div class="frame"></div><i class="crop a"></i><i class="crop b"></i><i class="crop c"></i><i class="crop d"></i>
<div class="row"><div class="mark">${logo}</div><div class="words">
<div class="kicker">انجام کارهای دشوار</div><h1>انتشارات سینانگار</h1><div class="rule"></div>
<p>از اندیشه تا واژه،<br>از واژه تا <b>افق‌های نو</b></p></div></div>
<div class="latin">Sinanegar Publishers</div><div class="folio">— ۱ —</div>
</body></html>`;

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1200, height: 630 }, deviceScaleFactor: 1 });
await page.setContent(og);
// a face is fetched only once a glyph asks for it: ask, then wait for all of them
await page.evaluate(async () => {
  await Promise.all(["700 100px Markazi", "400 40px Markazi", "22px Nahid", "21px Courier"].map((f) => document.fonts.load(f, "سینانگار Sinanegar")));
  await document.fonts.ready;
});
await page.screenshot({ path: path.join(root, "public/og.png") });
await page.setViewportSize({ width: 180, height: 180 });
// the touch icon is a full square (the phone rounds it itself): the mark of icon.svg on white, without its own corners
await page.setContent(`<!doctype html><body style="margin:0;background:#fff">${icon.replace(/rx="\d+"/, 'rx="0"').replace("<svg ", '<svg width="180" height="180" ')}</body>`);
await page.screenshot({ path: path.join(root, "src/app/apple-icon.png") });
await browser.close();
console.log("written: public/og.png, src/app/apple-icon.png");
