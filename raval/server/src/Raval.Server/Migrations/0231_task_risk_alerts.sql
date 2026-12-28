-- SLA-breach risk: the first time an open task was predicted to miss its due time (level «ریسک زیاد»), so its holder and
-- their manager (when they may read the case) are told once, by the analytics job analytics.sla-risk.alerts.
create table if not exists bpm.task_risk_alerts (
  task_id          uuid primary key references bpm.tasks(id) on delete cascade,
  risk             double precision,
  expected_finish  timestamptz,
  due_at           timestamptz,
  holder_id        uuid,
  manager_id       uuid,
  alerted_at       timestamptz not null default now()
);
