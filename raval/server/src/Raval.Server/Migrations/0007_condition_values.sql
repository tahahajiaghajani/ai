-- Values as the condition language reads text (Core/Conditions/Condition.cs: ConditionSql ↔ ConditionEvaluator, and
-- web/src/lib/conditions.ts): one grammar on every side, so a list in SQL and one item in memory or in the browser agree.
-- Neither has an exception block (a subtransaction per row on large scans); both give null for any other text.

-- A number written in text (ConditionEvaluator.Number): Persian or Arabic digits, «٬» or "," between thousands (dropped),
-- «٫» or "." before decimals, one leading sign, white space around it — no exponent, no other form ("1e3", "5-", "NaN"
-- and "0x1F" are text). Null as well for a number numeric cannot hold (more than 131072 digits before the point or
-- 16383 after it), as the evaluator's exact numbers. core.try_numeric stays as it is: indexes are built on it.
create or replace function core.cond_number(t text) returns numeric
language plpgsql immutable parallel safe as $$
declare m text[];
begin
  if t is null then return null; end if;
  m := regexp_match(replace(replace(translate(t, '۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩٫', '01234567890123456789.'), ',', ''), '٬', ''),
                    '^[ \t\n\v\f\r]*([-+]?)([0-9]*)(?:\.([0-9]*))?[ \t\n\v\f\r]*$');
  if m is null or (m[2] = '' and coalesce(m[3], '') = '') then return null; end if;
  if length(ltrim(m[2], '0')) > 131072 or length(coalesce(m[3], '')) > 16383 then return null; end if;
  return (m[1] || coalesce(nullif(m[2], ''), '0') || '.' || coalesce(m[3], '') || '0')::numeric;
end $$;

-- A date as date fields store it (ConditionEvaluator.StoredDate): an ISO date (UTC midnight) or instant of the Gregorian
-- calendar — 2025-09-23, 2025-09-23T08:30, 2025-09-23 08:30:00.123456Z, …+03:30, …+0330, …+03 — whose day is one of its
-- month's, hours 00–23, minutes and seconds 00–59, an offset up to 14:59; a time without an offset is UTC (never the
-- session's time zone). A year of 1200–1600 is the Jalali calendar's, never a stored date. Fractions of a second are
-- cut to microseconds, as PostgreSQL keeps them, not rounded.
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
  ts := make_timestamptz(y, mo, d, hh, mi, ss, 'UTC') + us * interval '1 microsecond' - make_interval(hours => oh, mins => om);
  if ts < '0001-01-01 00:00:00+00' or ts >= '10000-01-01 00:00:00+00' then return null; end if;
  return ts;
end $$;
