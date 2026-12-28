-- Decision tables (DMN) under governance.
-- * A process version decides with the table versions it was published with (bpm.process_decisions, written when the
--   version is published): editing a table reaches only versions published after the edit, so a running case keeps the
--   rules it started under. The pins reference bpm.decision_versions, so a table version a process version decides with
--   can never be removed (deleting a table is a soft delete; the database refuses the hard one).
-- * Table keys are unique per workspace (a model's keys are those of its own workspace); a deleted table frees its key.
-- * Versions published before this migration are pinned to the table's version at the upgrade: the one their cases
--   were deciding with until now (keys were unique across workspaces then, so the key names one table).

alter table bpm.decisions add column if not exists deleted_at timestamptz;

-- every table's current version is in its history (tables saved before the history existed)
insert into bpm.decision_versions (decision_id, version, definition, saved_by, saved_at)
select d.id, d.version, d.definition, d.created_by, d.updated_at
from bpm.decisions d
where not exists (select 1 from bpm.decision_versions v where v.decision_id = d.id and v.version = d.version);

drop index if exists bpm.decisions_key_uq;
create unique index if not exists decisions_workspace_key_uq on bpm.decisions (workspace_id, key) where deleted_at is null;

create table if not exists bpm.process_decisions (
  version_id        uuid not null references bpm.process_versions(id) on delete cascade,
  decision_key      text not null,
  decision_id       uuid not null,
  decision_version  int not null,
  primary key (version_id, decision_key),
  foreign key (decision_id, decision_version) references bpm.decision_versions (decision_id, version)
);
create index if not exists process_decisions_decision_idx on bpm.process_decisions (decision_id, decision_version);

-- the versions published before: the table of each key their business rule tasks and DMN connectors name, at its
-- version now (a table of the process's own workspace first); versions that already have pins are left as they are
insert into bpm.process_decisions (version_id, decision_key, decision_id, decision_version)
select distinct on (v.id, k.key) v.id, k.key, d.id, d.version
from bpm.process_versions v
join bpm.processes p on p.id = v.process_id
cross join lateral (
  select n.value #>> '{config,decisionKey}' as key
  from jsonb_each(case when jsonb_typeof(v.model -> 'nodes') = 'object' then v.model -> 'nodes' else '{}'::jsonb end) n
  where n.value ->> 'type' = 'businessRuleTask'
  union
  select n.value #>> '{config,connector,decisionKey}'
  from jsonb_each(case when jsonb_typeof(v.model -> 'nodes') = 'object' then v.model -> 'nodes' else '{}'::jsonb end) n
  where n.value #>> '{config,connector,type}' = 'dmn'
) k
join bpm.decisions d on d.key = k.key and d.deleted_at is null
where coalesce(btrim(k.key), '') <> ''
  and not exists (select 1 from bpm.process_decisions x where x.version_id = v.id)
order by v.id, k.key, (d.workspace_id = p.workspace_id) desc nulls last, d.updated_at desc
on conflict do nothing;
