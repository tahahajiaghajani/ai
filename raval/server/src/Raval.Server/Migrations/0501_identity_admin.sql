-- Identity, administration and notifications (module "admin", range 05xx).
-- Users: service accounts, status history, directory link. Groups: owners, membership source/added-by.
-- Org chart: path maintained by trigger (insert/move, cycle-safe). Business roles: assignment metadata.
-- Separation of duties rules, directory sync runs, access request/review extensions, API token metadata,
-- notification templates/preferences/deliveries, backups and audit checkpoints/verifications.

-- ---------------------------------------------------------------------------------------------- users
alter table iam.users add column if not exists is_service boolean not null default false;   -- API-only account, no interactive sign-in
alter table iam.users add column if not exists directory_dn text;                           -- distinguished name in LDAP/AD (manager links)
alter table iam.users add column if not exists status_reason text;
alter table iam.users add column if not exists status_changed_at timestamptz;
alter table iam.users add column if not exists created_by uuid;
alter table iam.users add column if not exists last_synced_at timestamptz;
create unique index if not exists users_national_code_uq on iam.users (national_code) where national_code is not null and deleted_at is null;
create unique index if not exists users_employee_no_uq on iam.users (employee_no) where employee_no is not null and deleted_at is null;
create index if not exists users_directory_dn_idx on iam.users (lower(directory_dn)) where directory_dn is not null;

-- ---------------------------------------------------------------------------------------------- groups
alter table iam.groups add column if not exists updated_at timestamptz;
alter table iam.groups add column if not exists created_by uuid;
alter table iam.groups add column if not exists directory_dn text;
alter table iam.groups add column if not exists last_synced_at timestamptz;
create index if not exists groups_directory_dn_idx on iam.groups (lower(directory_dn)) where directory_dn is not null;
create unique index if not exists groups_external_uq on iam.groups (kind, external_id) where external_id is not null and deleted_at is null;

alter table iam.group_members add column if not exists added_by uuid;
alter table iam.group_members add column if not exists source text not null default 'manual';  -- manual | ldap

-- group owners manage the members of their group without the global "manage groups" permission
create table if not exists iam.group_owners (
  group_id  uuid not null references iam.groups(id) on delete cascade,
  user_id   uuid not null references iam.users(id) on delete cascade,
  added_at  timestamptz not null default now(),
  primary key (group_id, user_id)
);
create index if not exists group_owners_user_idx on iam.group_owners (user_id);

-- ---------------------------------------------------------------------------------------------- org chart
alter table iam.org_units add column if not exists external_id text;
alter table iam.org_units add column if not exists description text;
alter table iam.org_units add column if not exists updated_at timestamptz;
create index if not exists org_units_external_idx on iam.org_units (external_id) where external_id is not null;

-- path = ancestors from the root, self included. Kept by the database on insert and on a move (parent change),
-- with the whole subtree re-pointed in the same statement; a move under its own subtree is refused.
create or replace function iam.org_units_set_path() returns trigger
language plpgsql as $$
declare
  parent_path uuid[];
begin
  if tg_op = 'UPDATE' and new.parent_id is not distinct from old.parent_id then
    return new;
  end if;
  if new.parent_id is null then
    new.path := array[new.id];
  else
    select path into parent_path from iam.org_units where id = new.parent_id;
    if parent_path is null then
      raise exception 'parent org unit % not found', new.parent_id using errcode = '23503';
    end if;
    if new.id = any(parent_path) then
      raise exception 'org unit % cannot move under its own subtree', new.id using errcode = '23514';
    end if;
    new.path := parent_path || new.id;
  end if;
  if tg_op = 'UPDATE' then
    update iam.org_units c
       set path = new.path || c.path[array_position(c.path, new.id) + 1 :]
     where new.id = any(c.path) and c.id <> new.id;
  end if;
  return new;
end $$;

drop trigger if exists org_units_path_trg on iam.org_units;
create trigger org_units_path_trg before insert or update of parent_id on iam.org_units
  for each row execute function iam.org_units_set_path();

-- repair paths written before the trigger existed
with recursive t(id, path) as (
  select id, array[id] from iam.org_units where parent_id is null
  union all
  select c.id, t.path || c.id from iam.org_units c join t on c.parent_id = t.id
)
update iam.org_units o set path = t.path from t where o.id = t.id and o.path is distinct from t.path;

-- ---------------------------------------------------------------------------------------------- business roles
alter table iam.roles add column if not exists category text;
alter table iam.roles add column if not exists updated_at timestamptz;
alter table iam.user_roles add column if not exists assigned_by uuid;
alter table iam.user_roles add column if not exists assigned_at timestamptz not null default now();
alter table iam.user_roles add column if not exists note text;
alter table iam.user_roles add column if not exists source text not null default 'manual';

-- static separation of duties: nobody holds both sides (role/group) of a rule
create table if not exists iam.sod_rules (
  id           uuid primary key,
  name         text not null,
  left_type    text not null,     -- role | group
  left_id      uuid not null,
  right_type   text not null,     -- role | group
  right_id     uuid not null,
  enforcement  text not null default 'block',  -- block | warn
  description  text,
  created_by   uuid,
  created_at   timestamptz not null default now(),
  constraint sod_rules_types_chk check (left_type in ('role','group') and right_type in ('role','group')),
  constraint sod_rules_enforcement_chk check (enforcement in ('block','warn'))
);

