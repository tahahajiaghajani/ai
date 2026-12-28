-- Process engine & Kartable (bpm 02xx): engine bookkeeping on instances/tokens/tasks, timers, task actions
-- (claim, forward with margin note, return, awaiting info, delegation), CC copies, attachments, participants
-- (who sees a case), start-form drafts and decision table history. Idempotent.

-- ---------------------------------------------------------------------------------------- definitions
alter table bpm.processes add column if not exists draft_updated_at timestamptz;
alter table bpm.processes add column if not exists draft_updated_by uuid;

-- ---------------------------------------------------------------------------------------- instances
-- every instance of a call-activity tree shares the root: the engine locks the root row first, so one tree
-- is advanced by one transaction at a time and parent/child locks never deadlock
alter table bpm.instances add column if not exists root_instance_id uuid;
alter table bpm.instances add column if not exists suspended_at timestamptz;
alter table bpm.instances add column if not exists warn_at timestamptz;
alter table bpm.instances add column if not exists started_by uuid;
alter table bpm.instances add column if not exists case_form_key text;
update bpm.instances set root_instance_id = id where root_instance_id is null and parent_instance_id is null;
create index if not exists instances_root_idx on bpm.instances (root_instance_id);
create index if not exists instances_active_idx on bpm.instances (process_id) where status in ('active', 'suspended');
create index if not exists instances_search_idx on bpm.instances
  using gin (core.fa_normalize(coalesce(number, '') || ' ' || coalesce(title, '') || ' ' || coalesce(business_key, '')) gin_trgm_ops);

-- ---------------------------------------------------------------------------------------- tokens
-- wait_kind: task | timer | message | signal | event | call | join | scope | mi | async | incident | rework
alter table bpm.tokens add column if not exists wait_kind text;
alter table bpm.tokens add column if not exists activity_id bigint;
alter table bpm.tokens add column if not exists call_instance_id uuid;
alter table bpm.tokens add column if not exists data jsonb;
create index if not exists tokens_call_idx on bpm.tokens (call_instance_id) where call_instance_id is not null;

-- ---------------------------------------------------------------------------------------- tasks
-- status: open | waiting (awaiting information, SLA paused) | completed | cancelled | returned
alter table bpm.tasks add column if not exists form_key text;
alter table bpm.tasks add column if not exists field_states jsonb;
alter table bpm.tasks add column if not exists config jsonb;
alter table bpm.tasks add column if not exists candidate_role_keys text[] not null default '{}';
alter table bpm.tasks add column if not exists excluded_users uuid[] not null default '{}';
alter table bpm.tasks add column if not exists on_behalf_of uuid;
alter table bpm.tasks add column if not exists draft_by uuid;
alter table bpm.tasks add column if not exists draft_saved_at timestamptz;
alter table bpm.tasks add column if not exists paused_at timestamptz;
alter table bpm.tasks add column if not exists sla_remaining_seconds bigint;
alter table bpm.tasks add column if not exists warn_remaining_seconds bigint;
alter table bpm.tasks add column if not exists parent_task_id uuid;
alter table bpm.tasks add column if not exists return_info jsonb;
alter table bpm.tasks add column if not exists approval boolean not null default false;
alter table bpm.tasks add column if not exists updated_at timestamptz not null default now();
create index if not exists tasks_role_keys_idx on bpm.tasks using gin (candidate_role_keys) where status = 'open';
create index if not exists tasks_open_idx on bpm.tasks (status, created_at desc) where status in ('open', 'waiting');
create index if not exists tasks_completed_by_idx on bpm.tasks (completed_by, completed_at desc) where completed_by is not null;
create index if not exists tasks_behalf_idx on bpm.tasks (on_behalf_of, completed_at desc) where on_behalf_of is not null;
create index if not exists tasks_draft_idx on bpm.tasks (draft_by) where draft_by is not null and status = 'open';
create index if not exists tasks_delegated_idx on bpm.tasks (delegated_from) where delegated_from is not null;
create index if not exists tasks_parent_idx on bpm.tasks (parent_task_id) where parent_task_id is not null;
create index if not exists tasks_token_idx on bpm.tasks (token_id) where token_id is not null;

