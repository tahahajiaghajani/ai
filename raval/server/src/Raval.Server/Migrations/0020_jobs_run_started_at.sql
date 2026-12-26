-- When the current run of a job started (started_at is its first run, kept across retries and steps): the time
-- limits (Core/Jobs/JobLimits.cs) are measured from it, and the health page finds runs that went past theirs.
alter table core.jobs add column if not exists run_started_at timestamptz;
