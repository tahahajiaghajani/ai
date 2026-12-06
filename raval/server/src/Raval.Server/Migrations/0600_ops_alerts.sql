-- Health alerts (Modules/Admin/HealthAlerts.cs): one row per watched condition, which every server's alert loop
-- updates every minute under a row lock, so a problem is told once whichever server sees it first.
--   key        rule and subject, e.g. 'queue:ingest' (the cluster's) or 'disk:data@SRV-APP1' (one machine's)
--   severity   what the last evaluation found: ok | warning | critical
--   since      when the current state (ok, or a problem of any severity) began
--   notified_* the last notice sent: its time and the severity it told ('ok' = the resolution)
create table if not exists core.health_alerts (
  key               text primary key,
  rule              text not null,
  severity          text not null default 'ok',
  title             text not null,
  message           text not null default '',
  since             timestamptz not null default now(),
  checked_at        timestamptz not null default now(),
  checked_by        text,
  notified_at       timestamptz,
  notified_severity text,
  notices           int not null default 0
);
create index if not exists health_alerts_open_idx on core.health_alerts (severity) where severity <> 'ok';

-- the alerts' email/SMS wording and channels on the notifications page («هشدارهای سلامت سامانه»)
insert into core.notification_templates (kind, name, email, sms, email_subject, email_body, sms_text)
values ('system.alert', 'هشدارهای سلامت سامانه', true, false, '{{app}}: {{title}}',
        E'{{name}} گرامی،\n\n{{title}}\n{{body}}\n\n{{link}}', '{{app}}: {{title}}')
on conflict (kind) do nothing;
