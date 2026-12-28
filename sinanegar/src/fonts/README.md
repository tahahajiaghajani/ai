# Fonts

All faces are self-hosted (no third-party request at runtime). The files live in `public/fonts/` and are declared once in `src/app/fonts.css` (plain `@font-face`, so a face is fetched only when a letter needs it); `index.ts` here lists the two faces each root layout preloads (`components/site/font-preload.tsx`). They are deliberately **not** loaded through `next/font`: its automatic preloading follows the bundler's stylesheet chunks, which made every page download the faces of the other language too.

The files are the web builds of the upstream projects, unmodified but for one: `markazi-arabic.v2.woff2` is Fontsource's Arabic file of Markazi Text with the letter «ۀ» (U+06C0) added, which the upstream face lacks (a browser would borrow that one letter from another font, out of line and unjoined, as in «کتابخانۀ»). `scripts/fonts/markazi-heh-yeh.py` makes it from the 5.3.1 file and says how; the letter is drawn as the face's own «ه» with its hamza, set by the face's own positioning, and every other table is copied unchanged. The OFL allows the change (Markazi Text has no Reserved Font Name). The licences are in `licenses/`. They are served with a one-year cache, so a changed font gets a new file name (`….v2.woff2`) in `public/fonts/`, `fonts.css` and `index.ts`.

| File | Face | Source | Licence |
| --- | --- | --- | --- |
| `markazi-arabic.v2.woff2`, `markazi-latin.v1.woff2` | Markazi Text (variable 400–700) — Persian running text and headings | `@fontsource-variable/markazi-text` (Borna Izadpanah, Florian Runge, Fiona Ross) | SIL OFL 1.1 |
| `nahid.v1.woff2` | Nahid — the typed voice (one weight, never bold) | `nahid-font` (Saber Rastikerdar) | Bitstream Vera licence; changes in the public domain; Roboto glyphs Apache-2.0 |
| `garamond.v1.woff2`, `garamond-italic.v1.woff2` | EB Garamond (variable 400–800) — English text and headings | `@fontsource-variable/eb-garamond` | SIL OFL 1.1 |
| `courier.v1.woff2`, `courier-bold.v1.woff2` | Courier Prime — English typed voice | `@fontsource/courier-prime` | SIL OFL 1.1 |
| `vazirmatn.v1.woff2` | Vazirmatn (variable) — admin panel only | `@fontsource-variable/vazirmatn` | SIL OFL 1.1 |
