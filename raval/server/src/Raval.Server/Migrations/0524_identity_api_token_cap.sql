-- 0524 identity: every API token expires within the cap, also one made before there was one.
--
-- While a token's lifetime could be left without a cap (ApiTokenMaxDays = 0), a token could be given a date years ahead;
-- 0521 gave a lifetime only to the tokens without a date, so those kept theirs. Each live token that would outlive the
-- cap in force — the identity section's apiTokenMaxDays from 1 to 365, anything else read as 365, as
-- IdentitySettings.MaxDaysInForce reads it — now expires that many days from now; its owner is told before it ends, as
-- of any token (ApiTokenExpiryJob). Tokens within the cap, and revoked ones, stay as they are; run again, it changes
-- nothing.

with cap as (
  select coalesce((
    select days
    from core.settings,
         lateral (select case when value->>'apiTokenMaxDays' ~ '^[0-9]{1,3}$' then (value->>'apiTokenMaxDays')::int end as days) d
    where key = 'identity' and days between 1 and 365), 365) as days
)
update iam.api_tokens t
set expires_at = now() + make_interval(days => cap.days)
from cap
where t.revoked_at is null and t.expires_at > now() + make_interval(days => cap.days);
