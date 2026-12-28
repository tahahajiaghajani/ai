-- Libraries deleted before 0310 get a full retention period from the upgrade. Until then deleting a library only set
-- deleted_at (a holder of «ویرایش» could do it) and nothing ever purged a deleted library's documents: it was hidden and
-- kept for good. Since 0310 a deleted library waits in its workspace's recycle bin, where its administrators see it for
-- the first time after the upgrade, and the daily docs.purge deletes it for good once deleted_at is older than the
-- retention period — the first run after the upgrade would do so at once with every library deleted that long before,
-- before anyone could restore it. Such a library starts its time in the bin now (its deletion stays in the audit log,
-- documents.library_deleted): deleted before 0310 was applied, by nobody it recorded (deleted_by came with 0310), and
-- not being purged. A second run changes nothing (their deleted_at is then later than 0310's application).
update docs.libraries set deleted_at = now()
where deleted_at is not null and deleted_by is null and purge_requested_at is null
  and deleted_at < coalesce((select applied_at from core.migrations where name = '0310_documents_recycle_stages.sql'), now());
