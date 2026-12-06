-- Prints of records (Modules/Forms/Print, docs/spec/MODULES.md §1): a form's print templates lay out the PDF the server
-- draws of a record (headings, text with {{placeholders}}, its fields, blocks repeated over a grid's rows, signature
-- boxes); every print is kept with the record — the file itself (core.blobs), the version of the record it shows, the
-- fields it shows (and which of those it masked) and the keyed hash of that version which its verification QR carries
-- (GET /api/verify/{token} checks it without revealing data).

-- ---------------------------------------------------------------------------- print templates
-- body: {"orientation": "portrait" | "landscape", "blocks": [{"type": "heading" | "text" | "fields" | "repeat" |
-- "divider" | "signatures", ...}]} (Print/PrintLayout.cs); at most one default per form (the record page's «چاپ»)
create table if not exists forms.print_templates (
  id          uuid primary key,
  form_id     uuid not null references forms.forms(id) on delete cascade,
  name        text not null,
  body        jsonb not null default '{}'::jsonb,
  is_default  boolean not null default false,
  created_by  uuid,
  created_at  timestamptz not null default now(),
  updated_by  uuid,
  updated_at  timestamptz not null default now(),
  deleted_at  timestamptz
);
create index if not exists print_templates_form_idx on forms.print_templates (form_id) where deleted_at is null;
create unique index if not exists print_templates_default_uq on forms.print_templates (form_id) where is_default and deleted_at is null;

-- ---------------------------------------------------------------------------- prints
-- content_hash: HMAC-SHA256 of the record version (form, record, version, form version, number, status, data) under a
-- key derived from security.masterKey (key_id names it), so it reveals nothing of the data and cannot be made without
-- the server; shown / masked: the fields whose values the file shows and those it showed masked — a download of the file
-- (PrintBlobAccess) needs the right to print the record, none of them hidden for the reader, and «دیدن داده‌های حساس»
-- when it shows a sensitive one unmasked
create table if not exists forms.record_prints (
  id              uuid primary key,
  record_id       uuid not null references forms.records(id) on delete cascade,
  form_id         uuid not null references forms.forms(id) on delete cascade,
  form_version    int not null,
  record_version  int not null,
  template_id     uuid references forms.print_templates(id) on delete set null,
  template_name   text,
  content_hash    bytea not null,
  key_id          text not null,
  blob_id         uuid not null references core.blobs(id),
  shown           text[] not null default '{}',
  masked          text[] not null default '{}',
  printed_by      uuid,
  printed_at      timestamptz not null default now()
);
create index if not exists record_prints_record_idx on forms.record_prints (record_id, printed_at desc);
create index if not exists record_prints_blob_idx on forms.record_prints (blob_id);
