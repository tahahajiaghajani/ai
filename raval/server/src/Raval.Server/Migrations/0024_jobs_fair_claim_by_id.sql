-- Jobs due at one moment are claimed in the order they were queued: the fair claim (Core/Jobs/FairClaim.cs) reads an
-- owner's oldest due jobs by run_at, then id (ids grow in the order they are made, Core/Data/Uuid7.cs). The jobs of
-- one transaction share their run_at (a bulk enqueue's now()), so the index carries the id too and the claim reads
-- them in that order from it, never sorting all the jobs of one moment. The backlog caps (Core/Jobs/Backlog.cs) read
-- its leading columns as before; the owner expression must stay exactly FairClaim.OwnerKey.
drop index if exists core.jobs_fair_idx;
create index if not exists jobs_fair_idx
  on core.jobs (lane, priority desc, (coalesce(owner_id, '00000000-0000-0000-0000-000000000000'::uuid)), run_at, id)
  where status = 'queued';
