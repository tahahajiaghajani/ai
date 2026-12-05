-- A run remembers the rule's enabled_at it was queued under (Modules/Automation/Services/RunQueue.cs, RuleRunner.cs): a
-- rule switched off and on again since then does not run it, however long it waited in the rule's line, as the outbox
-- never queues events from before a rule was switched on. Owner: Modules/Automation.
alter table auto.runs add column if not exists rule_enabled_at timestamptz;

comment on column auto.runs.rule_enabled_at is 'the rule''s enabled_at when the run was queued (null for runs from before)';
