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

The app creates and upgrades its own tables on first connection. Environment variables are described in `.env.example` and, for the owner, in section 8 of `docs/SETUP_FA.md`. In short: `DATABASE_URL` (without it, sample content marked «نمونه»), `ADMIN_PASSWORD` (10 characters or more, the one password of the panel), `APP_SECRET` (32 characters or more; without it membership and the members' library stay closed), `SITE_URL`, `CRON_SECRET` for the daily `/api/keepalive`, and the storage and vault choices. Off Vercel, behind a reverse proxy with HTTPS, also set `TRUSTED_PROXY_HEADER` to a header the proxy overwrites (for example `x-real-ip`). On Vercel (Root Directory `sinanegar`, Node `22.x` from `engines`, the same as CI), give the variables to Production only, so that previews show the sample content and never touch the real database; on Supabase, `DATABASE_URL` is the Transaction pooler string (port 6543).

What the site does not have, by design: no payment gateway (orders are registered and followed up by the publisher), no SMS or e-mail service (numbers are not verified; the manager resets passwords), one password for the panel.

## What is where

- `src/app/(fa)`, `src/app/(en)/en`, `src/app/(admin)/admin`: the three root layouts (Persian, English, the panel).
- `src/components/fx`: the four signature effects (the typewriter, the logo written as by a reed pen, the book that turns its pages, the journey into the page).
- `src/lib`: the data layer (orders, members, access to digital works, the vault of large files, notifier bots, settings, the daily sweep of unused uploads).
- `src/components/admin/nav.ts`: the map of the panel (its four groups and pages).
- `src/content`: the publisher's own texts (`story.ts`, verbatim) and every interface word in both languages (`copy.ts`).

The repository is public: no secret, personal detail or identity document belongs in it. Contact details and all content are entered in the admin panel.
