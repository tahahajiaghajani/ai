-- API tokens held to the sign-in policy: the networks a token may be used from (empty: wherever the security policy
-- allows), whether the session that made it checked a second factor (only then can it stand for two-step sign-in), the
-- notice before it expires, and the token that replaced it when it was rotated. Every token expires: one made while a
-- token could live without end gets the default lifetime from now (its owner is told before it ends).
alter table iam.api_tokens add column if not exists allowed_networks text[] not null default '{}';
alter table iam.api_tokens add column if not exists mfa_verified boolean not null default false;
alter table iam.api_tokens add column if not exists expiry_noticed_at timestamptz;
alter table iam.api_tokens add column if not exists replaced_by uuid;
update iam.api_tokens set expires_at = coalesce(revoked_at, now() + interval '90 days') where expires_at is null;
alter table iam.api_tokens alter column expires_at set not null;

-- a session's two-step sign-in checked in it (a code at sign-in, verification or enrolment), as opposed to none owed;
-- the session caches of other servers hear of it as of mfa_passed (0504)
alter table iam.sessions add column if not exists mfa_verified boolean not null default false;

drop trigger if exists sessions_notify_trg on iam.sessions;
create trigger sessions_notify_trg after update of revoked_at, mfa_passed, mfa_verified on iam.sessions
  for each row when (old.revoked_at is distinct from new.revoked_at or old.mfa_passed is distinct from new.mfa_passed
                     or old.mfa_verified is distinct from new.mfa_verified)
  execute function iam.sessions_notify();
