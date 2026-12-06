-- The backlog caps count an owner's queued jobs on jobs_fair_idx (lane, priority, owner key, run_at: Core/Jobs/Backlog.cs,
-- OwnerCount), so the index 0022 made for them is read by no query any more and only slows every write of core.jobs.
drop index if exists core.jobs_owner_queued_idx;
