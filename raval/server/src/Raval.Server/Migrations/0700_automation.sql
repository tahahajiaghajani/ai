-- Automation rules (docs/spec/WORK.md §C): rules over form records, their runs, the outbox cursor over
-- forms.record_history / forms.record_comments and the events a rule produced (loop protection without
-- touching the forms module). Owner: Modules/Automation.
create schema if not exists auto;

-- ---------------------------------------------------------------------------- rules
create table if not exists auto.rules (
  id              uuid primary key,
  workspace_id    uuid not null references core.workspaces(id),
  form_id         uuid references forms.forms(id),            -- null: every form of the workspace (system fields only)
  securable_id    uuid not null references iam.securables(id), -- child of the form (or workspace): inherits its ACL
  name            text not null,
  description     text,
  enabled         boolean not null default true,
  enabled_at      timestamptz not null default now(),         -- events before it are not the rule's business
  trigger_type    text not null,
  trigger         jsonb not null,
  condition       jsonb,                                      -- Condition JSON (Core/Conditions)
  condition_text  text,                                       -- the RQL text the builder may keep beside it
  actions         jsonb not null default '[]'::jsonb,         -- ordered; webhook secrets encrypted ("v1:…")
  run_as          text not null default 'owner',
  owner_id        uuid not null references iam.users(id),     -- the author: the identity the rule acts as
  rate_limit      int not null default 10,                    -- runs per record per hour
  next_run_at     timestamptz,                                -- schedule triggers
  last_error      text,                                       -- rule-level problems (schedule without identity …)
  last_error_at   timestamptz,
  version         int not null default 1,
  created_by      uuid,
  created_at      timestamptz not null default now(),
  updated_by      uuid,
  updated_at      timestamptz not null default now(),
  deleted_at      timestamptz,
  constraint rules_run_as_chk check (run_as in ('owner', 'system')),
  constraint rules_trigger_chk check (trigger_type in ('record.created', 'record.updated', 'record.status', 'record.commented', 'schedule', 'manual'))
);
create index if not exists rules_workspace_idx on auto.rules (workspace_id) where deleted_at is null;
create index if not exists rules_form_idx on auto.rules (form_id) where deleted_at is null;
create index if not exists rules_due_idx on auto.rules (next_run_at) where deleted_at is null and enabled and trigger_type = 'schedule';

-- ---------------------------------------------------------------------------- runs
create table if not exists auto.runs (
  id            uuid primary key,
  rule_id       uuid not null references auto.rules(id) on delete cascade,
  workspace_id  uuid not null,
  form_id       uuid not null,
  record_id     uuid not null,
  event_key     text not null,                  -- h:<history id> | c:<comment id> | s:<slot> | m:<request id>
  trigger       text not null,
  event         jsonb not null default '{}'::jsonb,  -- what happened (keys only, never values)
  actor_id      uuid,                           -- the person who caused the event
  depth         int not null default 1,         -- 1 = caused by a person; n = caused by a run of depth n-1
  status        text not null default 'queued',
  skip_code     text,
  error         text,                           -- Persian, for people
  actions       jsonb not null default '[]'::jsonb,  -- per-action log
  created_at    timestamptz not null default now(),
  started_at    timestamptz,
  finished_at   timestamptz,
  duration_ms   int,
  constraint runs_status_chk check (status in ('queued', 'running', 'ok', 'skipped', 'failed'))
);
-- an event runs a rule once per record, however often the outbox is read
create unique index if not exists runs_event_uq on auto.runs (rule_id, event_key, record_id);
create index if not exists runs_rule_idx on auto.runs (rule_id, created_at desc);
create index if not exists runs_record_idx on auto.runs (record_id, created_at desc);
create index if not exists runs_workspace_idx on auto.runs (workspace_id, created_at desc);
create index if not exists runs_limit_idx on auto.runs (rule_id, record_id, created_at desc) where status <> 'skipped';
create index if not exists runs_open_idx on auto.runs (status) where status in ('queued', 'running');

-- ---------------------------------------------------------------------------- loop protection
-- history rows and comments written by a run: the dispatcher reads the producing rule and the chain depth here
create table if not exists auto.produced (
  event_key   text primary key,                 -- h:<history id> | c:<comment id>
  record_id   uuid not null,
  rule_id     uuid not null,
  run_id      uuid not null,
  depth       int not null,
  created_at  timestamptz not null default now()
);
create index if not exists produced_run_idx on auto.produced (run_id);
create index if not exists produced_record_idx on auto.produced (record_id);

-- ---------------------------------------------------------------------------- outbox cursor (one row, row-locked)
create table if not exists auto.cursor (
  id              int primary key default 1,
  history_id      bigint not null default 0,    -- every history row up to here is dispatched
  gap_at          bigint,                       -- first missing history id after the cursor (an open or rolled-back transaction)
  gap_xmax        bigint,                       -- pg_snapshot_xmax when that gap was first seen
  comments_since  timestamptz not null default now(),
  updated_at      timestamptz not null default now(),
  constraint cursor_single_chk check (id = 1)
);
insert into auto.cursor (id, history_id, comments_since)
select 1, coalesce((select max(id) from forms.record_history), 0), now()
on conflict (id) do nothing;

-- comments already dispatched (comment ids are time-ordered uuids, not a sequence)
create table if not exists auto.seen_comments (
  comment_id  uuid primary key,
  seen_at     timestamptz not null default now()
);
create index if not exists seen_comments_at_idx on auto.seen_comments (seen_at);
