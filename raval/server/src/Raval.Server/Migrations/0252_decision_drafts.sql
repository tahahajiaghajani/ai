-- Decision tables are drafted, then published (proc-dmn-governance).
-- * Saving a table keeps the edit as its draft (draft, with who saved it, when, and the note); bpm.decisions.version and
--   definition name the latest published version, the one a process version is pinned to when it is published
--   (bpm.process_decisions, 0251). An edit therefore reaches no process until the table is published, and then only the
--   process versions published after that.
-- * Publishing makes the draft the table's next version, immutable in bpm.decision_versions: saved_by/saved_at are who
--   published it and when, drafted_by who saved the draft.
-- Tables saved before have no draft: their current version stays published as it is.

alter table bpm.decisions add column if not exists draft jsonb;
alter table bpm.decisions add column if not exists draft_saved_by uuid;
alter table bpm.decisions add column if not exists draft_saved_at timestamptz;
alter table bpm.decisions add column if not exists draft_note text;

alter table bpm.decision_versions add column if not exists drafted_by uuid;
