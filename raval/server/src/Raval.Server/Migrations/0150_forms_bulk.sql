-- Bulk changes to records (docs/spec/WORK.md §F, Modules/Forms/Services/BulkOps.cs): one row per operation a person
-- started on records of a form — what to do, the records it was started on, progress and outcome — and one row per
-- record with its own result (a Persian reason when it failed). The forms.bulk job applies the change to one record
-- after another as that person, through the same paths as a single edit. Written by the server only; read through the
-- API by the person who started the operation.

create table if not exists forms.bulk_ops (
  id                uuid primary key,
  form_id           uuid not null references forms.forms(id) on delete cascade,
  action            text not null,                      -- set | comment | watch | unwatch | delete
  params            jsonb not null default '{}'::jsonb, -- set: { set: { field: value, $status, $owner } }; comment: { body }
  selection         jsonb not null default '{}'::jsonb, -- how the records were chosen: { kind: ids | query, … } (no values)
  status            text not null default 'queued',     -- queued | running | done | cancelled | failed
  total             int not null default 0,
  processed         int not null default 0,
  succeeded         int not null default 0,
  unchanged         int not null default 0,
  failed            int not null default 0,
  skipped           int not null default 0,
  cancel_requested  boolean not null default false,
  created_by        uuid not null references iam.users(id),
  -- the request it came from: the job acts as the person from there (conditions of role assignments read the address)
  ip                text,
  user_agent        text,
  job_id            uuid,
  error             text,
  created_at        timestamptz not null default now(),
  started_at        timestamptz,
  finished_at       timestamptz
);
create index if not exists bulk_ops_form_idx on forms.bulk_ops (form_id, created_by, created_at desc);
create index if not exists bulk_ops_open_idx on forms.bulk_ops (created_by) where status in ('queued', 'running');
create index if not exists bulk_ops_finished_idx on forms.bulk_ops (finished_at) where finished_at is not null;

-- one row per selected record, in the order of the selection; no foreign key to the record: the result stays when a
-- record is purged from the recycle bin
create table if not exists forms.bulk_items (
  bulk_id     uuid not null references forms.bulk_ops(id) on delete cascade,
  seq         int not null,
  record_id   uuid not null,
  expected    int,                                     -- the version the person saw (null: the version it has when applied)
  status      text not null default 'pending',         -- pending | running | done | unchanged | failed | skipped
  message     text,                                    -- Persian: why it failed or was skipped
  version     int,                                     -- the record's version after the change
  watchers    uuid[],                                  -- watchers its change is told to in the operation's one notification
  at          timestamptz,
  primary key (bulk_id, seq)
);
create unique index if not exists bulk_items_record_idx on forms.bulk_items (bulk_id, record_id);
create index if not exists bulk_items_pending_idx on forms.bulk_items (bulk_id, seq) where status in ('pending', 'running');
