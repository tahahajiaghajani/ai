-- 0504 identity: the server caches session validations (SessionStore, 20 s) and forgets them when it changes a session
-- or an account itself. Changes written by anything else (the command line's reset-admin, another server on the same
-- database, a statement run by hand) are announced on channel raval_sessions, which the server listens to
-- (SessionListener): 's:<session id>' when a session is revoked or passes two-step sign-in, 'u:<user id>' when the
-- account changes in what a session carries or checks. Notifications are sent at commit, never for a rollback.

create or replace function iam.sessions_notify() returns trigger
language plpgsql as $$
begin
  perform pg_notify('raval_sessions', 's:' || new.id);
  return null;
end $$;

drop trigger if exists sessions_notify_trg on iam.sessions;
create trigger sessions_notify_trg after update of revoked_at, mfa_passed on iam.sessions
  for each row when (old.revoked_at is distinct from new.revoked_at or old.mfa_passed is distinct from new.mfa_passed)
  execute function iam.sessions_notify();

create or replace function iam.users_notify_sessions() returns trigger
language plpgsql as $$
begin
  perform pg_notify('raval_sessions', 'u:' || new.id);
  return null;
end $$;

drop trigger if exists users_notify_sessions_trg on iam.users;
create trigger users_notify_sessions_trg after update on iam.users
  for each row when (old.status is distinct from new.status or old.deleted_at is distinct from new.deleted_at
                     or old.is_system_admin is distinct from new.is_system_admin or old.username is distinct from new.username
                     or old.display_name is distinct from new.display_name or old.org_unit_id is distinct from new.org_unit_id
                     or old.must_change_password is distinct from new.must_change_password)
  execute function iam.users_notify_sessions();
