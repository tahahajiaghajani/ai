-- Finding work (docs/spec/WORK.md §E, Modules/Search): the header search finds a record or a case by its number in
-- every form or process at once, typed as people type it (core.fa_normalize: Persian and Arabic digits and letters,
-- lower case). Idempotent.

-- a record by its number across forms (records_form_number_uq serves one form)
create index if not exists records_number_norm_idx on forms.records (core.fa_normalize(number))
  where number is not null and deleted_at is null;

-- a case by its number across processes (instances_number_uq serves one process)
create index if not exists instances_number_norm_idx on bpm.instances (core.fa_normalize(number))
  where number is not null;
