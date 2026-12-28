-- The dumps of the database written (BackupService.DumpEstimate): a nightly or manual backup's, a full export's,
-- `raval backup`'s and `raval export`'s — each one's bytes beside the data of the database's tables when it was taken
-- (their pages without indexes, as pg_table_size counts them). The room the next dump needs is the newest one scaled by
-- how much the tables have grown since, never less than it: a size taken in the first week of an installation whose
-- nightly backups were then switched off is not the size of a dump two years later. Only the newest few are kept.
create table if not exists core.dump_sizes (
  id           uuid primary key,
  measured_at  timestamptz not null default now(),
  source       text not null,
  dump_bytes   bigint not null,
  table_bytes  bigint not null
);
create index if not exists dump_sizes_measured_idx on core.dump_sizes (measured_at desc, id desc);
