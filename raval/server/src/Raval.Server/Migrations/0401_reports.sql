-- Reports, dashboards and analytics (module "reports", migrations 04xx): exception-free casts and Jalali buckets
-- used by compiled report queries, masking, document ACL resolution, schedule/dashboard columns, insight
-- fingerprints and the history of natural-language questions.

-- Numeric value of a text (jsonb ->>), Persian/Arabic digits and separators accepted. Unlike core.try_numeric it
-- has no exception block (no subtransaction per row), which matters on large report scans.
create or replace function rpt.num(t text) returns numeric
language plpgsql immutable parallel safe as $$
declare s text;
begin
  if t is null or t = '' then return null; end if;
  s := replace(replace(translate(t, '۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩٫', '01234567890123456789.'), ',', ''), '٬', '');
  if s ~ '^\s*[-+]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][-+]?[0-9]{1,3})?\s*$' then return s::numeric; end if;
  return null;
end $$;

-- Instant of a form date value: "yyyy-mm-dd" is a calendar day (Tehran midnight), ISO date-times are instants.
-- Impossible dates read as null instead of failing the whole report.
create or replace function rpt.ts(t text) returns timestamptz
language plpgsql stable parallel safe as $$
declare y int; m int; d int;
begin
  if t is null or t = '' then return null; end if;
  if t ~ '^[1-9][0-9]{3}-[0-9]{2}-[0-9]{2}$' then
    y := substr(t, 1, 4)::int; m := substr(t, 6, 2)::int; d := substr(t, 9, 2)::int;
    if m < 1 or m > 12 or d < 1 then return null; end if;
    if d > extract(day from (make_date(y, m, 1) + interval '1 month' - interval '1 day'))::int then return null; end if;
    return make_timestamptz(y, m, d, 0, 0, 0, 'Asia/Tehran');
  end if;
  if t ~ '^[1-9][0-9]{3}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}' then
    return core.try_timestamptz(t);
  end if;
  return null;
end $$;

-- Boolean of a jsonb text ("true"/"false"/"1"/"0"), null otherwise.
create or replace function rpt.bool(t text) returns boolean
language sql immutable parallel safe as $$
  select case lower(coalesce(t, '')) when 'true' then true when '1' then true when 'false' then false when '0' then false end
$$;

-- Jalali week key: the Jalali date of the week's Saturday (Iranian weeks start on Saturday), Tehran time.
create or replace function rpt.jalali_week(ts timestamptz) returns text
language sql stable parallel safe as $$
  select core.jalali_date((date_trunc('week', (ts at time zone 'Asia/Tehran') + interval '2 days') - interval '2 days') at time zone 'Asia/Tehran')
$$;

-- Day of the week in Tehran, 0 = Saturday … 6 = Friday (same numbering as env.weekday in conditions).
create or replace function rpt.weekday(ts timestamptz) returns int
language sql stable parallel safe as $$ select ((extract(dow from ts at time zone 'Asia/Tehran')::int + 1) % 7) $$;

create or replace function rpt.hour(ts timestamptz) returns int
language sql stable parallel safe as $$ select extract(hour from ts at time zone 'Asia/Tehran')::int $$;

-- Jalali month number 1..12 (seasonality across years).
create or replace function rpt.jalali_month_no(ts timestamptz) returns int
language sql stable parallel safe as $$ select (core.jalali_parts(ts)).jm $$;

-- Masked text as people without the "sensitive" permission see it ("last4" keeps the last four characters).
create or replace function rpt.mask(t text, mode text) returns text
language sql immutable parallel safe as $$
  select case when t is null or t = '' then t
              when mode = 'last4' and length(t) > 4 then '••••' || right(t, 4)
              else '••••••' end
$$;

-- The nearest folder (itself or an ancestor) of a document that has its own securable (unique permissions).
create or replace function rpt.folder_securable(folder uuid) returns uuid
language sql stable parallel safe as $$
  with recursive up(id, parent_id, securable_id, depth) as (
    select f.id, f.parent_id, f.securable_id, 0 from docs.folders f where f.id = folder
    union all
    select f.id, f.parent_id, f.securable_id, up.depth + 1
    from docs.folders f join up on f.id = up.parent_id
    where up.securable_id is null and up.depth < 64)
  select securable_id from up where securable_id is not null order by depth limit 1
$$;

-- ------------------------------------------------------------------------------------------- saved objects
alter table rpt.schedules add column if not exists title text;
alter table rpt.schedules add column if not exists last_status text;      -- ok | failed | skipped
alter table rpt.schedules add column if not exists last_error text;
alter table rpt.dashboards add column if not exists description text;
alter table rpt.dashboards add column if not exists settings jsonb not null default '{}'::jsonb;   -- theme, infographic options
alter table rpt.insights add column if not exists fingerprint text;      -- kind + scope: a newer insight replaces an older one

create index if not exists reports_ws_idx on rpt.reports (workspace_id, updated_at desc) where deleted_at is null;
create index if not exists dashboards_ws_idx on rpt.dashboards (workspace_id, updated_at desc) where deleted_at is null;
create index if not exists schedules_due_idx on rpt.schedules (next_run_at) where enabled;
create index if not exists schedules_report_idx on rpt.schedules (report_id);
create index if not exists insights_open_idx on rpt.insights (securable_id, created_at desc) where dismissed_at is null;
create index if not exists insights_fp_idx on rpt.insights (fingerprint) where dismissed_at is null;

-- Questions asked in the report builder (recent questions per person; an evaluation set for the parser).
create table if not exists rpt.questions (
  id          uuid primary key,
  user_id     uuid not null,
  question    text not null,
  dataset     text,
  spec        jsonb,
  source      text not null,                -- ai | rules | failed
  created_at  timestamptz not null default now()
);
create index if not exists questions_user_idx on rpt.questions (user_id, created_at desc);
