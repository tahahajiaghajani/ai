-- The migrator's own bookkeeping table (created by src/lib/db.ts before any migration runs) was the one
-- sinanegar_* table without row level security. With RLS on and no policy, Supabase's Data API cannot read or
-- change it with a publishable key, and the Security Advisor no longer lists it. The site connects as the
-- table's owner, which RLS does not restrict, so nothing else changes.
alter table if exists sinanegar_migrations enable row level security;
