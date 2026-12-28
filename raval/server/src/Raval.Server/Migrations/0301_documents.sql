-- Documents & RAG (module "documents", docs schema): folder paths, recycle bin, effective permission scope of a
-- document, versions with content approval and per-version indexing state, chunk metadata, search helpers and
-- the registry of per-model vector indexes (created at run time, see VectorIndexes.cs).

-- ---------------------------------------------------------------------------------------------- folders
alter table docs.folders add column if not exists path uuid[] not null default '{}';     -- ancestors from the root, self included
alter table docs.folders add column if not exists updated_at timestamptz not null default now();
alter table docs.folders add column if not exists deleted_by uuid;
alter table docs.folders add column if not exists delete_batch uuid;                       -- one recycle-bin entry per delete
create index if not exists folders_path_idx on docs.folders using gin (path);
create unique index if not exists folders_name_uq on docs.folders
  (library_id, coalesce(parent_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name)) where deleted_at is null;

-- ---------------------------------------------------------------------------------------------- documents
-- published_version_id: what readers see while a newer draft or pending version exists
-- scope_securable_id: the document's own securable or its nearest folder's (null = the library's)
alter table docs.documents add column if not exists published_version_id uuid;
alter table docs.documents add column if not exists scope_securable_id uuid;
alter table docs.documents add column if not exists extension text;
alter table docs.documents add column if not exists summary_version_id uuid;
alter table docs.documents add column if not exists summary_at timestamptz;
alter table docs.documents add column if not exists deleted_by uuid;
alter table docs.documents add column if not exists delete_batch uuid;
create unique index if not exists documents_name_uq on docs.documents
  (library_id, coalesce(folder_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name)) where deleted_at is null;
create index if not exists documents_folder_idx on docs.documents (folder_id) where deleted_at is null;
create index if not exists documents_tags_idx on docs.documents using gin (tags);
create index if not exists documents_scope_idx on docs.documents (scope_securable_id) where scope_securable_id is not null;
create index if not exists documents_status_idx on docs.documents (library_id, status) where deleted_at is null;
create index if not exists documents_deleted_idx on docs.documents (library_id, deleted_at) where deleted_at is not null;
create index if not exists documents_updated_idx on docs.documents (library_id, updated_at desc) where deleted_at is null;

-- ---------------------------------------------------------------------------------------------- versions
alter table docs.document_versions add column if not exists file_name text;
alter table docs.document_versions add column if not exists content_type text;
alter table docs.document_versions add column if not exists status text not null default 'published';  -- draft | pending_approval | published | rejected
alter table docs.document_versions add column if not exists approved_by uuid;
alter table docs.document_versions add column if not exists approved_at timestamptz;
alter table docs.document_versions add column if not exists approval_comment text;
alter table docs.document_versions add column if not exists restored_from uuid;
alter table docs.document_versions add column if not exists index_status text not null default 'pending'; -- pending | indexing | indexed | failed | skipped
alter table docs.document_versions add column if not exists index_error text;
alter table docs.document_versions add column if not exists indexed_at timestamptz;
alter table docs.document_versions add column if not exists pages int;
alter table docs.document_versions add column if not exists chars int;
create unique index if not exists document_versions_label_uq on docs.document_versions (document_id, major, minor);
create index if not exists document_versions_blob_idx on docs.document_versions (blob_id);

-- ---------------------------------------------------------------------------------------------- chunks
alter table docs.chunks add column if not exists page_end int;
alter table docs.chunks add column if not exists kind text not null default 'text';   -- text | table
create index if not exists chunks_version_idx on docs.chunks (version_id, ord);
create index if not exists chunks_unembedded_idx on docs.chunks (version_id) where embedding is null;
create index if not exists chunks_embed_model_idx on docs.chunks (embed_model) where embed_model is not null;

-- text used for search only (display keeps the original): core.fa_normalize plus hamza marks and invisible
-- direction/joiner characters removed, so «مادهٔ» finds «ماده». Mirrors DocText.IndexNormalize.
create or replace function docs.index_text(t text) returns text
language sql immutable parallel safe as $$
  select translate(core.fa_normalize(t), chr(1620) || chr(1621) || chr(8205) || chr(8206) || chr(8207) || chr(8234) || chr(8235) || chr(8236) || chr(8237) || chr(8238), '')
$$;

-- words written with a zero-width non-joiner also match when typed without it («ضمانت‌نامه» ← «ضمانتنامه»)
create or replace function docs.joined_words(t text) returns text
language sql immutable parallel safe as $$
  select coalesce(string_agg(replace(m[1], chr(8204), ''), ' '), '')
  from regexp_matches(coalesce(t, ''), '([^[:space:]]*' || chr(8204) || '[^[:space:]]*)', 'g') as m
$$;

-- full-text vector of a chunk: section path (weight A), content, and the joined forms of its ZWNJ words
create or replace function docs.chunk_tsv(heading text, content text) returns tsvector
language sql immutable parallel safe as $$
  select setweight(core.fa_tsv(docs.index_text(coalesce(heading, ''))), 'A')
      || core.fa_tsv(docs.index_text(content))
      || core.fa_tsv(docs.index_text(docs.joined_words(content)))
$$;

-- trigram leg of the hybrid search works on normalised text; the raw-content trigram index of 0003 is unused
create index if not exists chunks_trgm_norm_idx on docs.chunks using gin (docs.index_text(content) gin_trgm_ops);
drop index if exists docs.chunks_trgm_idx;

-- vector indexes per embedding model (name, model, dimension), created at run time
create table if not exists docs.vector_indexes (
  name        text primary key,
  model       text not null,
  dims        int not null,
  created_at  timestamptz not null default now()
);

-- ---------------------------------------------------------------------------------------------- conversations
alter table docs.conversations add column if not exists deleted_at timestamptz;
alter table docs.messages add column if not exists mode text;             -- ai | search | not_found | error
alter table docs.messages add column if not exists passages jsonb;        -- retrieved chunks and scores (AI audit)
alter table docs.messages add column if not exists feedback_note text;
alter table docs.messages add column if not exists feedback_at timestamptz;

-- ---------------------------------------------------------------------------------------------- helpers
-- nearest securable of a folder: its own, or the closest ancestor folder's; null = the library's
create or replace function docs.folder_scope(fid uuid) returns uuid
language sql stable parallel safe as $$
  select f2.securable_id
  from docs.folders f join docs.folders f2 on f2.id = any(f.path)
  where f.id = fid and f2.securable_id is not null
  order by array_length(f2.path, 1) desc
  limit 1
$$;

-- search vector of a document: name (separators split), title, tags, metadata values and summary
create or replace function docs.documents_search_trg() returns trigger
language plpgsql as $$
begin
  new.search := core.fa_tsv(docs.index_text(
       regexp_replace(coalesce(new.name, ''), '[_.\-]+', ' ', 'g') || ' ' || coalesce(new.title, '') || ' ' ||
       array_to_string(new.tags, ' ') || ' ' ||
       coalesce((select string_agg(e.value, ' ') from jsonb_each_text(new.metadata) e), '') || ' ' ||
       coalesce(new.summary, '')))
    || core.fa_tsv(docs.index_text(docs.joined_words(coalesce(new.name, '') || ' ' || coalesce(new.title, ''))));
  return new;
end $$;

drop trigger if exists documents_search on docs.documents;
create trigger documents_search before insert or update of name, title, tags, metadata, summary on docs.documents
  for each row execute function docs.documents_search_trg();
