-- «کارهای من» (docs/spec/WORK.md §E, Modules/Search/MyWork.cs): the records a person created are among theirs (the
-- creator watches a record, as the watchers list counts), found across every form at once. Idempotent.

-- the records a person created (records_owner_recent_idx serves the ones they own)
create index if not exists records_created_by_idx on forms.records (created_by, updated_at desc)
  where deleted_at is null;
