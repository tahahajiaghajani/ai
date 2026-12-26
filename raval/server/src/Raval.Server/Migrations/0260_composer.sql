-- The composer («ساخت کامل با هوش مصنوعی», docs/spec/COMPOSER.md §5): one row per process a person asked to be built from
-- a Persian description — the description, the person's answers and instructions, the stage machine's state (the plan,
-- each agent's JSON, repair rounds, notes), the compiled preview and, once created, the process and forms it made. Its
-- work is the job process.compose (lane ai), one stage per run. Only its owner reads or acts on it, administrators
-- included: it holds their description. Written by the server only. Idempotent.
create table if not exists bpm.compositions (
  id            uuid primary key,
  owner_id      uuid not null references iam.users(id),
  workspace_id  uuid not null references core.workspaces(id),
  status        text not null default 'queued',
  stage         text,                                  -- gather | structure | forms | compile | repair | review | done
  description   text not null,
  name          text,                                  -- the name the person gave (else the plan's)
  answers       jsonb not null default '[]'::jsonb,    -- [{questionId, value}]
  state         jsonb not null default '{}'::jsonb,    -- plan, agents' JSON, instructions, repair rounds, notes
  preview       jsonb,                                 -- the compiled Composition
  error         text,                                  -- Persian: why it stopped
  ai_used       boolean not null default false,
  process_id    uuid,
  form_ids      uuid[],
  -- the job doing its work now, and the request that asked for it: the job acts as the person from there (conditions of
  -- role assignments read the address), as bulk operations do
  job_id        uuid,
  ip            text,
  user_agent    text,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  committed_at  timestamptz,
  constraint compositions_status_ck check (status in ('queued', 'running', 'questions', 'ready', 'failed', 'committed', 'cancelled'))
);
create index if not exists compositions_owner_idx on bpm.compositions (owner_id, created_at desc, id desc);
-- the daily cleanup's scan: rows not being worked on, oldest first
create index if not exists compositions_created_idx on bpm.compositions (created_at) where status not in ('queued', 'running');
