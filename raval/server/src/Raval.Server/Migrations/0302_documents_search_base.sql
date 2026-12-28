-- Documents: the search vector without the summary. A document's summary is of one version (summary_version_id) and
-- the list's text search reads it only for people who read that version, as the document page shows it only to
-- them; everyone else matches search_base (name, title, tags and metadata values). Taking the summary's words out
-- of docs.documents.search instead (ts_delete) also took them out of the title, tags and metadata that share them.

alter table docs.documents add column if not exists search_base tsvector;

-- search vector of a document: search_base (name with separators split, title, tags, metadata values, and the joined
-- forms of the name's and title's ZWNJ words), then the summary's words
create or replace function docs.documents_search_trg() returns trigger
language plpgsql as $$
begin
  new.search_base := core.fa_tsv(docs.index_text(
       regexp_replace(coalesce(new.name, ''), '[_.\-]+', ' ', 'g') || ' ' || coalesce(new.title, '') || ' ' ||
       array_to_string(new.tags, ' ') || ' ' ||
       coalesce((select string_agg(e.value, ' ') from jsonb_each_text(new.metadata) e), '')))
    || core.fa_tsv(docs.index_text(docs.joined_words(coalesce(new.name, '') || ' ' || coalesce(new.title, ''))));
  new.search := new.search_base || core.fa_tsv(docs.index_text(coalesce(new.summary, '')));
  return new;
end $$;

-- documents saved before this file: the trigger (before update of summary) fills both vectors
update docs.documents set summary = summary where search_base is null;
