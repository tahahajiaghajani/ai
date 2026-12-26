-- Separation of duties (Modules/Identity/Sod.cs, docs/spec/ACCESS.md):
--  * a rule pairs two business roles or groups, or two permission levels held on one securable (left_type and
--    right_type 'level', securable_id the item: «مشارکت» and «تأیید» on the payments list);
--  * rules are edited in place (updated_at/updated_by; the audit event carries the changes);
--  * a known violation is accepted as a documented exception until a date (iam.sod_exceptions);
--  * iam.sod_findings is what the watch (job identity.sod_watch) last found, so that security officers hear of a
--    violation once, again when its exception ends, and see since when it stands.
alter table iam.sod_rules add column if not exists securable_id uuid references iam.securables(id) on delete cascade;
alter table iam.sod_rules add column if not exists updated_at timestamptz;
alter table iam.sod_rules add column if not exists updated_by uuid;
alter table iam.sod_rules drop constraint if exists sod_rules_types_chk;
alter table iam.sod_rules add constraint sod_rules_types_chk check (
  (left_type in ('role','group') and right_type in ('role','group') and securable_id is null)
  or (left_type = 'level' and right_type = 'level' and securable_id is not null));
create index if not exists sod_rules_securable_idx on iam.sod_rules (securable_id) where securable_id is not null;

-- a permission level a rule names goes with the rules that name it (roles and groups: their delete does the same)
create or replace function iam.sod_rules_level_deleted() returns trigger language plpgsql as $$
begin
  delete from iam.sod_rules where (left_type = 'level' and left_id = old.id) or (right_type = 'level' and right_id = old.id);
  return old;
end $$;
drop trigger if exists sod_rules_level_deleted on iam.permission_levels;
create trigger sod_rules_level_deleted after delete on iam.permission_levels
  for each row execute function iam.sod_rules_level_deleted();

create table if not exists iam.sod_exceptions (
  id          uuid primary key,
  rule_id     uuid not null references iam.sod_rules(id) on delete cascade,
  user_id     uuid not null references iam.users(id) on delete cascade,
  reason      text not null,
  expires_at  timestamptz not null,
  created_by  uuid,
  created_at  timestamptz not null default now(),
  revoked_at  timestamptz,
  revoked_by  uuid
);
create index if not exists sod_exceptions_rule_user_idx on iam.sod_exceptions (rule_id, user_id);

create table if not exists iam.sod_findings (
  rule_id      uuid not null references iam.sod_rules(id) on delete cascade,
  user_id      uuid not null references iam.users(id) on delete cascade,
  found_at     timestamptz not null default now(),
  notified_at  timestamptz,
  resolved_at  timestamptz,
  primary key (rule_id, user_id)
);
