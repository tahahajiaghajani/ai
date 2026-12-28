-- Tehran's clock, embedded: the minutes Tehran is ahead of UTC at every instant, the same table as the server's
-- TehranClock (Core/Persian/TehranClock.cs) and the web's tehranOffset (web/src/lib/jalali.ts) — IANA's Asia/Tehran in
-- whole minutes: the local mean time (+03:25:44) reads +03:26 until June 1935 (1314), daylight saving as Iran kept it until
-- it abolished it in 1401 (2022), +03:30 since. tests/Raval.Tests/Core/tehran-cases.json holds it for the tests, which
-- also compare it with PostgreSQL's own Asia/Tehran; tehran-cases.gen.cjs beside it says what to update with tzdata.
-- 0006 read `ts at time zone 'Asia/Tehran'`: the zone data of PostgreSQL's build or of the operating system, declared
-- immutable although a named zone is not, two zone conversions per row. Now nothing reads zone data: the offset is a
-- binary search of a constant array (width_bucket), the conversion a fixed offset (timezone(interval, …)), and the
-- functions are immutable for real and inlined into the queries that call them.
-- The Jalali keys of reports read the 33-year arithmetic once per row (core.jalali_ymd, one plpgsql call) instead of
-- core.g2j through a record and a subquery (0001, 0006: tens of microseconds a row).

