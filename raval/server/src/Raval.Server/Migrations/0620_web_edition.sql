-- 0620 packaging: what the web edition (docs/spec/WEB.md: the server as a container on Vercel, its database at Supabase) keeps
-- in the database, because its processes are paused between requests, lose their disk and may be several at once. On a
-- server of one's own these tables stay empty: the server writes none of them, the triggers that note a change return at
-- once while core.web_state has no row 'edition' (only the web edition writes it, at its start), and the one that forgets
-- an account's wrong passwords finds none to delete.

create table if not exists core.web_state (
  key    text primary key,
  value  text,
  at     timestamptz not null default now()
);

-- the content of the files of core.blobs, in pieces of a megabyte (already compressed types mostly: stored as they are)
create table if not exists core.blob_chunks (
  sha256  text not null,
  n       integer not null,
  data    bytea not null,
  primary key (sha256, n)
);
alter table core.blob_chunks alter column data set storage external;

-- a request body too large for the host (4.5 MB) arrives in parts, kept until the request that uses them
create table if not exists core.upload_parts (
  upload_id   uuid not null,
  n           integer not null,
  user_id     uuid not null,
  data        bytea not null,
  created_at  timestamptz not null default now(),
  primary key (upload_id, n)
);
alter table core.upload_parts alter column data set storage external;
create index if not exists upload_parts_at_idx on core.upload_parts (created_at);

-- what the live hub pushes on a server of one's own: read by the browsers' next request (user_id null: everyone)
create table if not exists core.live_events (
  id          bigint generated always as identity primary key,
  user_id     uuid,
  type        text not null,
  data        jsonb,
  created_at  timestamptz not null default clock_timestamp()
);
create index if not exists live_events_user_idx on core.live_events (user_id, id);
create index if not exists live_events_at_idx on core.live_events (created_at);

-- changes of what the processes cache (settings, sessions, people, permissions, forms, AI providers): each process reads
-- the recent ones before it serves a request and forgets what they name (App/Web/WebCaches.cs). Written in the changing
-- transaction; `at` is the clock's time and not the transaction's, and the readers look back far enough for a long one.
create table if not exists core.change_events (
  id    bigint generated always as identity primary key,
  kind  text not null,
  at    timestamptz not null default clock_timestamp()
);
create index if not exists change_events_at_idx on core.change_events (at);

create or replace function core.note_change() returns trigger
language plpgsql as $$
begin
  if exists (select 1 from core.web_state where key = 'edition') then
    insert into core.change_events (kind) values (tg_argv[0]);
  end if;
  return null;
end $$;

drop trigger if exists note_settings_trg on core.settings;
create trigger note_settings_trg after insert or update or delete on core.settings
  for each statement execute function core.note_change('settings');

drop trigger if exists note_sessions_trg on iam.sessions;
create trigger note_sessions_trg after update of revoked_at, mfa_passed on iam.sessions
  for each statement execute function core.note_change('sessions');

drop trigger if exists note_users_trg on iam.users;
create trigger note_users_trg after update of status, deleted_at, is_system_admin, username, display_name, title, employee_no,
    manager_id, org_unit_id, attributes, must_change_password, emergency on iam.users
  for each statement execute function core.note_change('people');

drop trigger if exists note_assignments_trg on iam.role_assignments;
create trigger note_assignments_trg after insert or update or delete on iam.role_assignments
  for each statement execute function core.note_change('acl');
drop trigger if exists note_levels_trg on iam.permission_levels;
create trigger note_levels_trg after update or delete on iam.permission_levels
  for each statement execute function core.note_change('acl');
drop trigger if exists note_securables_trg on iam.securables;
create trigger note_securables_trg after update or delete on iam.securables
  for each statement execute function core.note_change('securables');

drop trigger if exists note_groups_trg on iam.groups;
create trigger note_groups_trg after insert or update or delete on iam.groups
  for each statement execute function core.note_change('principals');
drop trigger if exists note_group_members_trg on iam.group_members;
create trigger note_group_members_trg after insert or update or delete on iam.group_members
  for each statement execute function core.note_change('principals');
drop trigger if exists note_group_groups_trg on iam.group_groups;
create trigger note_group_groups_trg after insert or update or delete on iam.group_groups
  for each statement execute function core.note_change('principals');
drop trigger if exists note_user_roles_trg on iam.user_roles;
create trigger note_user_roles_trg after insert or update or delete on iam.user_roles
  for each statement execute function core.note_change('principals');
drop trigger if exists note_org_units_trg on iam.org_units;
create trigger note_org_units_trg after insert or update or delete on iam.org_units
  for each statement execute function core.note_change('principals');

drop trigger if exists note_forms_trg on forms.forms;
create trigger note_forms_trg after insert or delete or update of key, title, status, current_version, settings, workspace_id,
    securable_id, deleted_at on forms.forms
  for each statement execute function core.note_change('forms');

