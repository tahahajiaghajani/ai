-- The header search's excerpts (SearchService.ExcerptValues) are sent a grid of a record cut at what its excerpt reads
-- (ValueText.GridText): only the columns its search text holds — `cols`, none sensitive — and of those only as many rows
-- as hold `room` characters of the values themselves, a space after each (what the grid's text is made of), not the
-- keys, quotes and braces of their JSON. forms.excerpt_cut (migration 0194) counted those, and the columns the excerpt
-- never reads: a grid of short names beside long sensitive notes was sent only to its first few hundred rows, and a word
-- further down had no excerpt. Each row counts one character more, and the JSON sent is never more than four times
-- `room`, however short the values and long the keys, so a grid of a million rows is not read to its end. A cell holding
-- a list or an object is cut as forms.excerpt_cut cuts it.
create or replace function forms.excerpt_grid(v jsonb, cols text[], room integer) returns jsonb
language plpgsql immutable strict parallel safe as $$
declare
  rows_kept jsonb[] := '{}';
  r jsonb;
  cell jsonb;
  kept jsonb;
  k text;
  t text;
  i integer := 0;
  n integer;
  sent bigint := 0;
  cap bigint := 4::bigint * room;
begin
  if jsonb_typeof(v) <> 'array' then
    return forms.excerpt_cut(v, room);
  end if;
  if cardinality(cols) = 0 then
    return '[]'::jsonb;
  end if;
  -- read once (a value stored out of line would otherwise be read again whole for each row taken)
  v := v #> '{}';
  n := jsonb_array_length(v);
  while i < n and room > 0 and sent < cap loop
    r := v -> i;
    i := i + 1;
    room := room - 1;
    sent := sent + 3;
    continue when jsonb_typeof(r) <> 'object';
    kept := '{}'::jsonb;
    foreach k in array cols loop
      exit when room <= 0;
      cell := r -> k;
      continue when cell is null or jsonb_typeof(cell) = 'null';
      if jsonb_typeof(cell) in ('string', 'number', 'boolean') then
        t := cell #>> '{}';
        continue when t = '';
        if length(t) > room then
          cell := to_jsonb(left(t, room));
          t := cell #>> '{}';
        end if;
        room := room - length(t) - 1;
      else
        cell := forms.excerpt_cut(cell, room);
        room := room - length(cell::text) - 1;
      end if;
      sent := sent + length(k) + length(cell::text) + 4;
      kept := kept || jsonb_build_object(k, cell);
    end loop;
    rows_kept := array_append(rows_kept, kept);
  end loop;
  return to_jsonb(rows_kept);
end $$;
