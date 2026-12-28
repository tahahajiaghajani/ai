-- A date or time written as text without a zone is Tehran's wall clock — a date alone its Tehran midnight — on the one
-- clock of 0008 (core.tehran_instant), as the server reads it (TehranClock.TryParseInstant, ConditionEvaluator.StoredDate)
-- and the browser (web/src/lib/jalali.ts parseInstant, conditions.ts storedDate). 0004's core.try_timestamptz read such
-- text in the session's TimeZone (UTC on the bundled cluster: "2026-03-21T00:00" was 3h30 after the date 2026-03-21 in
-- rpt.ts, the days of lists, calendars and timelines, and date filters), 0007's core.cond_date in UTC. Text with "Z" or an
-- offset is the instant it names, as before. tests/Raval.Tests/Core/date-text-cases.json holds the readings of all three.

-- Text as an instant, null when it is none: an ISO date (yyyy-mm-dd) or date and time (then "T" or a space, hh:mm, :ss, a
-- fraction) without a zone is Tehran's wall clock; other text is read by PostgreSQL (with "Z" or an offset the instant it
-- names). An ISO time at 24:00 or a 60th second is none, as .NET and the browser read it (PostgreSQL would move it on).
create or replace function core.try_timestamptz(t text) returns timestamptz
language plpgsql stable parallel safe as $$
declare s text := btrim(t);
begin
  if s is null or s = '' then return null; end if;
  if s ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}[T ](24:|[0-9]{2}:[0-9]{2}:60)' then return null; end if;
  if s ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}([T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?)?$' then
    return core.tehran_instant(s::timestamp);
  end if;
  return s::timestamptz;
exception when others then
  return null;
end $$;

-- Text holding a stored date (ConditionEvaluator.StoredDate) as its instant, null for other text: an ISO date or instant of
-- the Gregorian calendar (2025-10-07, 2025-10-07T10:00, 2025-10-07 10:00:00.1234567Z, …+03:30, …+0330, …+03) — a real day
-- of its month, hours 00–23, minutes and seconds 00–59, an offset up to 14:59, a second's fraction cut to microseconds; a
-- date or time without an offset is Tehran's wall clock (a date alone its Tehran midnight). A year of 1200–1600 is the
-- Jalali calendar's, never a stored date.
create or replace function core.cond_date(t text) returns timestamptz
language plpgsql stable parallel safe as $$
declare
  m text[]; y int; mo int; d int; hh int := 0; mi int := 0; ss int := 0; us int := 0; oh int := 0; om int := 0; ts timestamptz;
begin
  if t is null then return null; end if;
  m := regexp_match(t, '^([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]+))?)?(Z|[-+][0-9]{2}(?::?[0-9]{2})?)?)?$');
  if m is null then return null; end if;
  y := m[1]::int; mo := m[2]::int; d := m[3]::int;
  if y = 0 or y between 1200 and 1600 or mo < 1 or mo > 12 or d < 1 then return null; end if;
  if d > extract(day from make_date(y, mo, 1) + interval '1 month' - interval '1 day') then return null; end if;
  if m[4] is not null then
    hh := m[4]::int; mi := m[5]::int; ss := coalesce(m[6]::int, 0);
    if hh > 23 or mi > 59 or ss > 59 then return null; end if;
    if m[7] is not null then us := rpad(left(m[7], 6), 6, '0')::int; end if;
    if m[8] is not null and m[8] <> 'Z' then
      oh := substr(m[8], 2, 2)::int;
      om := coalesce(nullif(replace(substr(m[8], 4), ':', ''), '')::int, 0);
      if oh > 14 or om > 59 then return null; end if;
      if left(m[8], 1) = '-' then oh := -oh; om := -om; end if;
    end if;
  end if;
  if m[8] is null then
    ts := core.tehran_instant(make_timestamp(y, mo, d, hh, mi, ss) + us * interval '1 microsecond');
  else
    ts := make_timestamptz(y, mo, d, hh, mi, ss, 'UTC') + us * interval '1 microsecond' - make_interval(hours => oh, mins => om);
  end if;
  if ts < '0001-01-01 00:00:00+00' or ts >= '10000-01-01 00:00:00+00' then return null; end if;
  return ts;
end $$;
