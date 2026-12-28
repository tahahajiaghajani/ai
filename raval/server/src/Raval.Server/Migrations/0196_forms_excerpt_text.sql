-- The header search's excerpts (SearchService.ExcerptValues) are sent the values of a record counted by the text the
-- excerpt reads of them (ValueText.Display, a grid's ValueText.GridText), never by their JSON, and only what that text is
-- made of. forms.excerpt_grid of migration 0195 counted a cell holding an object or a list by its whole JSON — a person's
-- {type, id, name} some ninety characters where its text is the name, a file's id, size and type too —, a select's or a
-- radio's by its stored value rather than its label, a check box by 'true', a time by its ISO form, and each row one
-- character more; a list of people or files outside a grid was cut by its JSON (forms.excerpt_cut): a word well inside
-- the characters an excerpt reads found its record and showed no excerpt.
--
-- `how` says how a value reads (SearchService.Reads, ValueText.TextKind): {"t": kind} with, for a choice, "o": the
-- length of each option's label by its value; a grid {"t": "grid", "c": [{"k": column, "t": kind, "o": ...}, ...]}.
-- Each value is counted at most as long as its text (a count above it would cut a grid before the characters its excerpt
-- reads): a text, a code with no label, a name, a label by its length; a choice by its label's; a check box as «بله» or
-- «خیر»; a date as its Jalali day (ten characters), a time with its hour (sixteen); a number by its whole part; a list by
-- its members' texts and the «، » between them; a blank text, and a value whose text is empty, not at all; an object or a
-- list of a text field (its JSON) as nothing.

-- A JSON string, number or true/false as text (J.Text): null for anything else.
create or replace function forms.excerpt_scalar(x jsonb) returns text
language sql immutable parallel safe as $$
  select case when jsonb_typeof(x) in ('string', 'number', 'boolean') then x #>> '{}' end
$$;

-- A list (`v`, an array) as far as its text holds `room` characters: people and files (kind names) by their names, the
-- records of a lookup by their labels (else their values) — sent as those texts —, options (kind options) by their labels
-- — sent as their values, by which the labels are read; `chars` the characters of the text of what is kept.
create or replace function forms.excerpt_list(v jsonb, how jsonb, room integer, out kept jsonb, out chars integer)
language plpgsql immutable parallel safe as $$
declare
  kind text := how ->> 't';
  parts jsonb[] := '{}';
  x jsonb;
  t text;
  i integer := 0;
  n integer;
begin
  chars := 0;
  kept := '[]'::jsonb;
  if v is null or jsonb_typeof(v) <> 'array' or room is null then
    return;
  end if;
  -- read once (a value stored out of line would otherwise be read again whole for each member taken)
  v := v #> '{}';
  n := jsonb_array_length(v);
  while i < n and chars < room loop
    x := v -> i;
    -- the members' texts are joined by «، », an empty one too
    if i > 0 then
      chars := chars + 2;
    end if;
    i := i + 1;
    if kind = 'options' then
      t := forms.excerpt_scalar(x);
      if t is null then
        parts := array_append(parts, 'null'::jsonb);
      else
        chars := chars + coalesce((how -> 'o' ->> t)::integer, length(t));
        parts := array_append(parts, x);
      end if;
    else
      t := coalesce(case when jsonb_typeof(x) = 'object' then
                      case when kind = 'names' then forms.excerpt_scalar(x -> 'name')
                           else coalesce(forms.excerpt_scalar(x -> 'label'), forms.excerpt_scalar(x -> 'value')) end
                    else forms.excerpt_scalar(x) end, '');
      if length(t) > room - chars then
        t := left(t, greatest(room - chars, 0));
      end if;
      chars := chars + length(t);
      parts := array_append(parts, to_jsonb(t));
    end if;
  end loop;
  kept := to_jsonb(parts);
end $$;

-- A grid (`v`) as its text reads it: of each row the columns `cols` names (none sensitive), each cell as its text reads
-- it — a person, a group, a unit, a file, an image or a signature by its name alone, a list by forms.excerpt_list, a text
-- cut at what is left —, as many rows as hold `room` characters of that text, a space after each cell (GridText). The
-- JSON sent is never more than four times `room`, however short the texts and long the keys, so a grid of a million rows
-- is not read to its end. A value that is not a list has no text.
create or replace function forms.excerpt_grid(v jsonb, cols jsonb, room integer) returns jsonb
language plpgsql immutable strict parallel safe as $$
declare
  rows_kept jsonb[] := '{}';
  keys text[];
  kinds text[];
  hows jsonb[];
  r jsonb;
  cell jsonb;
  kept jsonb;
  part jsonb;
  listed record;
  typ text;
  t text;
  c integer;
  j integer;
  i integer := 0;
  n integer;
  sent bigint := 0;
  cap bigint := 4::bigint * room;
begin
  if jsonb_typeof(v) <> 'array' or jsonb_typeof(cols) <> 'array' or jsonb_array_length(cols) = 0 then
    return '[]'::jsonb;
  end if;
  select array_agg(x.col ->> 'k' order by x.o), array_agg(coalesce(x.col ->> 't', 'text') order by x.o), array_agg(x.col order by x.o)
    into keys, kinds, hows
    from jsonb_array_elements(cols) with ordinality as x(col, o);
  -- read once (a value stored out of line would otherwise be read again whole for each row taken)
  v := v #> '{}';
  n := jsonb_array_length(v);
  while i < n and room > 0 and sent < cap loop
    r := v -> i;
    i := i + 1;
    sent := sent + 3;
    continue when jsonb_typeof(r) <> 'object';
    kept := '{}'::jsonb;
    for j in 1 .. cardinality(keys) loop
      exit when room <= 0;
      cell := r -> keys[j];
      continue when cell is null;
      typ := jsonb_typeof(cell);
      part := null;
      c := 0;
      if typ in ('string', 'number', 'boolean') then
        t := cell #>> '{}';
        -- a blank text has none (FormValidator.Empty)
        continue when typ = 'string' and t !~ '[^[:space:]]';
        case kinds[j]
          when 'names' then
            continue; -- one value, not a list: no text
          when 'option' then
            c := coalesce((hows[j] -> 'o' ->> t)::integer, length(t));
          when 'number' then
            c := case typ
                   when 'number' then case when abs(t::numeric) < 1e15 then length(trunc(t::numeric)::text) else 1 end
                   when 'string' then 1
                   else length(t) end;
          when 'flag' then
            c := case when typ = 'string' then least(3, length(t)) else 3 end;
          when 'date' then
            c := least(10, length(t));
          when 'datetime' then
            c := least(16, length(t));
          else
            c := length(t);
        end case;
        -- a text read as it is is cut at what is left; a value whose text is made of it (a choice's label, a day, a
        -- number, «بله») is sent whole — cut, it would read otherwise —, unless it is longer than any such value is
        part := case when length(t) > room and (kinds[j] in ('text', 'name', 'options', 'lookup') or length(t) > 1000)
                  then to_jsonb(left(t, room)) else cell end;
      elsif typ = 'object' then
        t := case kinds[j]
               when 'name' then forms.excerpt_scalar(cell -> 'name')
               when 'lookup' then coalesce(forms.excerpt_scalar(cell -> 'label'), forms.excerpt_scalar(cell -> 'value'))
               when 'text' then coalesce(forms.excerpt_scalar(cell -> 'label'), forms.excerpt_scalar(cell -> 'name'))
             end;
        if t is not null then
          continue when t !~ '[^[:space:]]';
          c := length(t);
          part := to_jsonb(left(t, room));
        elsif kinds[j] = 'text' then
          part := forms.excerpt_cut(cell, room); -- its JSON is its text: counted as none
        else
          continue;
        end if;
      elsif typ = 'array' then
        continue when jsonb_array_length(cell) = 0;
        if kinds[j] in ('names', 'lookup', 'options') then
          listed := forms.excerpt_list(cell, hows[j], room);
          part := listed.kept;
          c := listed.chars;
        elsif kinds[j] = 'text' then
          part := forms.excerpt_cut(cell, room); -- its JSON is its text: counted as none
        else
          continue;
        end if;
      else
        continue;
      end if;
      if c > 0 then
        room := room - c - 1;
      end if;
      sent := sent + length(keys[j]) + length(part::text) + 4;
      kept := kept || jsonb_build_object(keys[j], part);
    end loop;
    rows_kept := array_append(rows_kept, kept);
  end loop;
  return to_jsonb(rows_kept);
end $$;

-- The grid's cut of migration 0195 (by its columns' keys alone) is read no more.
drop function if exists forms.excerpt_grid(jsonb, text[], integer);
