-- Restore from a file (docs/spec/DEMO.md §2): a package written with another master key and restored without that key's
-- escrow brings an audit chain this server cannot check (its rows are keyed with the other key). Its events, checkpoints,
-- anchors and checks are kept here as they were (one JSON row each, with the key they were sealed with), and the chain
-- starts again, keyed with this server's key. Append-only like the chain itself (0507).
create table if not exists core.audit_log_foreign (
    id            bigserial primary key,
    kind          text not null default 'event' check (kind in ('event', 'checkpoint', 'anchor', 'verification')),
    source_key_id text,
    imported_at   timestamptz not null default now(),
    row           jsonb not null
);

create index if not exists audit_log_foreign_imported_idx on core.audit_log_foreign (imported_at, id);

drop trigger if exists audit_log_foreign_append_only on core.audit_log_foreign;
create trigger audit_log_foreign_append_only before update or delete or truncate on core.audit_log_foreign
    for each statement execute function core.audit_append_only();

comment on table core.audit_log_foreign is 'Audit rows of a restored package sealed with another master key (kept, not chained).';

-- the person who asked for a full export is told when it is ready (or why it failed)
insert into core.notification_templates (kind, name, email, sms, email_subject, email_body, sms_text)
values ('backup.export', 'خروجی کامل سامانه', true, false, '{{app}}: {{title}}',
        E'{{name}} گرامی،\n\n{{title}}\n{{body}}\n\n{{link}}', '{{app}}: {{title}}')
on conflict (kind) do nothing;
