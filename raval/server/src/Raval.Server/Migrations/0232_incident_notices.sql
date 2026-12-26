-- The notice to a process's monitors when incidents are raised (IncidentNoticeJob): each incident is told once
-- (noticed_at; those raised before this version count as told), at most one notice per process every half hour.
alter table bpm.incidents add column if not exists noticed_at timestamptz default now();
alter table bpm.incidents alter column noticed_at drop default;
create index if not exists incidents_untold_idx on bpm.incidents (instance_id) where resolved_at is null and noticed_at is null;

create table if not exists bpm.incident_notices (
  process_id   uuid primary key references bpm.processes(id) on delete cascade,
  notified_at  timestamptz not null,
  incidents    integer not null default 0
);
