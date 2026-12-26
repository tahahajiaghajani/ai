-- Reports read Tehran's one clock, the embedded table of 0008 (core.tehran_offset), never PostgreSQL's zone data: a form's
-- date-only value is its day's Tehran midnight on that clock (0401 read make_timestamptz(…, 'Asia/Tehran')), and the
-- hour, weekday, week and month-of-year buckets are immutable and inlined into the report queries, as the day, month and
-- year buckets (core.jalali_*) are.

-- Instant of a form date value: "yyyy-mm-dd" is a calendar day (Tehran midnight; a day whose midnight the clocks skipped
-- starts at the change), ISO date-times are instants. Impossible dates read as null instead of failing the whole report.
create or replace function rpt.ts(t text) returns timestamptz
language plpgsql stable parallel safe as $$
declare y int; m int; d int;
begin
  if t is null or t = '' then return null; end if;
  if t ~ '^[1-9][0-9]{3}-[0-9]{2}-[0-9]{2}$' then
    y := substr(t, 1, 4)::int; m := substr(t, 6, 2)::int; d := substr(t, 9, 2)::int;
    if m < 1 or m > 12 or d < 1 then return null; end if;
    if d > extract(day from (make_date(y, m, 1) + interval '1 month' - interval '1 day'))::int then return null; end if;
    return core.tehran_instant(make_timestamp(y, m, d, 0, 0, 0));
  end if;
  if t ~ '^[1-9][0-9]{3}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}' then
    return core.try_timestamptz(t);
  end if;
  return null;
end $$;

-- Jalali week key: the Jalali date of the week's Saturday (Iranian weeks start on Saturday), Tehran time. The Saturday is
-- a calendar day of the Tehran clock, converted directly (no round trip through an instant and another offset).
create or replace function rpt.jalali_week(ts timestamptz) returns text
language sql immutable parallel safe as $$
  select core.jalali_day((date_trunc('week', core.tehran_time(ts) + interval '2 days') - interval '2 days')::date)
$$;

-- Day of the week in Tehran, 0 = Saturday … 6 = Friday (same numbering as env.weekday in conditions).
create or replace function rpt.weekday(ts timestamptz) returns int
language sql immutable parallel safe as $$ select (extract(dow from core.tehran_time(ts))::int + 1) % 7 $$;

create or replace function rpt.hour(ts timestamptz) returns int
language sql immutable parallel safe as $$ select extract(hour from core.tehran_time(ts))::int $$;

-- Jalali month number 1..12 (seasonality across years).
create or replace function rpt.jalali_month_no(ts timestamptz) returns int
language sql immutable parallel safe as $$ select core.jalali_ymd(core.tehran_time(ts)::date) / 100 % 100 $$;
