# Fonts

All faces are self-hosted (no third-party request at runtime) and loaded with `next/font/local` in `src/fonts/fa.ts`, `en.ts` and `admin.ts` (one module per root layout, so that each preloads only its own faces). The files are the unmodified web builds of the upstream projects; their licences are in `licenses/`.

| File | Face | Source | Licence |
| --- | --- | --- | --- |
| `markazi-arabic.woff2`, `markazi-latin.woff2` | Markazi Text (variable 400–700) — Persian running text and headings | `@fontsource-variable/markazi-text` (Borna Izadpanah, Florian Runge, Fiona Ross) | SIL OFL 1.1 |
| `nahid.woff2` | Nahid — the typed voice (one weight, never bold) | `nahid-font` (Saber Rastikerdar) | Bitstream Vera licence; changes in the public domain; Roboto glyphs Apache-2.0 |
| `garamond.woff2`, `garamond-italic.woff2` | EB Garamond (variable 400–800) — English text and headings | `@fontsource-variable/eb-garamond` | SIL OFL 1.1 |
| `courier.woff2`, `courier-bold.woff2` | Courier Prime — English typed voice | `@fontsource/courier-prime` | SIL OFL 1.1 |
| `vazirmatn.woff2` | Vazirmatn (variable) — admin panel only | `@fontsource-variable/vazirmatn` | SIL OFL 1.1 |
