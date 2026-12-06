-- Related records (Modules/Forms/Services/RelatedRecords.cs): a record's page lists the records whose lookups point to it.
-- A lookup stores {value, label, recordId} (a lookup of several records a list of them), so the ids a record points to are
-- the recordId of its top-level values and of the elements of its top-level lists. forms.lookup_refs reads them and the
-- GIN index over it serves RecordQuery's RefersTo filter (`forms.lookup_refs(r.data) @> array[id]`) for every form and
-- lookup field at once; the field itself is then checked on the few rows it leaves. Not a simple SELECT (FROM and an
-- aggregate), so the planner never inlines it and the query matches the index expression as written.

create or replace function forms.lookup_refs(data jsonb) returns text[]
language sql immutable strict parallel safe as $$
  select coalesce(array_agg(distinct ref), '{}'::text[]) from (
    select v->>'recordId' as ref
    from jsonb_each(case when jsonb_typeof(data) = 'object' then data else '{}'::jsonb end) as e(k, v)
    where jsonb_typeof(v) = 'object'
    union all
    select x->>'recordId'
    from jsonb_each(case when jsonb_typeof(data) = 'object' then data else '{}'::jsonb end) as e(k, v),
         jsonb_array_elements(case when jsonb_typeof(v) = 'array' then v else '[]'::jsonb end) as x
    where jsonb_typeof(x) = 'object'
  ) refs
  where ref is not null and ref <> ''
$$;

create index if not exists records_lookup_refs_idx on forms.records using gin (forms.lookup_refs(data)) where deleted_at is null;
