-- Discussing a record (docs/spec/WORK.md §D, Modules/Forms/Services/RecordStore.cs + Collaboration.cs): comments their
-- author may still change for a while (the texts they replaced stay readable), internal comments — read only by people
-- who read the record through its permissions, not merely as the person who submitted it — and mentions of groups and
-- org units, whose members who may read the comment are notified.

-- ---------------------------------------------------------------------------- visibility and edits
alter table forms.record_comments add column if not exists visibility text not null default 'public';
alter table forms.record_comments add column if not exists edited_at timestamptz;
alter table forms.record_comments drop constraint if exists record_comments_visibility_chk;
alter table forms.record_comments add constraint record_comments_visibility_chk check (visibility in ('public', 'internal'));

-- a text an edit replaced: it read so from written_at (the comment's writing or the edit before) until replaced_at
create table if not exists forms.comment_edits (
  id           bigserial primary key,
  comment_id   uuid not null references forms.record_comments(id) on delete cascade,
  body         text not null,
  written_at   timestamptz not null,
  replaced_at  timestamptz not null default now(),
  replaced_by  uuid
);
create index if not exists comment_edits_comment_idx on forms.comment_edits (comment_id, id);

-- ---------------------------------------------------------------------------- mentions of groups and units
-- people a comment notified: named in it (@username, direct) or as members of a group or unit it named (not direct);
-- a person no longer named after an edit keeps a row (not direct), so naming them again does not notify them twice
alter table forms.comment_mentions add column if not exists direct boolean not null default true;

-- groups and org units a comment names (@«name»), with the name as written
create table if not exists forms.comment_group_mentions (
  comment_id      uuid not null references forms.record_comments(id) on delete cascade,
  principal_type  text not null,
  principal_id    uuid not null,
  name            text not null,
  constraint comment_group_mentions_type_chk check (principal_type in ('group', 'org_unit')),
  primary key (comment_id, principal_type, principal_id)
);
