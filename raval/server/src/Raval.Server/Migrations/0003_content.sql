-- Workspaces and the content of every module: forms and lists, processes (BPMN engine), documents (RAG),
-- AI providers and usage, reports, dashboards and insights. Modules add their own later files
-- (forms 01xx, bpm 02xx, docs/ai 03xx, reports 04xx, identity/admin 05xx).

create extension if not exists vector;

create table if not exists core.workspaces (
  id            uuid primary key,
  securable_id  uuid not null references iam.securables(id),
  key           text not null,
  name          text not null,
  description   text,
  icon          text,
  color         text,
  created_by    uuid,
  created_at    timestamptz not null default now(),
  archived_at   timestamptz
);
create unique index if not exists workspaces_key_uq on core.workspaces (key);

-- row-locked counters for human numbers (scope e.g. 'form:<id>:1405')
create table if not exists core.counters (
  scope  text primary key,
  value  bigint not null default 0
);

-- ============================================================================ forms & lists
create table if not exists forms.forms (
  id               uuid primary key,
  workspace_id     uuid not null references core.workspaces(id),
  securable_id     uuid not null references iam.securables(id),
  key              text not null,
  title            text not null,
  description      text,
  icon             text,
  kind             text not null default 'form',     -- form | list
  status           text not null default 'draft',    -- draft | published | archived
  current_version  int,
  draft_schema     jsonb not null default '{"components":[]}'::jsonb,
  settings         jsonb not null default '{}'::jsonb,
  created_by       uuid,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  deleted_at       timestamptz
);
create unique index if not exists forms_key_uq on forms.forms (key) where deleted_at is null;
create index if not exists forms_ws_idx on forms.forms (workspace_id);

create table if not exists forms.form_versions (
  form_id       uuid not null references forms.forms(id) on delete cascade,
  version       int not null,
  schema        jsonb not null,
  published_by  uuid,
  published_at  timestamptz not null default now(),
  note          text,
  primary key (form_id, version)
);

create table if not exists forms.records (
  id                   uuid primary key,
  form_id              uuid not null references forms.forms(id),
  form_version         int not null,
  number               text,
  data                 jsonb not null default '{}'::jsonb,
  status               text not null default 'submitted',   -- draft | submitted | archived
  securable_id         uuid references iam.securables(id),   -- set only when the item has unique permissions
  owner_id             uuid,
  org_unit_id          uuid,
  process_instance_id  uuid,
  created_by           uuid,
  created_at           timestamptz not null default now(),
  updated_by           uuid,
  updated_at           timestamptz not null default now(),
  version              int not null default 1,
  search               tsvector,
  deleted_at           timestamptz
);
create index if not exists records_form_created_idx on forms.records (form_id, created_at desc) where deleted_at is null;
create unique index if not exists records_form_number_uq on forms.records (form_id, number) where number is not null;
create index if not exists records_data_idx on forms.records using gin (data jsonb_path_ops);
create index if not exists records_search_idx on forms.records using gin (search);
create index if not exists records_instance_idx on forms.records (process_instance_id) where process_instance_id is not null;
create index if not exists records_owner_idx on forms.records (form_id, owner_id);
create index if not exists records_unit_idx on forms.records (form_id, org_unit_id);

create table if not exists forms.record_history (
  id          bigserial primary key,
  record_id   uuid not null references forms.records(id) on delete cascade,
  version     int not null,
  action      text not null,       -- create | update | status | delete | restore
  changes     jsonb not null,      -- { field: { "from": ..., "to": ... } }
  changed_by  uuid,
  changed_at  timestamptz not null default now()
);
create index if not exists record_history_record_idx on forms.record_history (record_id, id desc);

create table if not exists forms.record_files (
  record_id  uuid not null references forms.records(id) on delete cascade,
  field_key  text not null,
  blob_id    uuid not null references core.blobs(id),
  primary key (record_id, field_key, blob_id)
);
create index if not exists record_files_blob_idx on forms.record_files (blob_id);

