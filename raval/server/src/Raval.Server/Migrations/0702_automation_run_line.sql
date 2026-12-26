-- A rule's hourly cap (AutomationSettings.MaxRunsPerRulePerHour) as a line (Modules/Automation/Services/RunQueue.cs):
-- a run over the cap no longer gets a job fixed to an hour; it waits without a job, and every dispatcher round lets the
-- rule's waiting runs through, oldest first, as far as the runs let through in the trailing hour leave room. So no hour
-- runs more than the cap, later events queue behind the waiting ones, and a raised cap counts at once.
-- Owner: Modules/Automation.

-- when the run was let through to run (its automation.run job queued); null while it waits in its rule's line
alter table auto.runs add column if not exists run_at timestamptz;
-- the order runs came in (the line's order): runs queued in one transaction share created_at, and their uuids are random
-- within a millisecond. Set for new rows only (no rewrite of the table: runs from before never wait in a line).
create sequence if not exists auto.runs_line_seq;
alter table auto.runs add column if not exists line_seq bigint;
alter table auto.runs alter column line_seq set default nextval('auto.runs_line_seq');

-- runs from before had their job when they were queued (a deferred one's job keeps its hour)
update auto.runs set run_at = created_at where run_at is null and status <> 'skipped';

comment on column auto.runs.run_at is 'when the run was let through to run (its job queued); null while it waits in its rule''s line (hourly cap)';
comment on column auto.runs.line_seq is 'the order runs came in: a rule''s waiting runs are let through in this order';

-- the cap counts the runs let through in the trailing hour; the line is a rule's waiting runs, oldest first
create index if not exists runs_cap_idx on auto.runs (rule_id, run_at) where status <> 'skipped';
create index if not exists runs_waiting_idx on auto.runs (rule_id, line_seq) where status = 'queued' and run_at is null;
