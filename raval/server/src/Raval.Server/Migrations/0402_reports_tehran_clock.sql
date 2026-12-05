-- The hour, weekday and week buckets of reports read Tehran's one clock, core.tehran_time (0006), as the day, month,
-- quarter and year buckets (core.jalali_*), the calendar, formatJalali and the server's .NET clock (Buckets.KeyOf) do.
-- 0401 read `ts at time zone 'Asia/Tehran'`, which keeps Tehran's mean time (until June 1935, 1314) to the second,
-- +03:25:44, where the others read +03:26: an instant within those 16 seconds of a full hour or of Saturday's midnight
-- fell in another hour, on another day and in another week than the records list shows it in. Every instant from June
-- 1935 on keeps its bucket, summer time included. rpt.ts stays: a date-only value is its day's midnight to the second,
-- on that day under either clock.

-- Jalali week key: the Jalali date of the week's Saturday (Iranian weeks start on Saturday), Tehran time. The Saturday is
-- a calendar day of the Tehran clock, converted directly (no round trip through an instant and another offset).
create or replace function rpt.jalali_week(ts timestamptz) returns text
language sql stable parallel safe as $$
  select lpad(p.jy::text, 4, '0') || '-' || lpad(p.jm::text, 2, '0') || '-' || lpad(p.jd::text, 2, '0')
  from (select date_trunc('week', core.tehran_time(ts) + interval '2 days') - interval '2 days' as sat offset 0) w,
       core.g2j(extract(year from w.sat)::int, extract(month from w.sat)::int, extract(day from w.sat)::int) p
$$;

-- Day of the week in Tehran, 0 = Saturday … 6 = Friday (same numbering as env.weekday in conditions).
create or replace function rpt.weekday(ts timestamptz) returns int
language sql stable parallel safe as $$ select ((extract(dow from core.tehran_time(ts))::int + 1) % 7) $$;

create or replace function rpt.hour(ts timestamptz) returns int
language sql stable parallel safe as $$ select extract(hour from core.tehran_time(ts))::int $$;
