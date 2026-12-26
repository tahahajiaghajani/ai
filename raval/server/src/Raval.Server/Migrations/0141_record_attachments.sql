-- Files attached to a record without a file field — the record page's «پیوست‌ها» (dropped, chosen or pasted
-- screenshots) — and to its comments (docs/spec/WORK.md §D, Modules/Forms/Services/RecordStore.Attachments.cs). The file is
-- a core.blobs row its attacher uploaded through /api/files (type, size and antivirus checks), checked again when it is
-- attached (BlobStore.Attachable). A removed one keeps its row (removed_at, removed_by) for the audit and the record's
-- history and is no longer served; a comment's files go with the comment.
create table if not exists forms.record_attachments (
  id          uuid primary key,
  record_id   uuid not null references forms.records(id) on delete cascade,
  comment_id  uuid references forms.record_comments(id) on delete cascade,
  blob_id     uuid not null references core.blobs(id),
  added_by    uuid,
  added_at    timestamptz not null default now(),
  removed_by  uuid,
  removed_at  timestamptz
);
create index if not exists record_attachments_record_idx on forms.record_attachments (record_id, added_at) where removed_at is null;
create index if not exists record_attachments_comment_idx on forms.record_attachments (comment_id) where comment_id is not null;
create index if not exists record_attachments_blob_idx on forms.record_attachments (blob_id);
-- a file is attached to a record (or one of its comments) once
create unique index if not exists record_attachments_live_uq on forms.record_attachments (record_id, blob_id) where removed_at is null;