drop trigger if exists note_ai_providers_trg on ai.providers;
create trigger note_ai_providers_trg after insert or update or delete on ai.providers
  for each statement execute function core.note_change('ai');

-- tries at a name until a moment, by the name (one that exists or not; '': all names together) and the network they came from (an
-- IPv4 address or an IPv6 /64; 0.0.0.0/0: wrong passwords from all networks together; ::/0: those for an emergency account from
-- where the network policy lets nobody in, which lock nothing). The sign-in page of the web edition is open to the Internet:
-- locked as on a server of one's own, by the account alone, anybody who knows a name could keep its owner out
-- (Core/Auth/SignInLock.cs).
create table if not exists iam.sign_in_failures (
  username      text not null,
  network       cidr not null,
  failures      integer not null default 1,
  counts_until  timestamptz not null,
  locked_until  timestamptz,
  primary key (username, network)
);

-- whatever lifts the lock of an account (an administrator's unlock or reset, iam.reset_admin) lifts these; not its owner's sign-in,
-- which sets the time of the last one too: the stranger who guesses would see by the end of their lock that the name exists and
-- that its owner has come, and could go on guessing
create or replace function iam.forget_sign_in_failures() returns trigger
language plpgsql as $$
begin
  delete from iam.sign_in_failures where username = left(lower(new.username::text), 64);
  return null;
end $$;
drop trigger if exists forget_sign_in_failures_trg on iam.users;
create trigger forget_sign_in_failures_trg after update of locked_until on iam.users
  for each row when (new.locked_until is null and new.last_login_at is not distinct from old.last_login_at)
  execute function iam.forget_sign_in_failures();

-- The web edition has no command line: what «raval reset-admin» and «raval reset-security» do on a server of one's own, for
-- administrators shut out of it, the owner of the database does in Supabase's SQL editor with «select iam.reset_admin('name')»
-- and «select iam.reset_security()» (docs/SETUP_WEB_FA.md). Each is audited, and announced to the security officers and
-- auditors by the next pass over the queue, as the commands are (iam.break_glass_events).
create or replace function iam.reset_admin(p_username text) returns text
language plpgsql set search_path = pg_catalog, public, extensions as $$
declare
  who       record;
  password  text := translate(encode(gen_random_bytes(15), 'base64'), '+/', 'kN');
  salt      bytea := gen_random_bytes(16);
begin
  select id, username::text as username, source into who from iam.users
  where lower(username::text) = lower(btrim(p_username)) and deleted_at is null for update;
  if not found then
    raise exception 'کاربری با نام «%» پیدا نشد', p_username using errcode = 'no_data_found';
  end if;
  if who.source <> 'local' then
    raise exception 'گذرواژهٔ «%» در دامنه است و اینجا بازنشانی نمی‌شود', who.username using errcode = 'invalid_parameter_value';
  end if;
  -- PBKDF2's first block after one round: a temporary password of 120 random bits needs no more, and the next sign-in
  -- replaces it (PasswordHasher.Verify reads the number of rounds from what is stored)
  update iam.users set
    password_hash = 'pbkdf2$sha512$1$' || encode(salt, 'base64') || '$' ||
      encode(substring(hmac(salt || '\x00000001'::bytea, convert_to(password, 'UTF8'), 'sha512') from 1 for 32), 'base64'),
    must_change_password = true, failed_logins = 0, locked_until = null, status = 'active', mfa_enabled = false, mfa_secret = null,
    updated_at = now()
  where id = who.id;
  update iam.sessions set revoked_at = now() where user_id = who.id and revoked_at is null;
  insert into core.audit_log (actor_name, action, object_type, object_id, details)
  values ('iam.reset_admin()', 'auth.password_reset_cli', 'user', who.id::text, jsonb_build_object('username', who.username, 'dbUser', session_user));
  insert into iam.break_glass_events (kind, user_id, username, os_user) values ('reset_admin_sql', who.id, who.username, session_user);
  return password;
end $$;

create or replace function iam.reset_security() returns text
language plpgsql set search_path = pg_catalog as $$
declare
  was jsonb;
begin
  select value into was from core.settings where key = 'security' for update;
  update core.settings set value = '{}', updated_at = now(), updated_by = null where key = 'security';
  insert into core.audit_log (actor_name, action, object_type, object_id, details)
  values ('iam.reset_security()', 'settings.reset_cli', 'settings', 'security', jsonb_build_object('before', was, 'dbUser', session_user));
  insert into iam.break_glass_events (kind, os_user) values ('reset_security_sql', session_user);
  return 'سیاست امنیتی به پیش‌فرض برگشت و تا چند ثانیهٔ دیگر به کار می‌رود.';
end $$;

revoke all on function iam.reset_admin(text) from public;
revoke all on function iam.reset_security() from public;
