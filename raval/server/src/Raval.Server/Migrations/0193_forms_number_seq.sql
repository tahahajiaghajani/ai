-- The highest number of a form in a pattern (RecordStore.NumberFor), read from an index instead of every record of the
-- form: a record's number split into its head (all before its trailing digits: «1405-», «CL-1405-») and the sequence its
-- trailing digits make (up to 18 of them; null without). The number is given under the form's lock, so the read is short.

create or replace function forms.number_head(n text) returns text
language sql immutable strict parallel safe
as $$ select regexp_replace(n, '[0-9]+$', '') $$;

create or replace function forms.number_seq(n text) returns bigint
language sql immutable strict parallel safe
as $$ select case when length(d) <= 18 then d::bigint end from (select substring(n from '[0-9]+$') as d) x $$;

create index if not exists records_number_seq_idx
  on forms.records (form_id, forms.number_head(number), forms.number_seq(number))
  where number is not null;
