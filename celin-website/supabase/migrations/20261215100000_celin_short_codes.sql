-- CELIN — membership and Pro codes of 4 digits. Idempotent; safe to run more than once.
--
-- New codes have 4 digits (9,000 numbers); older 12-digit codes keep working. With so few numbers, a number goes to
-- someone else again once its code has been revoked for a year (the site never hands out a number someone may still
-- type: src/lib/pro.ts issueCode). The unique index over every code's hash forbade that, so it gives way to:
-- 1. a unique index over the hashes of codes that are not revoked: two codes that can be used never share a number;
-- 2. a plain index over every hash, for the lookup of what someone typed (it may find the old revoked row and the
--    new one; the site takes the one that works).
-- The site works the same before this file runs: a revoked code's number is then never issued again.

-- ------------------------------------------------------------------ 0. the tables this file changes
-- celin_pro_codes comes with the first file, celin_migrations with 20261024120000_celin_admin_fixes.sql. Without
-- them it stops here and nothing of it applies — the SQL Editor runs a pasted script as one transaction. Admin →
-- Connections → «کپی SQL» gives the missing files in order.
do $$
begin
  if to_regclass('public.celin_pro_codes') is null or to_regclass('public.celin_migrations') is null then
    raise exception 'CELIN short codes: run the earlier SQL files first'
      using hint = 'پنل ← اتصالات ← «کپی SQL» فایل‌های اجرانشده را به‌ترتیب می‌دهد.';
  end if;
end $$;

-- ------------------------------------------------------------------ 1. a number in use belongs to one code
create unique index if not exists celin_pro_codes_live_hash_key on public.celin_pro_codes (code_hash) where revoked_at is null;

-- ------------------------------------------------------------------ 2. the lookup by hash
create index if not exists celin_pro_codes_hash_idx on public.celin_pro_codes (code_hash);

-- the two indexes above stand first, so the table is never without them
drop index if exists public.celin_pro_codes_hash_key;

insert into public.celin_migrations (name) values ('20261215100000_celin_short_codes') on conflict (name) do nothing;

-- the API sees the change at once (Supabase also does this on its own)
notify pgrst, 'reload schema';
