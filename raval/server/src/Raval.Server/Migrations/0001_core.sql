-- Raval core: schemas, settings, audit (hash chain), jobs (durable queue), blobs, notifications, Persian/Jalali SQL helpers.
-- Every migration is idempotent; never edit a shipped file, add a new one.

create extension if not exists pgcrypto;
create extension if not exists pg_trgm;
create extension if not exists citext;

create schema if not exists core;
create schema if not exists iam;
create schema if not exists forms;
create schema if not exists bpm;
create schema if not exists docs;
create schema if not exists ai;
create schema if not exists rpt;

-- settings: one jsonb document per section (defaults live in code)
create table if not exists core.settings (
  key         text primary key,
  value       jsonb not null,
  updated_at  timestamptz not null default now(),
  updated_by  uuid
);

-- audit: append-only, tamper-evident. Rows are written inside the business transaction; the sealer (AuditSealer)
-- then chains them: hash = sha256(seq | fields | prev_hash), so any edit or deletion breaks verification.
create table if not exists core.audit_log (
  id           bigserial primary key,
  at           timestamptz not null default now(),
  actor_id     uuid,
  actor_name   text,
  action       text not null,
  object_type  text,
  object_id    text,
  workspace_id uuid,
  ip           text,
  user_agent   text,
  details      jsonb,
  seq          bigint,          -- position in the hash chain (set by the sealer)
  prev_hash    bytea,
  hash         bytea
);
create index if not exists audit_log_at_idx on core.audit_log (at desc);
create index if not exists audit_log_actor_idx on core.audit_log (actor_id, at desc);
create index if not exists audit_log_object_idx on core.audit_log (object_type, object_id, at desc);
create index if not exists audit_log_action_idx on core.audit_log (action, at desc);
create unique index if not exists audit_log_seq_uq on core.audit_log (seq) where seq is not null;
create index if not exists audit_log_unsealed_idx on core.audit_log (id) where seq is null;

-- durable job queue (lanes, priorities, fair share per owner, leases, retries, dead letters)
create table if not exists core.jobs (
  id            uuid primary key,
  lane          text not null,
  kind          text not null,
  payload       jsonb not null default '{}'::jsonb,
  priority      int not null default 0,
  status        text not null default 'queued',   -- queued | running | done | failed | dead | cancelled
  run_at        timestamptz not null default now(),
  attempts      int not null default 0,
  max_attempts  int not null default 5,
  owner_id      uuid,
  dedupe_key    text,
  locked_by     text,
  locked_until  timestamptz,
  last_error    text,
  result        jsonb,
  progress      jsonb,
  created_at    timestamptz not null default now(),
  started_at    timestamptz,
  finished_at   timestamptz,
  constraint jobs_status_chk check (status in ('queued','running','done','failed','dead','cancelled'))
);
create index if not exists jobs_due_idx on core.jobs (lane, priority desc, run_at) where status = 'queued';
create index if not exists jobs_running_idx on core.jobs (locked_until) where status = 'running';
create index if not exists jobs_finished_idx on core.jobs (finished_at) where status in ('done','cancelled','dead','failed');
create index if not exists jobs_kind_idx on core.jobs (kind, created_at desc);
create unique index if not exists jobs_dedupe_uq on core.jobs (dedupe_key) where dedupe_key is not null and status in ('queued','running');

-- content-addressed file store (files live on disk under <data>/blobs/aa/bb/<sha256>)
create table if not exists core.blobs (
  id            uuid primary key,
  sha256        text not null,
  size          bigint not null,
  content_type  text not null,
  file_name     text not null,
  storage_path  text not null,
  scan_status   text not null default 'clean',     -- clean | pending | infected | skipped
  created_by    uuid,
  created_at    timestamptz not null default now()
);
create index if not exists blobs_sha_idx on core.blobs (sha256);

create table if not exists core.notifications (
  id          uuid primary key,
  user_id     uuid not null,
  kind        text not null,
  title       text not null,
  body        text,
  link        text,
  data        jsonb,
  created_at  timestamptz not null default now(),
  read_at     timestamptz
);
create index if not exists notifications_user_idx on core.notifications (user_id, created_at desc);
create index if not exists notifications_unread_idx on core.notifications (user_id) where read_at is null;

-- business calendar: holidays (work week lives in settings 'calendar')
create table if not exists core.holidays (
  day    date primary key,
  title  text not null,
  kind   text not null default 'official'
);

-- ---------------------------------------------------------------------------------------------
-- Persian text normalisation for search (Arabic yeh/kaf, diacritics, digits, ZWNJ, tatweel)
create or replace function core.fa_normalize(t text) returns text
language sql immutable parallel safe as $$
  select lower(
    regexp_replace(
      translate(coalesce(t, ''),
        'يكىۀةأإآ٠١٢٣٤٥٦٧٨٩۰۱۲۳۴۵۶۷۸۹' || chr(8204) || chr(1600),
        'یکیههااا01234567890123456789' || ' '),
      '[ً-ْٰ]', '', 'g'))
$$;

-- Gregorian -> Jalali (algorithm of jalaali-js), returns (jy, jm, jd)
create or replace function core.g2j(gy int, gm int, gd int, out jy int, out jm int, out jd int)
language plpgsql immutable parallel safe as $$
declare
  g_d_m int[] := array[0,31,59,90,120,151,181,212,243,273,304,334];
  gy2 int; days int;
begin
  if gm > 2 then gy2 := gy + 1; else gy2 := gy; end if;
  days := 355666 + (365 * gy) + ((gy2 + 3) / 4) - ((gy2 + 99) / 100) + ((gy2 + 399) / 400) + gd + g_d_m[gm];
  jy := -1595 + (33 * (days / 12053));
  days := days % 12053;
  jy := jy + (4 * (days / 1461));
  days := days % 1461;
  if days > 365 then
    jy := jy + ((days - 1) / 365);
    days := (days - 1) % 365;
  end if;
  if days < 186 then
    jm := 1 + (days / 31);
    jd := 1 + (days % 31);
  else
    jm := 7 + ((days - 186) / 30);
    jd := 1 + ((days - 186) % 30);
  end if;
end $$;

-- Jalali parts of a timestamp in Tehran time
create or replace function core.jalali_parts(ts timestamptz, out jy int, out jm int, out jd int)
language sql stable parallel safe as $$
  select (core.g2j(extract(year from l)::int, extract(month from l)::int, extract(day from l)::int)).*
  from (select (ts at time zone 'Asia/Tehran') as l) x
$$;

create or replace function core.jalali_year(ts timestamptz) returns int
language sql stable parallel safe as $$ select (core.jalali_parts(ts)).jy $$;

-- 'YYYY-MM' Jalali month key (sortable)
create or replace function core.jalali_month(ts timestamptz) returns text
language sql stable parallel safe as $$
  select lpad(p.jy::text, 4, '0') || '-' || lpad(p.jm::text, 2, '0') from core.jalali_parts(ts) p
$$;

-- 'YYYY-MM-DD' Jalali day key
create or replace function core.jalali_date(ts timestamptz) returns text
language sql stable parallel safe as $$
  select lpad(p.jy::text, 4, '0') || '-' || lpad(p.jm::text, 2, '0') || '-' || lpad(p.jd::text, 2, '0') from core.jalali_parts(ts) p
$$;

-- 'YYYY-Q' Jalali quarter key
create or replace function core.jalali_quarter(ts timestamptz) returns text
language sql stable parallel safe as $$
  select lpad(p.jy::text, 4, '0') || '-Q' || (((p.jm - 1) / 3) + 1)::text from core.jalali_parts(ts) p
$$;
