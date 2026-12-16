# Sinanegar Publishers — انتشارات سینانگار

The bilingual website of **Sinanegar Publishers** (Persian first at `/`, English at `/en`): the house's story told with four book-and-typewriter effects, a shop that **registers orders** (books, services and digital works; no payment gateway), membership with a personal **library** of the digital works opened for each member, published works, events, collaboration requests, and an **admin panel** at `/admin` for all of it.

A separate Next.js project inside this repository, with its own Vercel project (Root Directory `sinanegar`) and its own database tables (`sinanegar_*`). It talks plain PostgreSQL, so it runs on Supabase + Vercel today and on any Node host with any Postgres later.

- **راهنمای راه‌اندازی برای مالک سایت (فارسی):** [`docs/SETUP_FA.md`](docs/SETUP_FA.md)
- **هویت و قواعد طراحی (فارسی):** [`docs/BRAND_FA.md`](docs/BRAND_FA.md)
- Conventions for people and agents who change the code: [`CLAUDE.md`](CLAUDE.md)

## Quick start

```bash
npm install
cp .env.example .env.local   # optional: with nothing set, the site shows sample content
npm run dev
```

| Command | What it does |
| --- | --- |
| `npm run dev` | development server |
| `npm test` | unit tests (vitest; the database tests run on an in-process Postgres) |
| `npm run typecheck` | route types + `tsc` |
| `npm run build` | production build; passes with **no environment variable at all** |
| `npm start` | serves the finished build as a plain Node server (`scripts/start.mjs`; `PORT`, `HOST`) — for a host other than Vercel |
| `npm run sql` | re-bundles `supabase/migrations/*.sql` after adding a migration |

The app creates and upgrades its own tables on first connection. Environment variables are described in `.env.example`.

## What is where

- `src/app/(fa)`, `src/app/(en)/en`, `src/app/(admin)/admin`: the three root layouts (Persian, English, the panel).
- `src/components/fx`: the four signature effects (the typewriter, the logo written with a reed pen, the book that turns its pages, the journey into the page).
- `src/lib`: the data layer (orders, members, access to digital works, the vault of large files, notifier bots, settings).
- `src/content`: the publisher's own texts (`story.ts`, verbatim) and every interface word in both languages (`copy.ts`).

The repository is public: no secret, personal detail or identity document belongs in it. Contact details and all content are entered in the admin panel.
