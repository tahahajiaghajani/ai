@AGENTS.md

# Sinanegar Publishers — the website (project memory)

`sinanegar/` is a **separate Next.js project** inside this repository: the bilingual website of **انتشارات سینانگار / Sinanegar Publishers** (Persian first, at `/`; English at `/en`), with a shop that only *registers orders* (no payment gateway), a members' library of digital works, and an admin panel at `/admin`. It has its own `package.json`, its own Vercel project (Root Directory `sinanegar`) and its own database tables (`sinanegar_*`).

The root `CLAUDE.md` describes the Task Flow app. Its **general** rules hold here (read the Next.js guide in `node_modules/next/dist/docs/` before writing code; secrets only in environment variables; **the repository is public — never commit personal data**; a database change is a new idempotent migration file). Its **Task Flow UI rules do not** (no `PageHeader`, `AppShell`, changelog, `assertActive`…).

Read `docs/SETUP_FA.md` (owner's setup) and `docs/BRAND_FA.md` (brand and design rules) before larger changes.

## Stack
- Next.js 16 App Router (Turbopack), React 19, TypeScript strict, Tailwind CSS v4, `pg` (plain PostgreSQL), `lenis` (smooth scroll), vitest + PGlite for tests.
- Next 16: `params`/`searchParams`/`cookies()`/`headers()` are **async**; error boundaries receive `retry`; `revalidateTag(tag, "max")`, `updateTag(tag)` and `refresh()` in Server Actions; `unstable_cache` for cached reads; `experimental.globalNotFound`. Type page props by hand (`{ params }: { params: Promise<{ slug: string }> }`).
- **The build must pass with no environment variable at all** (`src/lib/env.ts` is read lazily). Without `DATABASE_URL` the site shows the sample content of `src/content/demo.ts`, marked «نمونه».
- **The build's environment must not decide a page**: the site may be built with no variables and started with them. Never export `dynamic` or `revalidate` from a page and never read `process.env` in one; ask `hasDb()` / `membersEnabled()` / `adminConfigured()` only inside a function that runs per render. Catalogue pages stay static through `src/lib/data.ts`, which gives a page drawn without the database a life of one second (`brief`), so it is redrawn once the database is there (`scripts/start.mjs` visits such pages at start). A page of one visitor (account, library, read) or of the manager is dynamic whatever the build saw: its first await reads the request (`currentMember()`, `requireMember()`, `requireAdminPage()`, `cookies()`, `searchParams`). `node scripts/check-build.mjs` after a build checks both (CI runs it).

## Layout of the code
- `src/app/(fa)/…` and `src/app/(en)/en/…` are two root layouts; the public pages sit in their `(site)` groups (header + footer from `SiteChrome`). A route file is **thin**: it exports `generateMetadata` (`pageMeta(lang, path, title, description)` from `lib/seo.ts`) and renders a shared page body from `src/components/pages/*` with `lang`. Every public page exists in both trees.
- `src/app/(admin)/admin/…` is a third root layout (Persian, RTL, set in Vazirmatn, `globals.css` + `styles/admin.css`). Every panel page starts with `await requireAdminPage()`.
- `src/lib/` — the data layer (server-only unless stated): `db` (driver, self-migration, `hasDb()`), `data` (cached public reads: `getItems`, `getWorks`, `getPosts`, `getContact`, `getShop`, `getGallery`, `getStoryPhotos`), `entities` + `schema` (the three managed collections and the description the panel draws its forms from), `orders`, `requests`, `members`, `access`, `library`, `parts`, `vault`, `media` + `storage`, `settings`, `notify` (Telegram and Bale bots), `contact` (`channels()` — only the filled ones), `guard` + `rate-limit`, `admin-auth`, `i18n`, `seo`, `typeset`, `jalali`.
- `src/content/` — `copy.ts` (every interface word, both languages, same shape), `story.ts` (**the publisher's own texts, verbatim — never reword, never add a claim**), `demo.ts`, `photos.ts`.
- `src/components/` — `site/` (header, footer, icons, document), `fx/` (the four signature effects: typewriter, calligraphy logo, the book that turns its pages, the journey into the page), `ui/` (`Picture`, `Cover`, `Rich`, `form.tsx`), `pages/` (page bodies), and one folder per area (`shop/`, `member/`, `admin/` …).
- `supabase/migrations/*.sql` are bundled into `src/lib/migrations.generated.ts` by `npm run sql` (the build and the tests check the bundle is current). The app applies pending migrations itself on first connection.

## Languages and words
- Every visible word of the public site comes from `COPY[lang]` (`src/content/copy.ts`) — add a key to **both** languages when one is missing; never hard-code a sentence in a component. The panel is Persian only and keeps its words in its own components.
- Persian follows the house orthography: **«ۀ»** (خانۀ، دربارۀ), not «ه‌ی»; a literary, calm tone. English is British and plain. The brand in Latin is **Sinanegar**.
- Numbers, money and dates go through `num()`, `money()`, `date()` of `lib/i18n.ts` (Persian digits and the Jalali calendar in Persian). A two-language value is an `L = { fa, en }`; read it with `tr(lang, l)` (falls back to Persian; `fellBack()` tells when, so the phrase gets `lang="fa" dir="rtl"`).
- Links inside the site: `href(lang, "/shop")`. Latin or code inside Persian gets `className="ltr"`.

## Design
- White paper dominates; ink black and greys carry the text; **one orange in thin streaks only**. Use the tokens of `globals.css` (`var(--color-ink)`, `--color-paper`, `--color-muted`, `--color-ash`, `--color-line`, `--color-fog`, `--color-mist`, `--color-accent`, `--color-accent-deep` for orange text, `--color-accent-soft`) and never a raw colour in a component.
- Three voices: the book face (`--text-stack`), the typed face (`--type-stack`, classes `.t-type`, `.kicker`) for labels, folios, codes and anything a typewriter would say, and the calligraphy of the logo. The font files are in `public/fonts/`, declared once in `src/app/fonts.css` (plain `@font-face`, **not** `next/font` — see `src/fonts/README.md`); a root layout preloads only the two faces of its first screen (`<FontPreload set=…>`, `src/fonts/index.ts`). Type scale classes: `.t-display .t-title .t-head .t-sub .t-lede .t-small`.
- Shared classes live in `src/app/globals.css` (`.wrap`, `.wrap-text`, `.section`, `.runhead`, `.kicker`, `.btn`, `.btn-line`, `.btn-small`, `.link`, `.card`, `.grid-books`, `.cover`, `.index`, `.colophon`, `.tabs`/`.tab`, `.prose`, `.field`/`.input`, `.form-error`, `.receipt`, `.lines`, `.sum-row`, `.status`, `.stamp`, `.svc-grid`, `.shelf`, `.frames`, `.figure`, `.crop`, `.empty`, `.toast`, `.band-ink`, `.band-mist`, `.rule`, `.pencil`) and the effects in `fx.css`. Each area adds only what it needs in its own file under `src/app/styles/` (`forms`, `home`, `shop`, `content`, `contact`, `member`, `admin`) — new class names scoped to the area, **logical properties only** (the same CSS serves RTL and LTR), no redefinition of a shared class.
- Motion is quiet and bookish; everything works without JavaScript and with reduced motion (`useMotion()` in `components/fx/motion.ts`; elements with `data-reveal` fade in). Phones first: check 390 px.
- Pictures: `Picture` (responsive, blur placeholder) and `Cover` (a picture, or a typeset cover when there is none).

## Data, forms and safety
- Public reads are cached with tags `shop`, `works`, `posts`, `settings`; a panel action that changes them calls `updateTag(tag)` (and `refresh()` for the page it is on). Per-visitor state never goes into a cached page: the header reads the marker cookie `sn_in` on the client, and member-specific parts of a public page are client islands that ask a Server Action.
- Library functions return `Result<T>` (`{ ok: true, … } | { ok: false, error, field? }`) with the message already in the visitor's language; show `error` as it is.
- **Server Actions** live in `src/app/actions/*` (`"use server"`), one file per area, and export nothing but actions. A public action that writes checks `guarded(form)` and `overLimit(scope, limit, windowSec, subject?)` (`lib/guard.ts`) first; a form carries `<Guard />` (`components/ui/form.tsx`, with `Field`, `Submit`, `FormError`). Forms use `useActionState`, so they also work as plain posts.
- **Every admin action and admin route calls `await assertAdmin()` first**, whatever the library function below it does. Uploads are checked by their first bytes, never by name.
- Members: mobile number + password (scrypt), a signed 60-day cookie; `currentMember()`, `requireMember(lang, next)`. There is no SMS or e-mail service: numbers are not verified and a lost password is reset by the manager. After signing in or out on the client, call `authChanged()` (`components/site/header.tsx`).
- Digital works are shop items of kind `audio | podcast | ebook | digital` with **parts** (`audio`, `file`, `text`). A part reaches a browser only through `/api/part/<id>`, which checks the member's access (a `sample` part is open to all). Never print a storage address in a page.
- A contact channel the manager has not filled in is not drawn at all — neither its value nor its title.
- Privacy: the publishing licence scan is **not** in the repository (it carries personal data). Photo captions are neutral unless the owner supplies names; they are editable in the panel.

## Commands
- `npm run dev` · `npm run typecheck` · `npm test` · `npm run build` · `npm run sql` (after adding a migration).
- `npm start` serves a finished build as a plain Node server (`output: "standalone"` + `scripts/start.mjs`); Vercel does not use it.