create table if not exists forms.record_comments (
  id          uuid primary key,
  record_id   uuid not null references forms.records(id) on delete cascade,
  author_id   uuid not null,
  body        text not null,
  created_at  timestamptz not null default now(),
  deleted_at  timestamptz
);
create index if not exists record_comments_record_idx on forms.record_comments (record_id, created_at);

create table if not exists forms.views (
  id          uuid primary key,
  form_id     uuid not null references forms.forms(id) on delete cascade,
  name        text not null,
  owner_id    uuid,                 -- null: shared view
  definition  jsonb not null,       -- { columns, filter, sort, groupBy, pageSize }
  is_default  boolean not null default false,
  created_at  timestamptz not null default now()
);
create index if not exists views_form_idx on forms.views (form_id);

-- ============================================================================ processes (BPMN engine)
create table if not exists bpm.processes (
  id               uuid primary key,
  workspace_id     uuid not null references core.workspaces(id),
  securable_id     uuid not null references iam.securables(id),
  key              text not null,
  name             text not null,
  description      text,
  category         text,
  icon             text,
  status           text not null default 'draft',   -- draft | published | archived
  current_version  int,
  draft_xml        text,
  settings         jsonb not null default '{}'::jsonb,
  created_by       uuid,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  deleted_at       timestamptz
);
create unique index if not exists processes_key_uq on bpm.processes (key) where deleted_at is null;
create index if not exists processes_ws_idx on bpm.processes (workspace_id);

create table if not exists bpm.process_versions (
  id            uuid primary key,
  process_id    uuid not null references bpm.processes(id) on delete cascade,
  version       int not null,
  bpmn_xml      text not null,
  model         jsonb not null,      -- parsed, validated executable model
  published_by  uuid,
  published_at  timestamptz not null default now(),
  note          text
);
create unique index if not exists process_versions_uq on bpm.process_versions (process_id, version);

create table if not exists bpm.instances (
  id                  uuid primary key,
  process_id          uuid not null references bpm.processes(id),
  version_id          uuid not null references bpm.process_versions(id),
  number              text,
  title               text,
  status              text not null default 'active',   -- active | suspended | completed | cancelled | failed
  business_key        text,
  variables           jsonb not null default '{}'::jsonb,
  initiator_id        uuid,
  org_unit_id         uuid,
  record_id           uuid,
  parent_instance_id  uuid references bpm.instances(id),
  parent_token_id     uuid,
  priority            int not null default 0,
  started_at          timestamptz not null default now(),
  ended_at            timestamptz,
  due_at              timestamptz,
  sla_status          text not null default 'on_track',  -- on_track | at_risk | breached
  current_nodes       text[] not null default '{}',
  securable_id        uuid references iam.securables(id),
  end_reason          text,
  updated_at          timestamptz not null default now(),
  version             int not null default 1
);
create index if not exists instances_process_idx on bpm.instances (process_id, started_at desc);
create index if not exists instances_status_idx on bpm.instances (status, started_at desc);
create index if not exists instances_initiator_idx on bpm.instances (initiator_id, started_at desc);
create unique index if not exists instances_number_uq on bpm.instances (process_id, number) where number is not null;
create index if not exists instances_bkey_idx on bpm.instances (business_key) where business_key is not null;
create index if not exists instances_parent_idx on bpm.instances (parent_instance_id) where parent_instance_id is not null;

create table if not exists bpm.tokens (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  node_id      text not null,
  status       text not null default 'active',   -- active | waiting | done | cancelled
  parent_id    uuid,                             -- scope token (sub-process, multi-instance body)
  fork_key     text,                             -- gateway join bookkeeping
  loop         jsonb,                            -- multi-instance counters / item
  vars         jsonb,                            -- local variables
  created_at   timestamptz not null default now(),
  updated_at   timestamptz not null default now()
);
create index if not exists tokens_instance_idx on bpm.tokens (instance_id) where status in ('active','waiting');