-- ---------------------------------------------------------------------------------------- timers
-- intermediate timer events, boundary timers and event-based gateway timers; each one has a job (lane engine)
create table if not exists bpm.timers (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  token_id     uuid not null,
  node_id      text not null,
  kind         text not null,                    -- catch | boundary | event
  due_at       timestamptz not null,
  cycle        text,                             -- what is left of a cycle (R3/PT1H, cron) for non-interrupting repeats
  job_id       uuid,
  status       text not null default 'waiting',  -- waiting | fired | cancelled
  created_at   timestamptz not null default now()
);
create index if not exists timers_instance_idx on bpm.timers (instance_id) where status = 'waiting';
create index if not exists timers_token_idx on bpm.timers (token_id) where status = 'waiting';

-- ---------------------------------------------------------------------------------------- kartable
-- every action on a task (the margin note «هامش» of a forward stays here for the case history)
create table if not exists bpm.task_actions (
  id              uuid primary key,
  task_id         uuid,
  instance_id     uuid not null references bpm.instances(id) on delete cascade,
  action          text not null,   -- claim | unclaim | forward | delegate | cc | return | request_info | answer_info | resume | reassign | complete | escalate | remind | draft
  actor_id        uuid,
  on_behalf_of    uuid,
  target_user_id  uuid,
  note            text,
  data            jsonb,
  created_at      timestamptz not null default now()
);
create index if not exists task_actions_instance_idx on bpm.task_actions (instance_id, created_at);
create index if not exists task_actions_actor_idx on bpm.task_actions (actor_id, action, created_at desc);
create index if not exists task_actions_task_idx on bpm.task_actions (task_id, created_at);

-- informational copies «رونوشت»
create table if not exists bpm.task_cc (
  id           uuid primary key,
  task_id      uuid,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  user_id      uuid not null,
  from_user    uuid,
  note         text,
  created_at   timestamptz not null default now(),
  read_at      timestamptz
);
create index if not exists task_cc_user_idx on bpm.task_cc (user_id, created_at desc);
create index if not exists task_cc_instance_idx on bpm.task_cc (instance_id);

create table if not exists bpm.attachments (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  task_id      uuid,
  blob_id      uuid not null references core.blobs(id),
  name         text not null,
  uploaded_by  uuid,
  created_at   timestamptz not null default now(),
  deleted_at   timestamptz
);
create index if not exists attachments_instance_idx on bpm.attachments (instance_id) where deleted_at is null;
create index if not exists attachments_blob_idx on bpm.attachments (blob_id);

-- people who see a case through participation (initiator, assignees, performers, CC, forwarders, delegates);
-- open tasks' candidates (groups, units, roles) are matched dynamically on top of this
create table if not exists bpm.participants (
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  user_id      uuid not null,
  role         text not null,
  added_at     timestamptz not null default now(),
  primary key (instance_id, user_id, role)
);
create index if not exists participants_user_idx on bpm.participants (user_id, instance_id);

-- start-form drafts «پیش‌نویس»
create table if not exists bpm.drafts (
  id          uuid primary key,
  process_id  uuid not null references bpm.processes(id) on delete cascade,
  user_id     uuid not null,
  title       text,
  data        jsonb not null default '{}'::jsonb,
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now()
);
create index if not exists drafts_user_idx on bpm.drafts (user_id, updated_at desc);

-- ---------------------------------------------------------------------------------------- incidents, comments
alter table bpm.incidents add column if not exists kind text;
alter table bpm.incidents add column if not exists job_id uuid;
alter table bpm.incidents add column if not exists attempts int not null default 0;
create index if not exists incidents_instance_idx on bpm.incidents (instance_id) where resolved_at is null;
alter table bpm.comments add column if not exists deleted_at timestamptz;

create index if not exists activity_log_task_idx on bpm.activity_log (task_id) where task_id is not null;
create index if not exists subscriptions_token_idx on bpm.subscriptions (token_id);
create index if not exists subscriptions_instance_idx on bpm.subscriptions (instance_id);

-- ---------------------------------------------------------------------------------------- decision tables
alter table bpm.decisions add column if not exists description text;
create table if not exists bpm.decision_versions (
  decision_id  uuid not null references bpm.decisions(id) on delete cascade,
  version      int not null,
  definition   jsonb not null,
  saved_by     uuid,
  saved_at     timestamptz not null default now(),
  note         text,
  primary key (decision_id, version)
);
