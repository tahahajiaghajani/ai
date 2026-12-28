-- Safe casts used by compiled conditions and report queries over jsonb data (bad values read as null, never fail a query).

create or replace function core.try_numeric(t text) returns numeric
language plpgsql immutable parallel safe as $$
begin
  if t is null or t = '' then return null; end if;
  return replace(replace(translate(t, '۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩٫', '01234567890123456789.'), ',', ''), '٬', '')::numeric;
exception when others then
  return null;
end $$;

create or replace function core.try_timestamptz(t text) returns timestamptz
language plpgsql stable parallel safe as $$
begin
  if t is null or t = '' then return null; end if;
  return t::timestamptz;
exception when others then
  return null;
end $$;

create or replace function core.try_uuid(t text) returns uuid
language plpgsql immutable parallel safe as $$
begin
  if t is null or t = '' then return null; end if;
  return t::uuid;
exception when others then
  return null;
end $$;

-- tsvector of Persian text (simple config on normalised text: no stemming, exact tokens)
create or replace function core.fa_tsv(t text) returns tsvector
language sql immutable parallel safe as $$ select to_tsvector('simple', core.fa_normalize(t)) $$;

-- tsquery from free text: every word is required, prefix match on the last one
create or replace function core.fa_tsquery(q text) returns tsquery
language plpgsql immutable parallel safe as $$
declare
  words text[];
  parts text[] := '{}';
  w text;
  i int := 0;
begin
  words := regexp_split_to_array(trim(regexp_replace(core.fa_normalize(q), '[^[:alnum:]\s]', ' ', 'g')), '\s+');
  foreach w in array words loop
    i := i + 1;
    if w = '' then continue; end if;
    if i = array_length(words, 1) then parts := parts || (quote_literal(w) || ':*');
    else parts := parts || quote_literal(w); end if;
  end loop;
  if array_length(parts, 1) is null then return null; end if;
  return to_tsquery('simple', array_to_string(parts, ' & '));
end $$;