create table if not exists bpm.tasks (
  id                uuid primary key,
  instance_id       uuid not null references bpm.instances(id) on delete cascade,
  token_id          uuid,
  process_id        uuid not null,
  node_id           text not null,
  name              text not null,
  description       text,
  kind              text not null default 'user',   -- user | approval | manual
  form_id           uuid,
  form_version      int,
  record_id         uuid,
  assignee_id       uuid,
  candidate_users   uuid[] not null default '{}',
  candidate_groups  uuid[] not null default '{}',
  candidate_units   uuid[] not null default '{}',
  candidate_roles   jsonb,                         -- [{roleId, unitId|null}]
  status            text not null default 'open',  -- open | completed | cancelled
  priority          int not null default 0,
  due_at            timestamptz,
  warn_at           timestamptz,
  created_at        timestamptz not null default now(),
  claimed_at        timestamptz,
  completed_at      timestamptz,
  completed_by      uuid,
  outcome           text,
  comment           text,
  data              jsonb,
  delegated_from    uuid,
  escalation_level  int not null default 0,
  sla_status        text not null default 'on_track'
);
create index if not exists tasks_assignee_idx on bpm.tasks (assignee_id, status, created_at desc);
create index if not exists tasks_cand_users_idx on bpm.tasks using gin (candidate_users) where status = 'open';
create index if not exists tasks_cand_groups_idx on bpm.tasks using gin (candidate_groups) where status = 'open';
create index if not exists tasks_cand_units_idx on bpm.tasks using gin (candidate_units) where status = 'open';
create index if not exists tasks_instance_idx on bpm.tasks (instance_id);
create index if not exists tasks_due_idx on bpm.tasks (due_at) where status = 'open';
create index if not exists tasks_process_idx on bpm.tasks (process_id, node_id, created_at desc);

create table if not exists bpm.activity_log (
  id           bigserial primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  process_id   uuid not null,
  version_id   uuid not null,
  node_id      text not null,
  node_type    text not null,
  node_name    text,
  token_id     uuid,
  task_id      uuid,
  started_at   timestamptz not null default now(),
  ended_at     timestamptz,
  actor_id     uuid,
  outcome      text,
  data         jsonb
);
create index if not exists activity_log_instance_idx on bpm.activity_log (instance_id, id);
create index if not exists activity_log_process_idx on bpm.activity_log (process_id, started_at);

create table if not exists bpm.subscriptions (
  id               uuid primary key,
  instance_id      uuid not null references bpm.instances(id) on delete cascade,
  token_id         uuid not null,
  node_id          text not null,
  kind             text not null,     -- message | signal
  name             text not null,
  correlation_key  text,
  created_at       timestamptz not null default now()
);
create index if not exists subscriptions_lookup_idx on bpm.subscriptions (kind, name, correlation_key);

create table if not exists bpm.incidents (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  token_id     uuid,
  node_id      text,
  error        text not null,
  details      jsonb,
  created_at   timestamptz not null default now(),
  resolved_at  timestamptz,
  resolved_by  uuid
);
create index if not exists incidents_open_idx on bpm.incidents (created_at desc) where resolved_at is null;

create table if not exists bpm.decisions (
  id            uuid primary key,
  workspace_id  uuid references core.workspaces(id),
  key           text not null,
  name          text not null,
  version       int not null default 1,
  definition    jsonb not null,      -- decision table: inputs, outputs, rules, hitPolicy
  created_by    uuid,
  updated_at    timestamptz not null default now()
);
create unique index if not exists decisions_key_uq on bpm.decisions (key);

create table if not exists bpm.comments (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  task_id      uuid,
  author_id    uuid not null,
  body         text not null,
  created_at   timestamptz not null default now()
);
create index if not exists comments_instance_idx on bpm.comments (instance_id, created_at);

