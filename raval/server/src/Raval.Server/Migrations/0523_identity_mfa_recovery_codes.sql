-- 0523 identity: recovery codes for two-step sign-in (Core/Auth/RecoveryCodes.cs, «کدهای بازیابی»).
--
-- For the day the authenticator app is lost: one of ten one-time codes signs the person in, and they replace the app
-- and make new codes themselves, without the help desk. A code is shown once, when it is made, and only its SHA-256
-- (salted with the account's id) is kept; used_at says when it was used up, and from where.

create table if not exists iam.mfa_recovery_codes (
  id          uuid primary key default gen_random_uuid(),
  user_id     uuid not null references iam.users(id) on delete cascade,
  code_hash   text not null,
  created_at  timestamptz not null default now(),
  used_at     timestamptz,
  used_ip     text,
  unique (user_id, code_hash)
);

-- a new authenticator app waiting for its first code (POST /api/auth/mfa/replace/start), protected like mfa_secret
alter table iam.users add column if not exists mfa_pending_secret text;

-- switching two-step sign-in off, by the person or by a reset (the help desk, «raval reset-admin», a statement run by
-- hand), leaves no code and no waiting app behind: an enrolment that follows starts afresh
create or replace function iam.users_mfa_off() returns trigger
language plpgsql as $$
begin
  if old.mfa_enabled and not new.mfa_enabled then
    delete from iam.mfa_recovery_codes where user_id = new.id;
    new.mfa_pending_secret := null;
  end if;
  return new;
end $$;

drop trigger if exists users_mfa_off_trg on iam.users;
create trigger users_mfa_off_trg before update on iam.users
  for each row execute function iam.users_mfa_off();

-- the person hears of a recovery code used, a replaced app, or new codes by email too, whatever their own preferences
insert into core.notification_templates (kind, name, email, sms, mandatory)
values ('security.two_step', 'ورود دومرحله‌ای حساب من (کد بازیابی، برنامهٔ تازه)', true, false, true)
on conflict (kind) do nothing;
