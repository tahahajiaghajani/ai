-- The queue's fair claim (Core/Jobs/FairClaim.cs): inside a lane and priority, the owners with due jobs are found
-- by a skip scan of this index (one probe per owner) and each owner's oldest due jobs are read from it, so a claim
-- costs the same with ten queued jobs or a hundred thousand. Jobs without an owner (the system's) share the nil
-- uuid's turn; the expression must stay exactly FairClaim.OwnerKey for the planner to use the index.
create index if not exists jobs_fair_idx
  on core.jobs (lane, priority desc, (coalesce(owner_id, '00000000-0000-0000-0000-000000000000'::uuid)), run_at)
  where status = 'queued';
