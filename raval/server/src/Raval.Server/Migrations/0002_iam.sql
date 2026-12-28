-- Identity and access: users, groups (local, directory, dynamic, nested), org chart, business roles,
-- sessions, permission levels, securables (SharePoint-style inheritance) and role assignments (PWA-style allow/deny).

create table if not exists iam.org_units (
  id          uuid primary key,
  parent_id   uuid references iam.org_units(id) on delete restrict,
  name        text not null,
  code        text,
  kind        text not null default 'department',  -- organization | region | branch | department | team
  manager_id  uuid,
  path        uuid[] not null default '{}',         -- ancestors from the root, self included
  sort        int not null default 0,
  attributes  jsonb not null default '{}'::jsonb,
  created_at  timestamptz not null default now(),
  deleted_at  timestamptz
);
create unique index if not exists org_units_code_uq on iam.org_units (code) where code is not null and deleted_at is null;
create index if not exists org_units_parent_idx on iam.org_units (parent_id);
create index if not exists org_units_path_idx on iam.org_units using gin (path);

create table if not exists iam.users (
  id                  uuid primary key,
  username            citext not null,
  display_name        text not null,
  email               citext,
  mobile              text,
  national_code       text,
  employee_no         text,
  title               text,
  org_unit_id         uuid references iam.org_units(id),
  manager_id          uuid references iam.users(id),
  source              text not null default 'local',   -- local | ldap
  external_id         text,
  password_hash       text,
  password_changed_at timestamptz,
  must_change_password boolean not null default false,
  mfa_secret          text,                            -- encrypted (SecretProtector)
  mfa_enabled         boolean not null default false,
  status              text not null default 'active',  -- active | disabled
  failed_logins       int not null default 0,
  locked_until        timestamptz,
  last_login_at       timestamptz,
  is_system_admin     boolean not null default false,
  attributes          jsonb not null default '{}'::jsonb, -- ABAC attributes (branch_code, grade, ...)
  preferences         jsonb not null default '{}'::jsonb,
  created_at          timestamptz not null default now(),
  updated_at          timestamptz not null default now(),
  deleted_at          timestamptz
);
create unique index if not exists users_username_uq on iam.users (username) where deleted_at is null;
create index if not exists users_org_idx on iam.users (org_unit_id);
create index if not exists users_manager_idx on iam.users (manager_id);
create unique index if not exists users_external_uq on iam.users (source, external_id) where external_id is not null and deleted_at is null;
create index if not exists users_search_idx on iam.users using gin (core.fa_normalize(display_name || ' ' || username::text) gin_trgm_ops);

alter table iam.org_units drop constraint if exists org_units_manager_fk;
alter table iam.org_units add constraint org_units_manager_fk foreign key (manager_id) references iam.users(id) on delete set null;

create table if not exists iam.groups (
  id           uuid primary key,
  name         text not null,
  description  text,
  kind         text not null default 'local',   -- local | ldap | dynamic
  external_id  text,
  rule         jsonb,                           -- dynamic membership: condition over the user ({user.*})
  owner_id     uuid references iam.users(id),
  created_at   timestamptz not null default now(),
  deleted_at   timestamptz
);
create unique index if not exists groups_name_uq on iam.groups (name) where deleted_at is null;

create table if not exists iam.group_members (
  group_id    uuid not null references iam.groups(id) on delete cascade,
  user_id     uuid not null references iam.users(id) on delete cascade,
  added_at    timestamptz not null default now(),
  expires_at  timestamptz,
  primary key (group_id, user_id)
);
create index if not exists group_members_user_idx on iam.group_members (user_id);