-- Minutes ahead of UTC at an instant (206 before the first transition, 210 after the last; -infinity and infinity too).
create or replace function core.tehran_offset(ts timestamptz) returns int
language sql immutable parallel safe as $$
  select (array[
    206, 210, 270, 240, 300, 240, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210,
    270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270,
    210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210, 270, 210,
    270, 210])[1 + width_bucket(ts, '{
    "1935-06-12 20:34:16+00", "1977-03-21 19:30:00+00", "1977-10-20 19:30:00+00", "1978-03-24 20:00:00+00",
    "1978-08-04 20:00:00+00", "1978-11-10 20:00:00+00", "1979-05-25 20:30:00+00", "1979-09-18 19:30:00+00",
    "1980-03-20 20:30:00+00", "1980-09-22 19:30:00+00", "1991-05-02 20:30:00+00", "1991-09-21 19:30:00+00",
    "1992-03-21 20:30:00+00", "1992-09-21 19:30:00+00", "1993-03-21 20:30:00+00", "1993-09-21 19:30:00+00",
    "1994-03-21 20:30:00+00", "1994-09-21 19:30:00+00", "1995-03-21 20:30:00+00", "1995-09-21 19:30:00+00",
    "1996-03-20 20:30:00+00", "1996-09-20 19:30:00+00", "1997-03-21 20:30:00+00", "1997-09-21 19:30:00+00",
    "1998-03-21 20:30:00+00", "1998-09-21 19:30:00+00", "1999-03-21 20:30:00+00", "1999-09-21 19:30:00+00",
    "2000-03-20 20:30:00+00", "2000-09-20 19:30:00+00", "2001-03-21 20:30:00+00", "2001-09-21 19:30:00+00",
    "2002-03-21 20:30:00+00", "2002-09-21 19:30:00+00", "2003-03-21 20:30:00+00", "2003-09-21 19:30:00+00",
    "2004-03-20 20:30:00+00", "2004-09-20 19:30:00+00", "2005-03-21 20:30:00+00", "2005-09-21 19:30:00+00",
    "2008-03-20 20:30:00+00", "2008-09-20 19:30:00+00", "2009-03-21 20:30:00+00", "2009-09-21 19:30:00+00",
    "2010-03-21 20:30:00+00", "2010-09-21 19:30:00+00", "2011-03-21 20:30:00+00", "2011-09-21 19:30:00+00",
    "2012-03-20 20:30:00+00", "2012-09-20 19:30:00+00", "2013-03-21 20:30:00+00", "2013-09-21 19:30:00+00",
    "2014-03-21 20:30:00+00", "2014-09-21 19:30:00+00", "2015-03-21 20:30:00+00", "2015-09-21 19:30:00+00",
    "2016-03-20 20:30:00+00", "2016-09-20 19:30:00+00", "2017-03-21 20:30:00+00", "2017-09-21 19:30:00+00",
    "2018-03-21 20:30:00+00", "2018-09-21 19:30:00+00", "2019-03-21 20:30:00+00", "2019-09-21 19:30:00+00",
    "2020-03-20 20:30:00+00", "2020-09-20 19:30:00+00", "2021-03-21 20:30:00+00", "2021-09-21 19:30:00+00",
    "2022-03-21 20:30:00+00", "2022-09-21 19:30:00+00"}'::timestamptz[])]
$$;

-- Tehran's wall clock at an instant.
create or replace function core.tehran_time(ts timestamptz) returns timestamp
language sql immutable parallel safe as $$
  select timezone(make_interval(mins => core.tehran_offset(ts)), ts)
$$;

-- The instant of a Tehran wall-clock time: the offset at the instant the wall time gives with the offset at the wall time
-- read as UTC. A time the clocks skipped reads with the offset before the change (a day whose midnight was skipped starts
-- at the change, 01:00), a time they repeated with the offset after it (the later instant) — as the server's
-- Jalali.FromTehran and the web's fromTehran.
create or replace function core.tehran_instant(wall timestamp) returns timestamptz
language sql immutable parallel safe as $$
  select timezone(make_interval(mins => core.tehran_offset(
           timezone(make_interval(mins => core.tehran_offset(timezone(interval '0', wall))), wall))), wall)
$$;

-- The Jalali date of a Gregorian day as the number yyyymmdd: the 33-year arithmetic of core.g2j (jalaali-js), the
-- server's Jalali.ToJalali and the web's toJalaali, on the day's number (0001-01-01 is 356033 in it). Null for a day
-- before 1/1/1 (622-03-21), after 9999-12-31 (the server's last day), and for -infinity and infinity.
create or replace function core.jalali_ymd(d date) returns int
language plpgsql immutable strict parallel safe as $$
declare n int; jy int; r int;
begin
  if d < date '0622-03-21' or d > date '9999-12-31' then return null; end if;
  n := d - date '0001-01-01' + 356033;
  jy := -1595 + 33 * (n / 12053); r := n % 12053;
  jy := jy + 4 * (r / 1461); r := r % 1461;
  if r > 365 then jy := jy + (r - 1) / 365; r := (r - 1) % 365; end if;
  if r < 186 then return jy * 10000 + (1 + r / 31) * 100 + 1 + r % 31; end if;
  return jy * 10000 + (7 + (r - 186) / 30) * 100 + 1 + (r - 186) % 30;
end $$;

-- 'YYYY-MM-DD', the Jalali date of a Gregorian day (sortable).
create or replace function core.jalali_day(d date) returns text
language sql immutable parallel safe as $$
  select overlay(overlay(lpad(core.jalali_ymd(d)::text, 8, '0') placing '-' from 7 for 0) placing '-' from 5 for 0)
$$;

-- Jalali -> Gregorian (the same arithmetic: the server's Jalali.ToGregorian, the web's toGregorian); null for a day the
-- calendar does not have (1404/12/30, 1400/07/31) and outside the years 1–9377.
create or replace function core.j2g(jy int, jm int, jd int) returns date
language sql immutable parallel safe as $$
  select case when jy between 1 and 9377 and jm between 1 and 12 and jd >= 1
               and jd <= case when jm <= 6 then 31 when jm <= 11 then 30
                              when (jy + 1595) % 33 % 4 = 0 and (jy + 1595) % 33 <> 32 then 30 else 29 end
         then date '0001-01-01' + (365 * (jy + 1595) + (jy + 1595) / 33 * 8 + ((jy + 1595) % 33 + 3) / 4 + jd
                                   + case when jm < 7 then (jm - 1) * 31 else (jm - 7) * 30 + 186 end - 356034) end
$$;

-- Jalali parts of an instant in Tehran time (the one clock above).
create or replace function core.jalali_parts(ts timestamptz, out jy int, out jm int, out jd int)
language sql immutable parallel safe as $$
  select v / 10000, v / 100 % 100, v % 100 from core.jalali_ymd(core.tehran_time(ts)::date) v
$$;

-- The bucket keys of reports in Tehran time, immutable now that the clock is. The year, month and day keys read the
-- instant once and are inlined into the queries that call them (one plpgsql call a row); the quarter's reads the year and
-- the month of one Jalali date, which only a function can (plpgsql: as fast, a non-inlined SQL function is not).
create or replace function core.jalali_year(ts timestamptz) returns int
language sql immutable parallel safe as $$ select core.jalali_ymd(core.tehran_time(ts)::date) / 10000 $$;

-- 'YYYY-MM' Jalali month key (sortable)
create or replace function core.jalali_month(ts timestamptz) returns text
language sql immutable parallel safe as $$ select left(core.jalali_day(core.tehran_time(ts)::date), 7) $$;

-- 'YYYY-MM-DD' Jalali day key
create or replace function core.jalali_date(ts timestamptz) returns text
language sql immutable parallel safe as $$ select core.jalali_day(core.tehran_time(ts)::date) $$;

-- 'YYYY-Qn' Jalali quarter key
create or replace function core.jalali_quarter(ts timestamptz) returns text
language plpgsql immutable parallel safe as $$
declare v int := core.jalali_ymd(core.tehran_time(ts)::date);
begin
  return lpad((v / 10000)::text, 4, '0') || '-Q' || ((v / 100 % 100 - 1) / 3 + 1)::text;
end $$;
