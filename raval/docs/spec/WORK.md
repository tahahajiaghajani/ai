# Work management (round 2) — boards, query language, automation, collaboration

Jira's day-to-day strengths, on top of Raval's forms, records and processes (see `docs/research/COMPETITORS_FA.md`:
Board/Calendar/Timeline, JQL, automation rules with a run log, watchers and links). Same rules as `MODULES.md`:
each part owns its files, uses core and other modules only through their contracts, ships server tests and,
where logic is shared with the browser, parity tests. Persian UI, English code. Security trimming everywhere:
nothing here may reveal a record, a count, a title or a value the person cannot read.

---

## A. Views: board (Kanban), calendar, timeline — owner: views
Server `Modules/Forms/Services/ViewStore.cs`, `Modules/Forms/Services/RecordQuery.cs` (additions), a new
`Modules/Forms/Services/RecordPatch.cs` + its endpoint; web `web/src/modules/forms/views/**` (new) and the layout
switch in `web/src/modules/forms/RecordsPage.tsx`; process boards in `web/src/modules/process/CasesBoard.tsx` (new).

- **View definition** gains `layout: "table" | "board" | "calendar" | "timeline"` (default `table`, old views keep
  working) and one options object per layout, validated against the form's fields by `ViewStore`:
  - `board: { field, columns?: [{ value, label?, wip? }], hideEmpty?, swimlane?, cardFields: string[], colorField? }`
    — `field` is a `select`/`radio`/`user`/`orgUnit` field or `$status`/`$owner`; columns default to the field's
    options (plus «بدون مقدار»); `wip` = work-in-progress limit (soft: the column turns red, the move still works).
  - `calendar: { start, end?, titleField?, colorField? }` — date/datetime fields or `$createdAt`/`$updatedAt`;
    Jalali month and week grids (Saturday first), Tehran time.
  - `timeline: { start, end, groupBy?, titleField?, colorField? }` — a Gantt-like strip over Jalali weeks/months,
    zoom (week/month/quarter), today line.
- **Queries:** board columns load per column with counts (`POST /records/query` with `group: { field, limit }` →
  `{ groups: [{ value, count, records }] }`), calendar/timeline with a date window (`window: { field, from, to }`,
  inclusive of items spanning the window). Same row security, masking and filters as the table; counts are of
  readable records only.
- **Moving a card / dragging a bar:** `PATCH /api/forms/{id}/records/{rid}` `{ set: { field: value, … }, expectedVersion }`
  → the record is validated whole with the new values (server rules, `requiredIf`, unique, calc recomputed),
  field access (`readOnlyFor`/`hiddenFor`, process field states when the record belongs to an open case: refuse
  with a Persian message), edit permission, optimistic concurrency (409 with the current version). History and
  audit as for any update. `$status` moves use the existing status transitions.
- **Process boards:** the cases page of a process gets a board layout: columns = the open step (current
  user-task names) plus «پایان‌یافته»; cards = cases the person may see; read-only (cases move by completing tasks).
- **Acceptance:** a loan form with a `status` select shows as a board; dragging a card changes the field (and its
  history); a card whose required field is empty in the target state is refused with the validation message; a
  person without edit permission cannot drag; a calendar shows records on their Jalali dates; counts never include
  hidden records; old saved views still load as tables.

## B. RQL — Raval Query Language (JQL-like) — owner: rql
Server `Core/Conditions/Rql.cs` (+ `tests/Raval.Tests/Core/RqlTests.cs`), web `web/src/lib/rql.ts` (+ tests),
shared cases `server/tests/Raval.Tests/Core/rql-cases.json` read by both test suites, the input component
`web/src/components/RqlInput.tsx`, the `rql` parameter of the records list/query endpoints, the AI translation.

