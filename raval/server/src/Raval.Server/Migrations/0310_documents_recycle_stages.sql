-- Documents: the recycle bin's second stage and deleted libraries (SharePoint style). What a library's recycle bin
-- empties (purged_at) waits in its workspace's recycle bin for the workspace's administrators («مدیریت فضای کاری»)
-- until they restore it to the library's bin or delete it for good, or the retention period ends; a deleted library
-- waits there too, with who deleted it, until its purge job (purge_requested_at: queued or running, no restore any
-- more) removes its documents, folders, securables and the files nothing else uses.
alter table docs.libraries add column if not exists deleted_by uuid;
alter table docs.libraries add column if not exists purge_requested_at timestamptz;
alter table docs.documents add column if not exists purged_at timestamptz;
alter table docs.documents add column if not exists purged_by uuid;
alter table docs.folders add column if not exists purged_at timestamptz;
alter table docs.folders add column if not exists purged_by uuid;

create index if not exists libraries_deleted_idx on docs.libraries (workspace_id, deleted_at) where deleted_at is not null;
create index if not exists documents_purged_idx on docs.documents (library_id, purged_at) where purged_at is not null;
create index if not exists folders_purged_idx on docs.folders (library_id, purged_at) where purged_at is not null;
