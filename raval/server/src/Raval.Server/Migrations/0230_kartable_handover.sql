-- Kartable: who first opened a task since its holder last changed. A forward can be recalled («بازپس‌گیری») while
-- nobody it went to has opened (or claimed) the task; forwarding, delegating, reassigning, releasing and recalling clear it.
-- Initials («پاراف») and signatures («امضا») are rows of bpm.task_actions (action 'paraf' / 'sign', data: seal = SHA-256 of
-- the case data the person read, nodeId, step, method).
alter table bpm.tasks add column if not exists opened_at timestamptz;
alter table bpm.tasks add column if not exists opened_by uuid;
