-- Minutes («صورتجلسه») of a committee step: written when a multi-instance vote with a committee rule decides
-- (EngineRun.Committee), kept with the case and printed from the case page. A record, not a view: the members' names,
-- the votes, their comments and the rule are copied as they were when the committee decided.
create table if not exists bpm.committee_minutes (
  id           uuid primary key,
  instance_id  uuid not null references bpm.instances(id) on delete cascade,
  node_id      text not null,
  token_id     uuid,
  title        text not null,
  approved     boolean not null,
  outcome      text not null,
  reason       text not null,
  rules        jsonb not null default '{}'::jsonb,   -- {members, quorum, chair, chairName, chairMustApprove, vetoOutcome, approveOutcome, rejectOutcome}
  votes        jsonb not null default '[]'::jsonb,   -- [{index, member, memberName, chair, outcome, outcomeLabel, comment, at, byName, onBehalfOfName}]
  started_at   timestamptz,
  decided_at   timestamptz not null,
  created_at   timestamptz not null default now()
);
create index if not exists committee_minutes_instance_idx on bpm.committee_minutes (instance_id, decided_at);
