-- Forms & lists (module forms, migrations 01xx): draft revisions for the designer, record titles and submit
-- time, lookups of records with unique permissions, one shared default view per form, and the expression indexes
-- created by the forms.index job for fields marked "indexed".

alter table forms.forms add column if not exists draft_rev int not null default 1;

alter table forms.records add column if not exists title text;
alter table forms.records add column if not exists submitted_at timestamptz;

create index if not exists records_form_status_idx on forms.records (form_id, status) where deleted_at is null;
create index if not exists records_unique_acl_idx on forms.records (form_id, securable_id) where securable_id is not null;
create index if not exists records_form_updated_idx on forms.records (form_id, updated_at desc) where deleted_at is null;
create index if not exists records_owner_recent_idx on forms.records (owner_id, updated_at desc) where deleted_at is null;

create index if not exists views_owner_idx on forms.views (form_id, owner_id);
create unique index if not exists views_shared_default_uq on forms.views (form_id) where is_default and owner_id is null;

create index if not exists record_comments_author_idx on forms.record_comments (author_id);

-- expression indexes of "indexed" fields: what the job created, so it can drop them when a field stops being indexed
create table if not exists forms.field_indexes (
  form_id     uuid not null references forms.forms(id) on delete cascade,
  field_key   text not null,
  index_name  text not null,
  expression  text not null,
  status      text not null default 'pending',   -- pending | ready | failed
  error       text,
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now(),
  primary key (form_id, field_key)
);
