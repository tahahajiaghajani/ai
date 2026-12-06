-- Data alerts on saved reports (module "reports", docs/spec/MODULES.md §5): a measure of a report crossing a threshold, or
-- changing sharply against the previous period, checked as each recipient (their own row security and masks) and sent to
-- each of them at most once per cooldown.

create table if not exists rpt.alerts (
  id               uuid primary key,
  report_id        uuid not null references rpt.reports(id) on delete cascade,
  title            text,
  condition        jsonb not null,               -- { measure: "m0", op: gt|gte|lt|lte|rise|fall, value, on: total|any }
  recipients       jsonb not null,               -- [{ type: user|group|org_unit, id, name }]
  every_minutes    int not null default 60,      -- how often it is checked
  cooldown_minutes int not null default 1440,    -- the least time between two alerts to the same person
  enabled          boolean not null default true,
  next_check_at    timestamptz,
  last_checked_at  timestamptz,
  last_status      text,                         -- ok | fired | failed | skipped
  last_error       text,
  created_by       uuid references iam.users(id) on delete set null,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now()
);

create index if not exists alerts_report_idx on rpt.alerts (report_id);
create index if not exists alerts_due_idx on rpt.alerts (next_check_at) where enabled;

-- Per recipient: whether the alert holds for them at the last check, the value they saw and when they were last told.
create table if not exists rpt.alert_states (
  alert_id        uuid not null references rpt.alerts(id) on delete cascade,
  user_id         uuid not null references iam.users(id) on delete cascade,
  firing          boolean not null default false,
  last_value      double precision,
  last_checked_at timestamptz not null default now(),
  last_fired_at   timestamptz,
  primary key (alert_id, user_id)
);
