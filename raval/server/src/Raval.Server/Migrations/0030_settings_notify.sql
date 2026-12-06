-- 0030 core: the server caches settings sections (SettingsService) and forgets one when it saves it itself. A section
-- written by anything else (the command line's reset-security, another server on the same database, a statement run by
-- hand) is announced on channel raval_sessions as 'c:<key>', which the server listens to (SessionListener, as for the
-- session announcements of 0504) and then forgets the sections it cached. Notifications are sent at commit, never for
-- a rollback.

create or replace function core.settings_notify() returns trigger
language plpgsql as $$
begin
  perform pg_notify('raval_sessions', 'c:' || case when tg_op = 'DELETE' then old.key else new.key end);
  return null;
end $$;

drop trigger if exists settings_notify_trg on core.settings;
create trigger settings_notify_trg after insert or update or delete on core.settings
  for each row execute function core.settings_notify();
