-- The header search's excerpts (SearchService.Records) read the values of the records shown cut at what an excerpt reads:
-- of each value its first `room` characters of text, depth first — a text cut there, a list or an object only its first
-- members while there is room, nothing nested deeper than an excerpt reads —, so a value of megabytes (a grid of thousands
-- of rows, a row holding a long text) is never sent whole. A list's members are taken by position, not all unpacked first,
-- from the value read once (`v #> '{}'` is the value itself: one stored out of line would otherwise be read again whole
-- for each member taken).
create or replace function forms.excerpt_cut(v jsonb, room integer, depth integer default 0) returns jsonb
language plpgsql immutable strict parallel safe as $$
declare
  part jsonb;
  parts jsonb[] := '{}';
  names text[] := '{}';
  k text;
  i integer := 0;
  n integer;
begin
  if depth > 8 then
    return 'null'::jsonb;
  end if;
  case jsonb_typeof(v)
    when 'string' then
      if length(v #>> '{}') <= room then
        return v;
      end if;
      return to_jsonb(left(v #>> '{}', greatest(room, 0)));
    when 'array' then
      v := v #> '{}';
      n := jsonb_array_length(v);
      while i < n and room > 0 loop
        part := forms.excerpt_cut(v -> i, room, depth + 1);
        parts := array_append(parts, part);
        room := room - length(part::text) - 2;
        i := i + 1;
      end loop;
      return to_jsonb(parts);
    when 'object' then
      v := v #> '{}';
      for k in select jsonb_object_keys(v) loop
        exit when room <= 0;
        part := forms.excerpt_cut(v -> k, room, depth + 1);
        names := array_append(names, k);
        parts := array_append(parts, part);
        room := room - length(k) - length(part::text) - 6;
      end loop;
      return coalesce((select jsonb_object_agg(x.name, x.part) from unnest(names, parts) as x(name, part)), '{}'::jsonb);
    else
      return v;
  end case;
end $$;
