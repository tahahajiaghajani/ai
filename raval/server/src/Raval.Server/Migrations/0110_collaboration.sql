-- Collaboration on records (docs/spec/WORK.md §D, Modules/Forms/Services/Collaboration.cs): explicit watch choices
-- (the creator, the owner, commenters and the people in «مسئول» user fields watch automatically — computed in code),
-- people named in comments, links between records of any forms, and the outbox of watcher notifications (one
-- notification per record and watcher once the record has been quiet for two minutes).

-- ---------------------------------------------------------------------------- watchers
-- watching = true: the watch button, a comment written on the record page, or an assignment seen in the history;
-- watching = false: the person unwatched — automatic watching no longer applies to them on this record
create table if not exists forms.record_watchers (
  record_id   uuid not null references forms.records(id) on delete cascade,
  user_id     uuid not null references iam.users(id) on delete cascade,
  watching    boolean not null default true,
  reason      text not null default 'manual',    -- manual | commenter | assignee | unwatched
  field_key   text,                              -- assignee: the «مسئول» field they were put in
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now(),
  primary key (record_id, user_id)
);
create index if not exists record_watchers_user_idx on forms.record_watchers (user_id) where watching;

-- ---------------------------------------------------------------------------- mentions
-- people named in a comment (@username), each one checked to read the record when the comment was written
create table if not exists forms.comment_mentions (
  comment_id  uuid not null references forms.record_comments(id) on delete cascade,
  user_id     uuid not null references iam.users(id) on delete cascade,
  primary key (comment_id, user_id)
);
create index if not exists comment_mentions_user_idx on forms.comment_mentions (user_id);

-- ---------------------------------------------------------------------------- links
-- «from_id kind to_id» in one direction per meaning: blocks (from blocks to), duplicates (from duplicates to), parent
-- (from is the parent of to); relates is symmetric. Removed links stay (removed_at) for the record's activity stream.
create table if not exists forms.record_links (
  id          uuid primary key,
  from_id     uuid not null references forms.records(id) on delete cascade,
  to_id       uuid not null references forms.records(id) on delete cascade,
  kind        text not null,
  created_by  uuid,
  created_at  timestamptz not null default now(),
  removed_by  uuid,
  removed_at  timestamptz,
  constraint record_links_kind_chk check (kind in ('relates', 'blocks', 'duplicates', 'parent')),
  constraint record_links_self_chk check (from_id <> to_id)
);
create unique index if not exists record_links_live_uq on forms.record_links (from_id, to_id, kind) where removed_at is null;
create index if not exists record_links_from_idx on forms.record_links (from_id, created_at);
create index if not exists record_links_to_idx on forms.record_links (to_id, created_at);
-- a record has at most one parent
create unique index if not exists record_links_parent_uq on forms.record_links (to_id) where kind = 'parent' and removed_at is null;

-- ---------------------------------------------------------------------------- watcher notification outbox
-- one row per history row or comment, written by the triggers below inside the writing transaction (every path that
-- writes a record or a comment: the API, the process engine, imports, automation); the job forms.watch.digest sends
-- one notification per record and watcher when the record is due and deletes the rows it handled
create table if not exists forms.watch_events (
  id          bigserial primary key,
  record_id   uuid not null references forms.records(id) on delete cascade,
  history_id  bigint,
  comment_id  uuid,
  at          timestamptz not null default now()
);
create index if not exists watch_events_record_idx on forms.watch_events (record_id, id);

create or replace function forms.watch_history_event() returns trigger
language plpgsql as $$
begin
  insert into forms.watch_events (record_id, history_id, at) values (new.record_id, new.id, new.changed_at);
  return null;
end $$;

drop trigger if exists record_history_watch on forms.record_history;
create trigger record_history_watch after insert on forms.record_history
  for each row execute function forms.watch_history_event();

create or replace function forms.watch_comment_event() returns trigger
language plpgsql as $$
begin
  insert into forms.watch_events (record_id, comment_id, at) values (new.record_id, new.id, new.created_at);
  return null;
end $$;

drop trigger if exists record_comments_watch on forms.record_comments;
create trigger record_comments_watch after insert on forms.record_comments
  for each row execute function forms.watch_comment_event();
