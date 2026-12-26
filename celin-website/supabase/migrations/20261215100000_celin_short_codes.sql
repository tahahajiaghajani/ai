-- CELIN — membership and Pro codes of 4 digits. Idempotent; safe to run more than once.
--
-- New codes have 4 digits (9,000 numbers); older 12-digit codes keep working. With so few numbers, a number goes to
-- someone else again once its code has been revoked for a year (the site never hands out a number someone may still
-- type: src/lib/pro.ts issueCode). The unique index over every code's hash forbade that, so it gives way to:
-- 1. a unique index over the hashes of codes that are not revoked: two codes that can be used never share a number;
-- 2. a plain index over every hash, for the lookup of what someone typed (it may find the old revoked row and the
--    new one; the site takes the one that works).
-- 3. a trigger that keeps the tombstone of every deleted code someone may still type, in the delete's own transaction;
-- 4. a function that gives back a rate-limit slot in one step (the code attempts take one before a code is looked at).
-- The site works the same before this file runs: a revoked code's number is then never issued again, and the site
-- writes a deleted account's tombstones itself (it still does: one written twice is harmless).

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

-- ------------------------------------------------------------------ 3. a deleted code keeps its tombstone
-- A code someone may still type (not revoked, or revoked less than a year ago) that is deleted — with its account (on
-- delete cascade), by the site, or by hand in Supabase — is added to celin_settings 'retired_codes' = { list: [{ h,
-- at, e? }] }, the list src/lib/pro.ts reads before it hands out a number: h its hash, at when it was retired (its
-- revoked_at, else now), and for an older 12-digit code (its hint keeps 4 digits) e, the encrypted code: the site opens
-- it for the first four digits, which the database cannot hash. In the same transaction as the delete, so a code issued
-- while its account was being deleted is never lost. The upsert adds to the newest list (a concurrent write waits for
-- the row's lock), drops entries a year old or older, and moves updated_at on, so the site's own write (only over the
-- version it read) reads the list again.

-- the entries of a tombstone list that still block a number (one whose time cannot be read is dropped, never an error)
create or replace function public.celin_live_tombstones(p_list jsonb)
returns jsonb
language plpgsql
stable
set search_path = public
as $$
declare
  v_keep jsonb := '[]'::jsonb;
  v_item jsonb;
  v_at timestamptz;
begin
  if jsonb_typeof(p_list) is distinct from 'array' then
    return v_keep;
  end if;
  for v_item in select * from jsonb_array_elements(p_list) loop
    begin
      v_at := (v_item ->> 'at')::timestamptz;
    exception when others then
      v_at := null;
    end;
    if v_at > now() - interval '365 days' then
      v_keep := v_keep || jsonb_build_array(v_item);
    end if;
  end loop;
  return v_keep;
end;
$$;

create or replace function public.celin_retire_deleted_code()
returns trigger
language plpgsql
set search_path = public
as $$
declare
  v_at timestamptz := coalesce(old.revoked_at, now());
  v_new jsonb;
begin
  -- revoked a year ago or more: no one's any more (pro.ts REUSE_AFTER_DAYS)
  if v_at <= now() - interval '365 days' then
    return old;
  end if;
  v_new := jsonb_build_object('h', old.code_hash, 'at', to_char(v_at at time zone 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.MS"Z"'));
  if length(coalesce(old.hint, '')) = 4 and old.code_enc is not null then
    v_new := v_new || jsonb_build_object('e', old.code_enc);
  end if;
  insert into public.celin_settings as s (key, value, updated_at)
  values ('retired_codes', jsonb_build_object('list', jsonb_build_array(v_new)), now())
  on conflict (key) do update set
    value = jsonb_build_object('list', public.celin_live_tombstones(s.value -> 'list') || jsonb_build_array(v_new)),
    updated_at = greatest(now(), s.updated_at + interval '1 millisecond');
  return old;
end;
$$;

drop trigger if exists celin_pro_codes_retire_on_delete on public.celin_pro_codes;
create trigger celin_pro_codes_retire_on_delete
  before delete on public.celin_pro_codes
  for each row execute function public.celin_retire_deleted_code();

-- never called through the API; the trigger runs with the rights of whoever deletes, so the site's own deletes
-- (service_role: an account, a code taken back) need the helper too (a cascade runs as the table's owner)
revoke all on function public.celin_live_tombstones(jsonb) from public, anon, authenticated;
revoke all on function public.celin_retire_deleted_code() from public, anon, authenticated;
grant execute on function public.celin_live_tombstones(jsonb) to service_role;

-- ------------------------------------------------------------------ 4. a rate-limit slot given back in one step
-- A code attempt takes a slot of the failed-attempt budgets before the code is looked at (celin_hit_rate_limit) and
-- gives it back when the answer is not a failure (src/lib/rate-limit.ts release): one statement, so slots given back
-- side by side are never lost. Only within the window the key is in now (a window that started again keeps its count).
create or replace function public.celin_release_rate_limit(p_key text, p_window integer)
returns void
language sql
security definer
set search_path = public
as $$
  update celin_rate_limits set count = count - 1
  where key = p_key and count > 0 and window_start >= now() - make_interval(secs => p_window);
$$;

revoke all on function public.celin_release_rate_limit(text, integer) from public, anon, authenticated;
grant execute on function public.celin_release_rate_limit(text, integer) to service_role;

insert into public.celin_migrations (name) values ('20261215100000_celin_short_codes') on conflict (name) do nothing;

-- the API sees the change at once (Supabase also does this on its own)
notify pgrst, 'reload schema';