-- nested groups (child's members are members of parent)
create table if not exists iam.group_groups (
  parent_id  uuid not null references iam.groups(id) on delete cascade,
  child_id   uuid not null references iam.groups(id) on delete cascade,
  primary key (parent_id, child_id),
  constraint group_groups_self_chk check (parent_id <> child_id)
);

-- business roles (job positions) held per unit: "branch manager of branch X"
create table if not exists iam.roles (
  id           uuid primary key,
  code         text not null,
  name         text not null,
  description  text,
  created_at   timestamptz not null default now()
);
create unique index if not exists roles_code_uq on iam.roles (code);

create table if not exists iam.user_roles (
  id           uuid primary key,
  user_id      uuid not null references iam.users(id) on delete cascade,
  role_id      uuid not null references iam.roles(id) on delete cascade,
  org_unit_id  uuid references iam.org_units(id) on delete cascade,   -- null: the role in every unit
  valid_to     timestamptz
);
create unique index if not exists user_roles_uq on iam.user_roles (user_id, role_id, coalesce(org_unit_id, '00000000-0000-0000-0000-000000000000'::uuid));
create index if not exists user_roles_role_idx on iam.user_roles (role_id, org_unit_id);

create table if not exists iam.sessions (
  id            text primary key,                 -- sha256 of the cookie token
  user_id       uuid not null references iam.users(id) on delete cascade,
  created_at    timestamptz not null default now(),
  last_seen_at  timestamptz not null default now(),
  expires_at    timestamptz not null,
  ip            text,
  user_agent    text,
  mfa_passed    boolean not null default false,
  impersonator_id uuid,
  revoked_at    timestamptz
);
create index if not exists sessions_user_idx on iam.sessions (user_id) where revoked_at is null;

create table if not exists iam.api_tokens (
  id            uuid primary key,
  user_id       uuid not null references iam.users(id) on delete cascade,
  name          text not null,
  token_hash    text not null unique,
  scopes        text[] not null default '{}',
  expires_at    timestamptz,
  last_used_at  timestamptz,
  created_at    timestamptz not null default now(),
  revoked_at    timestamptz
);

-- permission levels: named sets of permission bits (see Core/Access/Perm.cs)
create table if not exists iam.permission_levels (
  id           uuid primary key,
  code         text not null,
  name         text not null,
  description  text,
  permissions  bigint not null,
  is_builtin   boolean not null default false,
  scope        text not null default 'object',   -- object | global
  sort         int not null default 0,
  created_at   timestamptz not null default now()
);
create unique index if not exists permission_levels_code_uq on iam.permission_levels (code);

-- securables: everything permissions can be set on. acl_id = the securable whose role assignments apply
-- (itself when inheritance is broken, otherwise its parent's acl_id).
create table if not exists iam.securables (
  id            uuid primary key,
  type          text not null,       -- system | workspace | form | process | library | folder | document | record | instance | report | dashboard | dataset
  parent_id     uuid references iam.securables(id) on delete cascade,
  acl_id        uuid not null,
  inherits      boolean not null default true,
  workspace_id  uuid,
  owner_id      uuid,
  title         text,
  sensitivity   text not null default 'internal',  -- public | internal | confidential | secret
  created_at    timestamptz not null default now()
);
create index if not exists securables_parent_idx on iam.securables (parent_id);
create index if not exists securables_acl_idx on iam.securables (acl_id);

create table if not exists iam.role_assignments (
  id                   uuid primary key,
  securable_id         uuid not null references iam.securables(id) on delete cascade,
  principal_type       text not null,   -- user | group | org_unit | role | everyone
  principal_id         uuid,            -- null for everyone
  scope_unit_id        uuid,            -- role principals: only holders in this unit (null = any unit)
  include_descendants  boolean not null default false, -- org_unit principals: the unit's subtree too
  permission_level_id  uuid not null references iam.permission_levels(id),
  effect               text not null default 'allow',   -- allow | deny
  condition            jsonb,           -- ABAC condition over {user, env}
  row_filter           jsonb,           -- item-level filter over the item's fields and {user}
  valid_from           timestamptz,
  valid_to             timestamptz,
  granted_by           uuid,
  granted_at           timestamptz not null default now(),
  reason               text,
  constraint role_assignments_effect_chk check (effect in ('allow','deny')),
  constraint role_assignments_principal_chk check (principal_type in ('user','group','org_unit','role','everyone'))
);
create index if not exists role_assignments_securable_idx on iam.role_assignments (securable_id);
create index if not exists role_assignments_principal_idx on iam.role_assignments (principal_type, principal_id);

-- delegation (out of office): tasks and approvals of from_user also go to to_user
create table if not exists iam.delegations (
  id          uuid primary key,
  from_user   uuid not null references iam.users(id) on delete cascade,
  to_user     uuid not null references iam.users(id) on delete cascade,
  scope       jsonb not null default '{"all":true}'::jsonb,  -- {"all":true} | {"processes":[...]}
  valid_from  timestamptz not null,
  valid_to    timestamptz not null,
  reason      text,
  created_by  uuid,
  created_at  timestamptz not null default now(),
  revoked_at  timestamptz
);
create index if not exists delegations_from_idx on iam.delegations (from_user, valid_to);
create index if not exists delegations_to_idx on iam.delegations (to_user, valid_to);

create table if not exists iam.access_requests (
  id                   uuid primary key,
  securable_id         uuid not null references iam.securables(id) on delete cascade,
  requester_id         uuid not null references iam.users(id) on delete cascade,
  permission_level_id  uuid not null references iam.permission_levels(id),
  reason               text,
  status               text not null default 'pending',   -- pending | approved | rejected | cancelled
  decided_by           uuid,
  decided_at           timestamptz,
  decision_note        text,
  created_at           timestamptz not null default now()
);
create index if not exists access_requests_status_idx on iam.access_requests (status, created_at desc);

create table if not exists iam.access_reviews (
  id            uuid primary key,
  name          text not null,
  securable_id  uuid references iam.securables(id) on delete cascade,
  reviewer_id   uuid not null references iam.users(id),
  due_at        timestamptz,
  status        text not null default 'open',   -- open | completed | cancelled
  created_by    uuid,
  created_at    timestamptz not null default now(),
  completed_at  timestamptz
);
create table if not exists iam.access_review_items (
  id             uuid primary key,
  review_id      uuid not null references iam.access_reviews(id) on delete cascade,
  assignment_id  uuid,
  snapshot       jsonb not null,
  decision       text,          -- keep | remove
  decided_at     timestamptz,
  note           text
);
create index if not exists access_review_items_review_idx on iam.access_review_items (review_id);
