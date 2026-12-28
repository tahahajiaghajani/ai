-- «inCidr» of the condition language in SQL (ConditionSql): the IP address a text holds, read as the server reads it in
-- memory (Core/Security/Networks.cs, ConditionEvaluator) and the browser (web/src/lib/conditions.ts): an IPv4 address is
-- four decimal numbers of 0-255 joined by dots (leading zeros are decimal: 010.0.0.1 is 10.0.0.1), an IPv6 address eight
-- groups of one to four hex digits, "::" once for a run of zero groups, the last two optionally an IPv4 address, no zone;
-- an IPv4-mapped IPv6 address (::ffff:10.1.2.3) is the IPv4 address. Persian and Arabic digits are digits, and .NET's
-- white space around the text is no part of it. Null for any other text — never an error, and no exception block (a
-- subtransaction per row on large scans), as core.cond_number. The networks it is compared with come from the server as
-- cidr, already read the same way.

-- four decimal numbers of 0-255 joined by dots, as their values (null: no IPv4 address)
create or replace function core.cond_ipv4(s text) returns int[]
language plpgsql immutable parallel safe as $$
declare p text[];
begin
  if s is null or s !~ '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}$' then return null; end if;
  p := string_to_array(s, '.');
  if p[1]::int > 255 or p[2]::int > 255 or p[3]::int > 255 or p[4]::int > 255 then return null; end if;
  return array[p[1]::int, p[2]::int, p[3]::int, p[4]::int];
end $$;

-- the 16-bit groups of one side of "::" (or of a whole IPv6 address); an IPv4 address only as the address's end
create or replace function core.cond_ipv6_groups(part text, ends boolean) returns int[]
language plpgsql immutable parallel safe as $$
declare
  items text[] := string_to_array(part, ':');
  g int[] := '{}';
  v4 int[];
begin
  for i in 1 .. coalesce(cardinality(items), 0) loop
    if ends and i = cardinality(items) and strpos(items[i], '.') > 0 then
      v4 := core.cond_ipv4(items[i]);
      if v4 is null then return null; end if;
      g := g || (v4[1] * 256 + v4[2]) || (v4[3] * 256 + v4[4]);
    elsif items[i] ~ '^[0-9a-fA-F]{1,4}$' then
      g := g || ('x' || lpad(items[i], 8, '0'))::bit(32)::int;
    else
      return null;
    end if;
  end loop;
  return g;
end $$;

create or replace function core.cond_inet(t text) returns inet
language plpgsql immutable parallel safe as $$
declare
  s text;
  halves text[];
  head int[];
  tail int[];
  v4 int[];
  g int[];
begin
  if t is null then return null; end if;
  s := btrim(translate(t, '۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', '01234567890123456789'),
             E'\t\n\u000b\f\r \u0085                 　');
  if strpos(s, ':') = 0 then
    v4 := core.cond_ipv4(s);
    if v4 is null then return null; end if;
    return (v4[1] || '.' || v4[2] || '.' || v4[3] || '.' || v4[4])::inet;
  end if;
  halves := string_to_array(s, '::');
  if cardinality(halves) > 2 then return null; end if;
  head := core.cond_ipv6_groups(halves[1], cardinality(halves) = 1);
  tail := case when cardinality(halves) = 2 then core.cond_ipv6_groups(halves[2], true) else '{}'::int[] end;
  if head is null or tail is null then return null; end if;
  -- without "::" all eight groups; with it at least one zero group is left out
  if (cardinality(halves) = 1 and cardinality(head) <> 8) or (cardinality(halves) = 2 and cardinality(head) + cardinality(tail) > 7) then
    return null;
  end if;
  g := head || array_fill(0, array[8 - cardinality(head) - cardinality(tail)]) || tail;
  if g[1:5] = array[0, 0, 0, 0, 0] and g[6] = 65535 then
    return ((g[7] >> 8) || '.' || (g[7] & 255) || '.' || (g[8] >> 8) || '.' || (g[8] & 255))::inet;
  end if;
  return array_to_string(array(select lpad(to_hex(x), 4, '0') from unnest(g) x), ':')::inet;
end $$;