-- ============================================================================ documents (libraries, versions, RAG chunks)
create table if not exists docs.libraries (
  id            uuid primary key,
  workspace_id  uuid not null references core.workspaces(id),
  securable_id  uuid not null references iam.securables(id),
  key           text not null,
  name          text not null,
  description   text,
  settings      jsonb not null default '{}'::jsonb,   -- versioning, checkout, approval, ai, metadata columns
  created_by    uuid,
  created_at    timestamptz not null default now(),
  deleted_at    timestamptz
);
create unique index if not exists libraries_key_uq on docs.libraries (key) where deleted_at is null;

create table if not exists docs.folders (
  id            uuid primary key,
  library_id    uuid not null references docs.libraries(id) on delete cascade,
  parent_id     uuid references docs.folders(id) on delete cascade,
  name          text not null,
  securable_id  uuid references iam.securables(id),
  created_by    uuid,
  created_at    timestamptz not null default now(),
  deleted_at    timestamptz
);
create index if not exists folders_library_idx on docs.folders (library_id, parent_id);

create table if not exists docs.documents (
  id                  uuid primary key,
  library_id          uuid not null references docs.libraries(id),
  folder_id           uuid references docs.folders(id),
  name                text not null,
  title               text,
  current_version_id  uuid,
  version_label       text,
  status              text not null default 'published',  -- draft | pending_approval | published
  metadata            jsonb not null default '{}'::jsonb,
  tags                text[] not null default '{}',
  securable_id        uuid references iam.securables(id),
  checked_out_by      uuid,
  checked_out_at      timestamptz,
  content_type        text,
  size                bigint,
  summary             text,
  language            text,
  index_status        text not null default 'pending',     -- pending | indexing | indexed | failed | skipped
  index_error         text,
  search              tsvector,
  created_by          uuid,
  created_at          timestamptz not null default now(),
  updated_by          uuid,
  updated_at          timestamptz not null default now(),
  deleted_at          timestamptz
);
create index if not exists documents_library_idx on docs.documents (library_id, folder_id) where deleted_at is null;
create index if not exists documents_search_idx on docs.documents using gin (search);
create index if not exists documents_meta_idx on docs.documents using gin (metadata jsonb_path_ops);

create table if not exists docs.document_versions (
  id           uuid primary key,
  document_id  uuid not null references docs.documents(id) on delete cascade,
  major        int not null,
  minor        int not null default 0,
  label        text not null,
  blob_id      uuid not null references core.blobs(id),
  size         bigint not null,
  comment      text,
  created_by   uuid,
  created_at   timestamptz not null default now()
);
create index if not exists document_versions_doc_idx on docs.document_versions (document_id, created_at desc);

create table if not exists docs.chunks (
  id           bigserial primary key,
  document_id  uuid not null references docs.documents(id) on delete cascade,
  version_id   uuid not null,
  ord          int not null,
  heading      text,
  page         int,
  content      text not null,
  tokens       int not null default 0,
  tsv          tsvector,
  embedding    vector,
  embed_model  text,
  created_at   timestamptz not null default now()
);
create index if not exists chunks_doc_idx on docs.chunks (document_id, ord);
create index if not exists chunks_tsv_idx on docs.chunks using gin (tsv);
create index if not exists chunks_trgm_idx on docs.chunks using gin (content gin_trgm_ops);
-- vector indexes are created at run time for the active embedding model's dimension (docs/spec/RAG.md)

create table if not exists docs.conversations (
  id          uuid primary key,
  user_id     uuid not null,
  title       text,
  scope       jsonb not null default '{}'::jsonb,   -- { libraries: [...], workspaceId }
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now()
);
create index if not exists conversations_user_idx on docs.conversations (user_id, updated_at desc);

