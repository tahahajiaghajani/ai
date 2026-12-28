-- Settings history (SettingsService): every save that changes a section records a version in the transaction of the
-- save — the section as saved (secrets never kept: null) and the field-by-field changes ([{field, before, after}], a
-- secret only {field, secret: true}). A section's first version (changes null) is the section as it was before its first
-- recorded change. The settings pages compare a version with the section as it is now and restore it (restored_from).
create table if not exists core.settings_history (
  id             uuid primary key,
  seq            bigint generated always as identity,
  key            text not null,
  value          jsonb not null,
  changes        jsonb,
  changed_at     timestamptz not null default now(),
  changed_by     uuid,
  restored_from  uuid
);
create index if not exists settings_history_key_idx on core.settings_history (key, seq desc);
