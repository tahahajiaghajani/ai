-- One Tehran clock. The server's .NET clock (Jalali.ToTehran, TimeZoneInfo) and the web's (lib/jalali tehranOffset, which
-- formatJalali, calendars and timelines read) take Asia/Tehran's offset in whole minutes; PostgreSQL keeps it to the second,
-- and before 1314 (1935) Tehran's local mean time is +03:25:44 — read as +03:26 by the others. An instant within 16 seconds
-- of midnight then fell on one day in SQL (calendar windows, Jalali groups and buckets) and on the next in the calendar.
-- core.tehran_time is Tehran's wall clock with the offset rounded to whole minutes; it equals `ts at time zone 'Asia/Tehran'`
-- wherever the offset is whole minutes (every instant since 1935), and the Jalali helpers read it.
create or replace function core.tehran_time(ts timestamptz) returns timestamp
language sql immutable parallel safe as $$
  select (ts at time zone 'UTC')
       + make_interval(mins => round(extract(epoch from (ts at time zone 'Asia/Tehran') - (ts at time zone 'UTC')) / 60)::int)
$$;

-- Jalali parts of a timestamp in Tehran time (the one clock above; "offset 0" reads it once, not once per part)
create or replace function core.jalali_parts(ts timestamptz, out jy int, out jm int, out jd int)
language sql stable parallel safe as $$
  select (core.g2j(extract(year from l)::int, extract(month from l)::int, extract(day from l)::int)).*
  from (select core.tehran_time(ts) as l offset 0) x
$$;
