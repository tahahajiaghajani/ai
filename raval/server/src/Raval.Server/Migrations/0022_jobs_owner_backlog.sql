-- The backlog caps of work people ask for (Core/Jobs/Backlog.cs): before an upload, an AI request or an automation run
-- is queued, the owner's queued jobs in its lane are counted up to the cap through this index, whatever the lane's
-- backlog of other people's work.
create index if not exists jobs_owner_queued_idx on core.jobs (lane, owner_id) where status = 'queued' and owner_id is not null;
