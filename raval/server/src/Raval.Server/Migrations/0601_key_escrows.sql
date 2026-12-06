-- Escrow copies of the master key (Modules/Admin/KeyEscrow.cs). raval.json's master key encrypts the secrets stored in
-- the database (two-step sign-in, directory, mail, SMS and AI passwords) and backups never hold it, so a backup
-- restored on other hardware reads them only with an escrow: the key encrypted with a passphrase the operator keeps
-- apart (`raval key export`, or the «کلید اصلی» tab of the Operations page). A row says that one was taken (the file
-- itself is never stored); the health check warns until the key in use has one.
--   key_id     MasterKeyEscrow.KeyId of the key (a SHA-256 based name, never the key)
--   source     web | cli
--   verified_* the last time the file was opened with its passphrase (the tab's test, `raval key verify`)
create table if not exists core.key_escrows (
  id               uuid primary key,
  key_id           text not null,
  source           text not null check (source in ('web', 'cli')),
  created_at       timestamptz not null default now(),
  created_by       uuid,
  created_by_name  text,
  machine          text,
  note             text,
  verified_at      timestamptz,
  verified_by_name text
);
create index if not exists key_escrows_key_idx on core.key_escrows (key_id, created_at desc);

-- the key a backup's stored secrets need (`raval restore` compares it with the server's own and with an escrow's)
alter table core.backups add column if not exists key_id text;

-- security officers are told when someone takes an escrow (in the app and, as this template allows, by email)
insert into core.notification_templates (kind, name, email, sms, email_subject, email_body, sms_text)
values ('system.key_exported', 'نسخهٔ امانی کلید اصلی', true, false, '{{app}}: {{title}}',
        E'{{name}} گرامی،\n\n{{title}}\n{{body}}\n\n{{link}}', '{{app}}: {{title}}')
on conflict (kind) do nothing;