- **Language** (case-insensitive keywords, Persian aliases):
  ```
  query      := expr? ("ORDER BY" | "مرتب بر اساس") sortKey ("," sortKey)*
  expr       := term (("OR" | "یا") term)*
  term       := factor (("AND" | "و") factor)*
  factor     := ("NOT" | "نه") factor | "(" expr ")" | clause
  clause     := field op value | field ("IN" | "در") list | field ("NOT IN" | "نه در") list
              | field ("IS EMPTY" | "خالی است") | field ("IS NOT EMPTY" | "خالی نیست")
  op         := "=" | "!=" | ">" | ">=" | "<" | "<=" | "~" (contains) | "!~"
  field      := key | "$status" … system fields | «برچسب فارسی» | "quoted label"
  value      := number | "text" | «متن» | date | function
  date       := 1404/07/15 (Jalali) | 2025-10-07 | -7d | -2w | -3m | +1d (relative to today)
  function   := currentUser() | myGroups() | myUnit() | myUnitTree() | today() | now()
              | startOfWeek() | startOfMonth() | startOfYear() | endOfMonth() (Jalali calendar, Tehran time)
  ```
  Persian digits and Arabic ی/ک are accepted everywhere (`PersianText.Normalize`).
- **Compilation:** `Rql.Parse(text, fields)` → `{ condition, sort, errors: [{ message (Persian), start, end }] }`
  — the condition is the existing JSON condition language (no new evaluator): `=` → `eq`, `~` → `contains`,
  `IN` → `in`, `currentUser()` → `isMe`/`ref: user.id`, `myGroups()` → `inMyGroups`, relative dates →
  `withinLastDays`/`olderThanDays` or `between` with concrete dates. `Rql.Format(condition, sort, fields)` turns a
  condition back into text (the ConditionBuilder and the text stay interchangeable). C# and TypeScript parsers give
  identical results for every case in `rql-cases.json`.
- **Use:** records list search box with an «پیشرفته» mode (syntax highlight, autocomplete of fields, operators,
  option values and users, inline errors); saved views store the RQL text with the condition; report filters accept
  RQL; automation conditions accept RQL; **AI:** «جستجو با زبان طبیعی» → RQL through `ai.ChatJson` (fields and
  options in the prompt, never record values), parsed and shown to the person before it runs; degrades to the
  manual input when AI is unavailable.
- **Acceptance:** `مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی») مرتب بر اساس مبلغ نزولی` and the same
  query in English keywords give the same condition; a misspelled field is reported at its position in Persian; RQL
  never bypasses row security (it only narrows the readable set).

## C. Automation rules — owner: automation
New module: server `Modules/Automation/**`, migrations `07xx` (schema `auto`), web `web/src/modules/automation/**`,
tests `tests/Raval.Tests/Automation/`. Uses `IFormRecords`, `Notifier`, `JobQueue`, `AccessService`, the process
module's public `ProcessEngine.Start(who, process, StartInput)` and the connectors' host allow-list
(`ProcessSettings.ConnectorAllowedHosts`, settings section `process`) — read-only use, no edits there.

- **Rule** (`auto.rules`): workspace, optional form, name, enabled, `trigger`, `condition` (Condition JSON or RQL
  text), `actions` (ordered), `runAs` (`owner` = the rule's author, permission-checked when saved and at every run;
  `system` only for system administrators), rate limit, securable (inherits the workspace's ACL; managing rules
  needs `ManageLists` on the workspace or form, reading the run log `ViewItems`).
- **Triggers:** `record.created`, `record.updated` (optional: only when one of `fields` changed; `changed(field)`
  and `previous.field` available to conditions and templates), `record.status` (from → to), `record.commented`,
  `schedule` (daily/weekly at a Tehran time, over the records matching the condition — e.g. due date passed),
  `manual` (a button on the record page, for people with edit permission).
