-- Workflows of forms («گردش کار», docs/spec/WORK.md §G): when a record's workflow status last entered the «انجام‌شده»
-- category ($resolvedAt; cleared when it leaves it), and the automation rules a form's workflow keeps for the actions
-- that follow its transitions (made and changed only by publishing the form: workflow_transition names the transition).
alter table forms.records add column if not exists resolved_at timestamptz;

alter table auto.rules add column if not exists workflow_transition text;

create unique index if not exists auto_rules_workflow_transition
    on auto.rules (form_id, workflow_transition)
    where workflow_transition is not null and deleted_at is null;
