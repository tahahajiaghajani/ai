-- 0522 identity: break-glass access (Core/Auth/EmergencyAccess.cs, «دسترسی اضطراری»).
--
-- An emergency account is a local account kept for the day the directory, the address allow list or a network rule
-- shuts everyone else out: it signs in regardless of them, every sign-in alerts the security officers and auditors, and
-- its sessions are short (SecuritySettings.EmergencySessionMinutes). Its password is made by the server and sealed
-- (printed and kept in an envelope): emergency_sealed_at says when, emergency_used_at when it last signed in.

alter table iam.users add column if not exists emergency boolean not null default false;
alter table iam.users add column if not exists emergency_sealed_at timestamptz;
alter table iam.users add column if not exists emergency_sealed_by uuid references iam.users(id);
alter table iam.users add column if not exists emergency_used_at timestamptz;

-- the seal holds only the password it was made with: any other way of setting the password (the person, an
-- administrator, «raval reset-admin», a statement run by hand) breaks it; an account that is no longer an emergency
-- account keeps none of it
create or replace function iam.users_emergency_seal() returns trigger
language plpgsql as $$
begin
  if new.password_hash is distinct from old.password_hash and new.emergency_sealed_at is not distinct from old.emergency_sealed_at then
    new.emergency_sealed_at := null;
    new.emergency_sealed_by := null;
  end if;
  if not new.emergency then
    new.emergency_sealed_at := null;
    new.emergency_sealed_by := null;
    new.emergency_used_at := null;
  end if;
  return new;
end $$;

drop trigger if exists users_emergency_seal_trg on iam.users;
create trigger users_emergency_seal_trg before update on iam.users
  for each row execute function iam.users_emergency_seal();

-- a session carries whether its account is an emergency account (exempt from the network policy): a change written
-- outside the server reaches its session cache too (0504's trigger, with the flag)
drop trigger if exists users_notify_sessions_trg on iam.users;
create trigger users_notify_sessions_trg after update on iam.users
  for each row when (old.status is distinct from new.status or old.deleted_at is distinct from new.deleted_at
                     or old.is_system_admin is distinct from new.is_system_admin or old.username is distinct from new.username
                     or old.display_name is distinct from new.display_name or old.org_unit_id is distinct from new.org_unit_id
                     or old.must_change_password is distinct from new.must_change_password or old.emergency is distinct from new.emergency)
  execute function iam.users_notify_sessions();

-- What the command line's emergency verbs did («raval reset-admin», «raval reset-security»): written by the command in
-- its own process and announced by the server (security officers and auditors, the server log) when it next listens —
-- at once when it runs, else at its next start (SessionListener → BreakGlassAnnouncer), once whichever server claims it.
create table if not exists iam.break_glass_events (
  id            uuid primary key default gen_random_uuid(),
  at            timestamptz not null default now(),
  kind          text not null,             -- reset_admin | reset_security
  user_id       uuid references iam.users(id),
  username      text,
  machine       text,                      -- where the command ran, and as whom
  os_user       text,
  details       jsonb not null default '{}',
  announced_at  timestamptz
);
create index if not exists break_glass_events_unannounced on iam.break_glass_events (at) where announced_at is null;

-- the alert reaches its people by email and SMS too, whatever their own preferences (when delivery is configured)
insert into core.notification_templates (kind, name, email, sms, mandatory)
values ('security.emergency_access', 'دسترسی اضطراری و فرمان‌های اضطراری سرور', true, true, true)
on conflict (kind) do nothing;