- **Actions:** `setField` (value, `{{template}}` or expression via `ExpressionEngine`), `notify` (users, groups,
  user fields of the record, the record's watchers; title/body templates with `{{field}}`, `{{$number}}`, link),
  `comment`, `startProcess` (process key, field → variable mapping), `createRecord` (another form, mapping),
  `webhook` (POST JSON to an allow-listed host; secrets from settings; timeout; never the sensitive fields),
  `setOwner`. Every action is validated when the rule is saved (fields exist, types fit, targets readable).
- **Engine:** an outbox over `forms.record_history` (bigserial id) and `forms.record_comments`: the recurring job
  `automation.dispatch` (lane engine) reads events after its cursor (`auto.cursor`, row-locked), matches enabled
  rules and enqueues `automation.run` jobs (dedupe key rule + event); each run evaluates the condition on the
  current record (as the run-as identity — a rule never acts on a record its identity cannot read), executes the
  actions (record writes through `IFormRecords.Save` in one transaction, then notifications/webhooks), and writes
  `auto.runs` (status ok/skipped/failed, per-action log, duration, error in Persian). Loop protection: changes made
  by a rule carry the rule id; a chain stops at depth 3 and a rule runs at most N times per record per hour.
  Disabled rules and deleted records are skipped. Schedule triggers use `AddDailyJob`-style recurring jobs.
- **UI:** workspace tab «اتوماسیون»: list (enabled switch, last run, failures), builder (trigger → condition →
  actions with field pickers and template help), «آزمایش روی یک رکورد» (dry run: what would happen, nothing written),
  run log with filters; the record page shows the runs that touched the record.
- **Acceptance:** «وقتی مبلغ بیش از ۵ میلیارد ریال ثبت شد، وضعیت = نیاز به تأیید و به مدیر واحد اطلاع بده» works end
  to end; a rule cannot notify about or change records its author cannot read; a rule that sets a field it reacts to
  does not loop; a webhook to a host outside the allow-list is refused when the rule is saved.

## D. Collaboration: watchers, mentions, links, activity — owner: collab
Server `Modules/Forms/Services/Collaboration.cs` (new) + endpoints in a new `Modules/Forms/CollabEndpoints.cs`,
migration `01xx` (next free number); web `web/src/modules/forms/collab/**` (new) and their placement on
`RecordPage.tsx`; tests `tests/Raval.Tests/Forms/CollaborationTests.cs`.

- **Watchers** (`forms.record_watchers`): watch/unwatch; the creator, commenters and people a record is assigned to
  (user fields marked «مسئول») watch automatically; watchers are notified (debounced per record, 2 minutes) of
  updates, status changes and comments — only while they can still read the record; masked values stay masked.
- **Mentions:** `@username` in comments (autocomplete of people who can read the record) → a notification with the
  comment's link; mentioning someone who cannot read the record is refused with a Persian message (no leak).
  `@«name»` names a group or an org unit (with its sub-units; a unit also by its code): autocomplete for people who
  may browse colleagues (ViewDirectory), the one picked kept with the comment (`mentions: [{type, id}]`) when two share
  a name; only its members who can read the comment are notified, and a group none of whose members can — or of more
  than 500 people — is refused. At most 20 people and 5 groups per comment; one person hears of one comment once
  (named and through a group, or again after an edit). Shared parsing cases: `tests/Raval.Tests/Forms/mention-cases.json`.
- **Comments** (migration `0140_comment_discussion.sql`):
  - *Internal or public* (`visibility`, chosen when writing, never changed): an internal comment is read and written
    only by people who read the record **through its permissions** (`RecordSecurity.InternalPredicate`/`CanReadInternal`:
    the form's or the record's ACL with ViewItems, or ManageLists; not someone who reads it only as its owner/submitter
    — a Submit-level owner, or anyone on a form whose «read» is «own» without ManageLists). Every read path applies it:
    the comments list, a comment's edit history, edit and delete («not found»), the people suggested and allowed in an
    internal comment's mentions, the watchers' digest (the internal lines only to watchers who may read them), the
    watchers list («commenter» said only of public comments to the others), and automation (no rule reacts to an
    internal comment, nor does a dry run read one). A future read path (search, «my work», an export or an AI summary
    of comments) filters with `c.visibility = 'public' or <InternalPredicate>`.
  - *Edits:* the author changes a comment within `FormsSettings.CommentEditMinutes` (settings section `forms`,
    default 60, 0 = closed, at most a week; Administration → عملیات و پشتیبان → «فرم‌ها»); each replaced text is kept
    in `forms.comment_edits` and readable by the comment's readers («ویرایش‌شده»); audited (`record.comment_edited`);
    only people newly named are notified. What the comment named before stays named as it was written and is not
    checked again: a group or unit by the name it had then (`forms.comment_group_mentions.name`), though renamed or
    removed since, a person whose account was disabled since; naming them anew (in another comment) is checked as usual.
  - *Markdown subset* (web `collab/markdown.ts` → `Markdown.tsx`, rendered as React elements, never as HTML): bold,
    italics, inline and fenced code, lists, links to http/https only (new tab, `noopener noreferrer`). Notifications
    and e-mails carry the text without the marks (`Collaboration.Plain`).
- **Attachments** (migration `0141_record_attachments.sql`, `forms.record_attachments`; `RecordStore.Attachments.cs`;
  web `collab/AttachmentsPanel.tsx`): any file is attached to a record without a file field — dropped or chosen in its
  «پیوست‌ها» tab, or a screenshot pasted while the tab is open — or to a new comment (paperclip, paste into the box,
  drop on it; a comment may be files alone). A paste into the box that carries text pastes the text: Excel (cells),
  Word or Outlook copy a picture of the text along with it, which browsers present as a screenshot («image.png»), and
  it is not attached (`collab/files.ts` `filesPastedInText`; files copied in the file manager, named, still are). Files
  are uploaded first (`POST /api/files`, one request each, so one
  refused file does not stop the others) and attached by id: `POST …/records/{rid}/attachments {blobIds}`, or
  `attachments` in a new comment. Rules:
  - *Who:* attaching needs what a comment needs or editing the record as its page allows (`permissions.attach`;
    `RecordSecurity.CanEdit`, `permissions.edit`: EditItems, and on a process case's record ManageLists as well — such
    a record is edited from the kartable), and never on a deleted record;
    a comment needs owning the record or Comment on it through the records' predicate (`RecordSecurity.CanComment`):
    the row filters of the assignments that grant Comment apply, so Comment granted for a branch's records is none on
    the others a person merely views — for writing and editing comments (with files, internal ones), attaching, the
    mention suggestions, `permissions.comment` and the automation `comment` action alike. A record's file is removed
    (`DELETE …/attachments/{aid}`) by whoever attached it while they may still attach, or by someone who may edit the
    record (`CanEdit` again: on a process case's record EditItems alone removes no one else's file); a comment's files
    go only with the comment.
  - *Checks:* only the person's own uploads, each passing `BlobStore.Attachable` again under today's storage settings
    (blocked extensions in any case/with or without the dot, of the name as Windows saves it — trailing dots and spaces
    dropped, so «setup.exe.» is an .exe; `SafeName` stores names so —, the size limit, an infected scan) — all or none; at most
    20 files per request or comment and 500 live files per record (its comments' included); a file already attached
    stays once — attaching it to the record again changes nothing, and a new comment carrying it (a resent one, say)
    is refused (422 `attachments`, naming it), never stored without it.
  - *Reading:* `GET …/attachments` lists the record's files and those of the comments the person reads (none of a
    deleted comment, an internal comment's only through the record's permissions); `FormBlobAccess` serves a file on
    the same terms, and a removed file is no longer served (its row stays: `removed_at`, `removed_by`).
  - *History, audit, watchers:* attaching and removing a record's file are rows of the record's history (actions
    `attach`/`detach`, the change `$attachments` {from: files removed, to: files attached}, each as a file field's
    value), audited (`record.attachment_added`/`record.attachment_removed`; a comment's files in `record.commented` and
    `record.comment_deleted`) and told to watchers in the digest («پیوست تازه»/«پیوستی برداشته شد», the comment line
    with «(n پیوست)»); automation rules do not react to them (no create/update/status event, and a dry run skips them).
- **Links** (`forms.record_links`): relates to / blocks / is blocked by / duplicates / parent–child between records
  of any forms; the other end is shown only when readable (otherwise «رکورد محرمانه» without title or number).
- **Activity stream** on the record page: history, comments, links, automation runs and process steps of the
  record's case, merged by time, filterable.
- **Acceptance:** a watcher gets one notification for three quick edits; a mention of an outsider is refused; a link to
  a record the viewer cannot read never shows its title.

---

**Integration order:** B's parser is used by A (search box, saved views) and C (conditions). Each part works without
the others (A and C accept Condition JSON; B's component is optional in A's page) so the parts can be built in
parallel and wired together at merge.
