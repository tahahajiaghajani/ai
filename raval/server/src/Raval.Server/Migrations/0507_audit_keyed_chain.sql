-- The audit chain against whoever can write to the database (the application's own account, a DBA, a restored copy).
--  * Hash version 3 is an HMAC under a key derived from the server's master key (raval.json, never in the database).
--    Events sealed before keep their format; the signed switch point (audit_anchors, kind 'switch') pins them: the hash
--    of the last of them and the retention checkpoint the chain then started from. AuditSealer writes it at the first
--    start with the key.
--  * Retention checkpoints are signed (key_id, signature); chain heads given out (downloads, the nightly head, `raval
--    audit-head`) are recorded as signed anchors (kind 'head') and kept as files outside the database.
--  * core.audit_log is append-only for every account that does not first disable its triggers (which only the table's
--    owner can): an event's content never changes, it is sealed once (seq, prev_hash, hash and hash_version set where
--    seq was null), and it is deleted only when a retention checkpoint covers it. Checkpoints and anchors are never
--    changed or deleted, and neither table is truncated.

alter table core.audit_checkpoints add column if not exists key_id text;
alter table core.audit_checkpoints add column if not exists signature bytea;

create table if not exists core.audit_anchors (
  id               uuid primary key,
  kind             text not null check (kind in ('switch', 'head')),
  seq              bigint not null,
  hash             bytea,
  switch_seq       bigint,          -- head: the switch point it was signed for
  checkpoint_seq   bigint,          -- switch: the checkpoint the chain started from then
  checkpoint_hash  bytea,
  at               timestamptz not null,
  key_id           text not null,
  signature        bytea not null,
  created_by       uuid,
  created_by_name  text,
  file             text
);
create unique index if not exists audit_anchors_one_switch on core.audit_anchors (kind) where kind = 'switch';
create index if not exists audit_anchors_kind_seq_idx on core.audit_anchors (kind, seq desc);

create or replace function core.audit_log_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then
    -- retention only: AuditChainService.Prune inserts the checkpoint first, in the same transaction
    if old.seq is not null and old.seq <= coalesce((select max(seq) from core.audit_checkpoints), 0) then
      return old;
    end if;
    raise exception 'رویدادنگار فقط افزودنی است: رویداد % حذف نمی‌شود.', old.id using errcode = '42501';
  end if;
  -- sealing: an event gets its place in the chain once, and nothing else of it changes
  if old.seq is null and new.seq is not null and new.hash is not null
     and (to_jsonb(new) - array['seq', 'prev_hash', 'hash', 'hash_version']) = (to_jsonb(old) - array['seq', 'prev_hash', 'hash', 'hash_version']) then
    return new;
  end if;
  raise exception 'رویدادنگار فقط افزودنی است: رویداد % تغییر نمی‌کند.', old.id using errcode = '42501';
end $$;

drop trigger if exists audit_log_guard on core.audit_log;
create trigger audit_log_guard before update or delete on core.audit_log
  for each row execute function core.audit_log_guard();

create or replace function core.audit_append_only() returns trigger language plpgsql as $$
begin
  raise exception 'جدول % فقط افزودنی است.', tg_table_name using errcode = '42501';
end $$;

drop trigger if exists audit_log_no_truncate on core.audit_log;
create trigger audit_log_no_truncate before truncate on core.audit_log
  for each statement execute function core.audit_append_only();
drop trigger if exists audit_checkpoints_append_only on core.audit_checkpoints;
create trigger audit_checkpoints_append_only before update or delete or truncate on core.audit_checkpoints
  for each statement execute function core.audit_append_only();
drop trigger if exists audit_anchors_append_only on core.audit_anchors;
create trigger audit_anchors_append_only before update or delete or truncate on core.audit_anchors
  for each statement execute function core.audit_append_only();
