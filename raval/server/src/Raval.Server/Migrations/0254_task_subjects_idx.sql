-- Whom the open steps are about (bpm.tasks.subjects, migration 0253) read from an index: whether an open step of a case is
-- about a person (StepSubject, ProcessEngine.AboutThem) is asked at every view, save and change of a case's record and of
-- the case, its permissions and its incidents, and it finds that person's own open steps — `subjects @> array[person]`, a
-- handful — instead of reading every open step of the bank. A step that is done is about no one any more: only open and
-- waiting ones are kept.

create index if not exists tasks_subjects_idx on bpm.tasks using gin (subjects) where status in ('open', 'waiting');