-- ---------------------------------------------------------------------------------------------- access requests / reviews
alter table iam.access_requests add column if not exists valid_to timestamptz;
alter table iam.access_requests add column if not exists assignment_id uuid;
alter table iam.access_requests add column if not exists granted_level_id uuid;
create index if not exists access_requests_requester_idx on iam.access_requests (requester_id, created_at desc);
create index if not exists access_requests_securable_idx on iam.access_requests (securable_id) where status = 'pending';

alter table iam.access_reviews add column if not exists kind text not null default 'securable';  -- securable | group
alter table iam.access_reviews add column if not exists group_id uuid references iam.groups(id) on delete cascade;
alter table iam.access_reviews add column if not exists description text;
alter table iam.access_reviews add column if not exists default_decision text;                   -- keep | remove (undecided items when applied)
alter table iam.access_reviews add column if not exists auto_apply boolean not null default false;
alter table iam.access_reviews add column if not exists applied_at timestamptz;
alter table iam.access_reviews add column if not exists reminded_at timestamptz;
create index if not exists access_reviews_reviewer_idx on iam.access_reviews (reviewer_id, status);

alter table iam.access_review_items add column if not exists decided_by uuid;
alter table iam.access_review_items add column if not exists applied_at timestamptz;
alter table iam.access_review_items add column if not exists principal_type text;
alter table iam.access_review_items add column if not exists principal_id uuid;

-- ---------------------------------------------------------------------------------------------- API tokens
alter table iam.api_tokens add column if not exists created_by uuid;
alter table iam.api_tokens add column if not exists description text;
create index if not exists api_tokens_user_idx on iam.api_tokens (user_id);

-- ---------------------------------------------------------------------------------------------- directory sync
create table if not exists iam.directory_sync_runs (
  id           uuid primary key,
  started_at   timestamptz not null default now(),
  finished_at  timestamptz,
  status       text not null default 'running',   -- running | ok | failed
  trigger      text not null default 'scheduled', -- scheduled | manual
  stats        jsonb not null default '{}'::jsonb,
  error        text,
  triggered_by uuid
);
create index if not exists directory_sync_runs_started_idx on iam.directory_sync_runs (started_at desc);

-- ---------------------------------------------------------------------------------------------- notifications
-- per kind: wording of the email/SMS and the default channels ("*" = every kind without its own row)
create table if not exists core.notification_templates (
  kind           text primary key,
  name           text,
  email          boolean not null default true,
  sms            boolean not null default false,
  mandatory      boolean not null default false,  -- people cannot switch these channels off
  email_subject  text,
  email_body     text,
  sms_text       text,
  updated_at     timestamptz not null default now(),
  updated_by     uuid
);
insert into core.notification_templates (kind, name, email, sms, email_subject, email_body, sms_text)
values ('*', 'پیش‌فرض همهٔ اعلان‌ها', true, false, '{{title}}', E'{{name}} گرامی،\n\n{{body}}\n\n{{link}}', '{{app}}: {{title}}')
on conflict (kind) do nothing;

-- per person and kind ("*" = default of the person)
create table if not exists core.notification_prefs (
  user_id  uuid not null references iam.users(id) on delete cascade,
  kind     text not null,
  email    boolean not null,
  sms      boolean not null,
  primary key (user_id, kind)
);

create table if not exists core.notification_deliveries (
  notification_id  uuid not null references core.notifications(id) on delete cascade,
  channel          text not null,     -- email | sms
  status           text not null,     -- sent | failed | skipped
  target           text,
  attempts         int not null default 0,
  last_error       text,
  sent_at          timestamptz,
  updated_at       timestamptz not null default now(),
  primary key (notification_id, channel)
);
create index if not exists notification_deliveries_status_idx on core.notification_deliveries (status, updated_at desc);

-- ---------------------------------------------------------------------------------------------- operations
create table if not exists core.backups (
  id            uuid primary key,
  kind          text not null default 'scheduled',   -- scheduled | manual
  status        text not null default 'running',     -- running | ok | failed | deleted
  started_at    timestamptz not null default now(),
  finished_at   timestamptz,
  file_name     text,
  directory     text,
  size_bytes    bigint,
  blobs_copied  int,
  blobs_bytes   bigint,
  duration_ms   int,
  error         text,
  created_by    uuid,
  job_id        uuid
);
create index if not exists backups_started_idx on core.backups (started_at desc);

-- audit retention: rows before a checkpoint were archived and removed; the chain is verified from its hash
create table if not exists core.audit_checkpoints (
  seq           bigint primary key,
  hash          bytea not null,
  rows_removed  bigint not null,
  archive_file  text,
  created_at    timestamptz not null default now()
);

create table if not exists core.audit_verifications (
  id             bigserial primary key,
  at             timestamptz not null default now(),
  ok             boolean not null,
  checked        bigint not null,
  from_seq       bigint,
  broken_at_seq  bigint,
  message        text,
  trigger        text not null default 'scheduled',   -- scheduled | manual
  actor_id       uuid,
  duration_ms    int
);
create index if not exists audit_verifications_at_idx on core.audit_verifications (at desc);
