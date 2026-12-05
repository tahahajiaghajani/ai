-- Bulk changes and their watchers (docs/spec/WORK.md §E, Modules/Forms/Services/Collaboration.Bulk.cs): an operation's
-- one notification per watcher is sent by the watchers' digest (forms.watch.digest) once the operation has ended and its
-- records are quiet, and tells what changed those records after it until then (an automation rule reacting to the change,
-- a quick edit) — instead of one notification per record for each of those later changes.

-- when the operation's notifications were sent; operations that ended before this file sent theirs when they ended
alter table forms.bulk_ops add column if not exists noticed_at timestamptz;
update forms.bulk_ops set noticed_at = finished_at where finished_at is not null and noticed_at is null;
create index if not exists bulk_ops_notice_idx on forms.bulk_ops (finished_at) where noticed_at is null;

-- the record's history up to which the operation's change is told (its own history row; for a comment, the record's last
-- one then), set with the watchers once the change's own event is taken out of the digest: later changes of the record
-- are kept for the operation's notification until it is sent
alter table forms.bulk_items add column if not exists history_id bigint;
create index if not exists bulk_items_held_idx on forms.bulk_items (record_id) where history_id is not null;

-- later changes of an operation's records (a history row each), taken out of the per-record digest with the record's
-- watchers then, to be told in the operation's notification
create table if not exists forms.bulk_follow_ups (
  bulk_id     uuid not null references forms.bulk_ops(id) on delete cascade,
  history_id  bigint not null,
  record_id   uuid not null,
  watchers    uuid[] not null,
  primary key (bulk_id, history_id)
);
