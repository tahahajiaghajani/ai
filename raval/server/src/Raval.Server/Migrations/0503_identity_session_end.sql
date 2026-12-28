-- 0503 identity: an account out of service (disabled or deleted) has no live session, whichever way it left service.
-- The user page ends the sessions itself, but the users import, the directory (sign-in, sync) and the command line
-- disable accounts too: their sessions stayed unrevoked, so they came back to life when the account was enabled again.
-- The sessions end in the transaction that takes the account out of service; a sign-in locks the account's row first
-- and creates its session only while the account is in service (SessionStore.Create), so a session either exists
-- before the change (and ends with it) or is refused.

create or replace function iam.users_end_sessions() returns trigger
language plpgsql as $$
begin
  update iam.sessions set revoked_at = now() where user_id = new.id and revoked_at is null;
  return null;
end $$;

drop trigger if exists users_end_sessions_trg on iam.users;
create trigger users_end_sessions_trg after update of status, deleted_at on iam.users
  for each row when (new.status <> 'active' or new.deleted_at is not null)
  execute function iam.users_end_sessions();

-- sessions of accounts already out of service (left it before this migration)
update iam.sessions s set revoked_at = now()
  from iam.users u
 where u.id = s.user_id and s.revoked_at is null and (u.status <> 'active' or u.deleted_at is not null);