create table if not exists docs.messages (
  id               uuid primary key,
  conversation_id  uuid not null references docs.conversations(id) on delete cascade,
  role             text not null,     -- user | assistant
  content          text not null,
  citations        jsonb,
  model            text,
  tokens_in        int,
  tokens_out       int,
  feedback         int,               -- -1 | 0 | 1
  created_at       timestamptz not null default now()
);
create index if not exists messages_conv_idx on docs.messages (conversation_id, created_at);

-- ============================================================================ AI
create table if not exists ai.providers (
  id               uuid primary key,
  name             text not null,
  kind             text not null,       -- managed (bundled llama.cpp) | openai (any OpenAI-compatible: vLLM, Ollama, LM Studio, TGI)
  base_url         text,
  api_key          text,                -- encrypted
  models           jsonb not null default '{}'::jsonb,   -- { chat: "...", chatLarge: "...", embed: "...", rerank: "..." }
  enabled          boolean not null default true,
  priority         int not null default 0,
  max_concurrency  int not null default 2,
  settings         jsonb not null default '{}'::jsonb,
  created_at       timestamptz not null default now()
);

create table if not exists ai.usage (
  id           bigserial primary key,
  at           timestamptz not null default now(),
  user_id      uuid,
  feature      text not null,
  provider     text,
  model        text,
  priority     text,
  queue_ms     int,
  duration_ms  int,
  tokens_in    int,
  tokens_out   int,
  status       text not null,     -- ok | error | rejected | cancelled | timeout
  error        text
);
create index if not exists usage_at_idx on ai.usage (at desc);
create index if not exists usage_user_idx on ai.usage (user_id, at desc);

create table if not exists ai.prompts (
  key         text primary key,
  template    text not null,
  updated_at  timestamptz not null default now(),
  updated_by  uuid
);

-- ============================================================================ reports, dashboards, insights
create table if not exists rpt.reports (
  id            uuid primary key,
  workspace_id  uuid references core.workspaces(id),
  securable_id  uuid not null references iam.securables(id),
  title         text not null,
  description   text,
  spec          jsonb not null,       -- query spec (docs/spec/REPORTS.md)
  visual        jsonb not null,       -- chart / table / kpi definition
  source        text not null default 'manual',   -- manual | ai
  prompt        text,
  created_by    uuid,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  deleted_at    timestamptz
);

create table if not exists rpt.dashboards (
  id            uuid primary key,
  workspace_id  uuid references core.workspaces(id),
  securable_id  uuid not null references iam.securables(id),
  title         text not null,
  kind          text not null default 'dashboard',   -- dashboard | infographic
  layout        jsonb not null default '[]'::jsonb,
  filters       jsonb not null default '[]'::jsonb,
  created_by    uuid,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  deleted_at    timestamptz
);

create table if not exists rpt.schedules (
  id            uuid primary key,
  report_id     uuid references rpt.reports(id) on delete cascade,
  dashboard_id  uuid references rpt.dashboards(id) on delete cascade,
  schedule      jsonb not null,       -- { every: day|week|month, at: "07:30", weekday, jalaliDay }
  recipients    jsonb not null,       -- [{type:user|group, id}]
  format        text not null default 'xlsx',
  enabled       boolean not null default true,
  last_run_at   timestamptz,
  next_run_at   timestamptz,
  created_by    uuid,
  created_at    timestamptz not null default now()
);

create table if not exists rpt.insights (
  id           uuid primary key,
  kind         text not null,      -- forecast | anomaly | bottleneck | sla_risk | workload | recommendation
  scope        jsonb not null default '{}'::jsonb,
  securable_id uuid,               -- who may read it (the process/form it is about)
  title        text not null,
  body         text,
  data         jsonb,
  severity     text not null default 'info',   -- info | warning | critical
  created_at   timestamptz not null default now(),
  valid_until  timestamptz,
  dismissed_at timestamptz,
  dismissed_by uuid
);
create index if not exists insights_created_idx on rpt.insights (created_at desc);
