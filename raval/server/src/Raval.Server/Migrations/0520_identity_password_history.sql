-- 0520 identity: earlier passwords of local accounts, so a new password does not repeat one of them
-- (SecuritySettings.PasswordHistoryCount, PasswordHistory). The hash a change replaces is kept by a trigger, whoever
-- changes it: the person (change password), an administrator (reset), the command line (reset-admin) or a statement run
-- by hand. The 24 newest of an account are kept (the longest history the policy allows).
-- And when a person was last told that their password is about to expire (PasswordExpiryJob: one notice per password).

create table if not exists iam.password_history (
  id            bigserial primary key,
  user_id       uuid not null references iam.users(id) on delete cascade,
  password_hash text not null,
  set_at        timestamptz,                       -- when the replaced password was set (null: not recorded)
  replaced_at   timestamptz not null default now()
);
create index if not exists password_history_user_idx on iam.password_history (user_id, id desc);

create or replace function iam.users_password_history() returns trigger
language plpgsql as $$
begin
  insert into iam.password_history (user_id, password_hash, set_at) values (old.id, old.password_hash, old.password_changed_at);
  delete from iam.password_history h
   where h.user_id = old.id
     and h.id not in (select k.id from iam.password_history k where k.user_id = old.id order by k.id desc limit 24);
  return null;
end $$;

drop trigger if exists users_password_history_trg on iam.users;
create trigger users_password_history_trg after update of password_hash on iam.users
  for each row when (old.password_hash is not null and old.password_hash is distinct from new.password_hash)
  execute function iam.users_password_history();

alter table iam.users add column if not exists password_expiry_noticed_at timestamptz;
