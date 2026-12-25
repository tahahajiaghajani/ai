-- 0192 forms: what keeps the published forms it read (the report catalogue, IFormChanges: their datasets for half a
-- minute) forgets them when the forms module of its own server changes a form. A form published, renamed, archived or
-- deleted on another server on the same database (or by a statement run by hand) is announced on channel
-- raval_sessions as 'f:<form id>', which every server listens to (SessionListener, as for 0504 and 0030), and each
-- server's catalogue then forgets the forms it read. Only what a published form's dataset is made of is announced
-- (key, title, status, version, settings, workspace, securable, deletion): saving a draft is not. Notifications are sent
-- at commit, never for a rollback.

create or replace function forms.forms_notify() returns trigger
language plpgsql as $$
begin
  perform pg_notify('raval_sessions', 'f:' || case when tg_op = 'DELETE' then old.id else new.id end);
  return null;
end $$;

drop trigger if exists forms_notify_ins_trg on forms.forms;
create trigger forms_notify_ins_trg after insert on forms.forms
  for each row when (new.current_version is not null)
  execute function forms.forms_notify();

drop trigger if exists forms_notify_upd_trg on forms.forms;
create trigger forms_notify_upd_trg after update on forms.forms
  for each row when ((old.current_version is not null or new.current_version is not null)
                     and (old.key, old.title, old.status, old.current_version, old.settings, old.workspace_id, old.securable_id, old.deleted_at)
                         is distinct from
                         (new.key, new.title, new.status, new.current_version, new.settings, new.workspace_id, new.securable_id, new.deleted_at))
  execute function forms.forms_notify();

drop trigger if exists forms_notify_del_trg on forms.forms;
create trigger forms_notify_del_trg after delete on forms.forms
  for each row when (old.current_version is not null)
  execute function forms.forms_notify();
