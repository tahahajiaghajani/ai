# Work management (round 2) — boards, query language, automation, collaboration, bulk changes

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
  audit as for any update. `$status` moves use the existing status transitions; on a form with a workflow (§G) a move
  of its status field is a transition, and the values its screen filled — files and tables included, taken as a full
  edit takes them — go with it (bulk changes still refuse files and tables).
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
  needs `ManageLists` on the workspace or form, reading the run log `ViewItems`). Either way the rule is its
  author's: while an open step of a case is about them (MODULES.md §2, `step_subject`) it changes the case's record
  — its fields, its status, its owner — no more than they do by hand; the action fails with why, even run as the
  system.
- **Triggers:** `record.created`, `record.updated` (optional: only when one of `fields` changed; `changed(field)`
  and `previous.field` available to conditions and templates), `record.status` (from → to), `record.commented`,
  `schedule` (daily/weekly at a Tehran time, over the records matching the condition — e.g. due date passed),
  `manual` (a button on the record page, for people with edit permission). A record's move to the current version
  of its form (MODULES.md §1, one or in bulk) is an update of the fields it gave values — never of the version itself
  nor of a value the current version dropped — and fires `record.updated` and `record.status` as an edit does.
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
  - *Deleting* (with the files the comment carries): its author, or someone with ManageLists on the record — on the
    record of a process case never the person an open step of it is about, while it is open (`step_subject`,
    MODULES.md §2: its managers moderate it); their own comments stay theirs to delete.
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
  of any forms; the other end is shown only when readable (otherwise «رکورد محرمانه» without title or number). A link
  is added or taken away by whoever may edit the record as its page allows (`RecordSecurity.CanEdit`, the links tab's
  `canEdit`: on a process case's record ManageLists as well, and never the person an open step of the case is about —
  `step_subject`, MODULES.md §2) and read the other end: a link to a record they cannot read is neither added (404, as
  a record that does not exist) nor taken away by them — every such link is answered alike, whatever that record is
  (the tab's `canRemove` false, 403 with the same words), so a refusal tells nothing of it. A link is part of both its
  records, so the rule of the step's subject holds at its other end too: a link to the record of a case about them is
  neither added nor taken away by that person from another record they edit (`step_subject` where they read that
  record; the tab's `canRemove` is false for it).
- **Activity stream** on the record page: history, comments, links, automation runs and process steps of the
  record's case, merged by time, filterable.
- **Acceptance:** a watcher gets one notification for three quick edits; a mention of an outsider is refused; a link to
  a record the viewer cannot read never shows its title.

## E. Finding work: the header search and «کارهای من» — owner: finding
Server `Modules/Search/**` (`SearchService`, `SearchLimits`, `FormSchemas`, `MyWork`, `SearchModule`) with
`RecordSecurity.AcrossForms` and `AccessService.Warm`, migrations `0130_finding_work.sql`, `0131_my_work.sql`; web
`web/src/app/GlobalSearch.tsx` in the header of `AppShell.tsx`, `web/src/modules/home/` (`MyWorkPage`, `MyWorkWidget`,
`myWork.tsx`); tests `tests/Raval.Tests/Finding/**`, `web/src/app/GlobalSearch.test.tsx`,
`web/src/modules/home/MyWork.test.tsx`.

- **Header search** (`GET /api/search?q=&limit=`; 2–200 characters, the bidi controls a copied number carries removed —
  every Bidi_Control character: U+061C, LRM and RLM, embeddings, overrides and isolates; `limit` per group, default 6,
  at most 20): one box — Ctrl/⌘+K or «/» puts the cursor in it, Enter opens the first result —
  answering five groups at once: records, cases, documents, forms and lists, workspaces; a group holding an exact
  number comes first, each is capped and says `more` when there are others. Only the results of the text in the box
  are offered (never those of the text typed before while the box waits to search the next): Enter pressed before they
  come — a scanner, a quick typist — searches the text at once and opens its first result when it comes, unless the
  text changes or the box is left meanwhile.
  - **Records** of every published form the person may browse: by exact number across all of them, typed as people
    type it (Persian or Arabic digits, any case: `core.fa_normalize`, index `records_number_norm_idx`), or by the
    record's words (`r.search`, which never holds a sensitive value or a field hidden from anyone; titles are masked
    when saved). Each form's row-level security — row filters, «own records only», own drafts, unique permissions and
    their row filters, deny — is in the one WHERE clause (`RecordSecurity.AcrossForms`: the form list's rules), never
    applied after fetching. Ranked: exact number, then the words' rank, then the latest. The words are PostgreSQL's:
    «SX-1405-0001» in a text is «sx», «-1405», «-0001», so a number is found by itself, not inside other text.
  - **Cases** among those the person may see (`ProcessQueries.VisibleInstances`: participant, current step, monitoring
    rights): by exact number, or from three letters by number, title or business key as the cases list finds them.
  - **Documents** through the documents' read scope (`DocAccess.Scope`) and the library list's text rule
    (`DocumentService.TextMatchSql`) on the version the person reads: words of the name, title, tags, metadata and
    content (whole words and the last one's beginning; a part of a file name inside a word is left to the library
    page). Lexical only: no model takes part.
  - **Forms and lists, workspaces** the person may browse, by name, key or description.
  - **Excerpts:** a record or document found by words its title (and number) does not show carries `excerpt`
    `{text, marks}` — the text that holds the most such words, after its label («شرح: …», «خلاصه: …»), cut at words to
    about 120 characters around the first of them, every word of the search in it marked by `[start, end)` in UTF-16
    positions; the browser only draws the marks (two lines under the result). The words are found as `core.fa_tsquery`
    reads them (the search form of both texts — `PersianText.Normalize`, a document's `DocText.IndexNormalize` with its
    ZWNJ words also joined —, every word whole but the last, a prefix) and marked as written: a ZWNJ word whole, a mark
    or hamza after its last letter inside it (`Modules/Search/Excerpt.cs`). Only what the search reads for the person is
    excerpted: a record's values its search text holds (`ValueText.SearchParts`: never a sensitive value, masked or not,
    a field hidden from anyone or a comment), by its version and the form's current version as it is now; a document's
    texts of the version they read (the summary only when it is of that version, the passage of that version the
    search ranks first, tags, metadata, the file name). A record's values are read in the snapshot of the statement
    that finds it (one REPEATABLE READ transaction), of the very row it found and admitted (a change committed since, a
    record moved where the person may not read it, never shows in its excerpt), by a statement of their own: once the
    group's time limit passes, while they are read too, the records found come without their excerpts — never dropped
    for them. What an excerpt reads is bounded: a record's values are read only for the records shown whose title and
    number do not hold every word of the search, only the fields its search text holds (`SearchService.Reads`), each
    sent only as far as its first 100 000 characters of the text the excerpt reads of it, counted by that text and never
    by its JSON, and only what that text is made of (`SearchService.Reads` says how each field reads,
    `ValueText.TextKind`) — a grid with only the columns its text holds (never a sensitive one), as many rows as hold that
    many characters, a space after each cell, each cell as its text reads it: a person, a group, a unit, a file, an image
    or a signature by its name alone (not its id, size or type), a choice by its label, a list by its members' names or
    labels (`forms.excerpt_grid`, migration 0196; a value is counted never longer than its text — a day as its Jalali
    date, a number by its whole part, a check box as «بله» —, and the JSON sent is never more than four times that many
    characters, so a grid of one-letter values under long keys is sent only as far as that); a list of people, files,
    records or options outside a grid as far as its text holds them, people and files by their names
    (`forms.excerpt_list`); another value depth first (`forms.excerpt_cut`, migration 0194: a text cut there, a list
    only its first members, a long text in it cut too) —, the first 100 000 of each value read (a grid's text made
    only so far) and none past that many in all (`SearchService.ExcerptChars`, as the search text ends after a whole
    field); no text is read after one holding every word of the search.
- **Bounded:** the statements do not grow with the number of forms — the forms' schemas, the unique ACLs of their
  records and, right after a permission change, their securables and ACLs are read at once (`FormSchemas`,
  `AccessService.Warm`) — and each of the records, cases and documents groups runs within what is left of 4 s, at most
  2 s (`SearchLimits`); a group that does not finish in time has its statement cancelled and answers empty with
  `timedOut`, the others still come.
- **Acceptance (search):** a record the person cannot read (row filter, unique permissions, a form they may not browse,
  own records only, deny) is never found, by words nor by number; one number finds its record in every form the person
  reads; a sensitive value or a field hidden from someone finds nothing; over 400 forms the search sends as many
  statements as over 40 and answers within its bound; an excerpt never holds a sensitive or masked value, a field hidden
  from anyone, a comment, a newer draft's text or summary for a reader of the published version, nor anything of a
  document the person may not read.
- **«کارهای من»** (`GET /api/me/work?tab=&page=&pageSize=` → `{ tab, page, pageSize, total, counts, items }`; page size
  20 by default, at most 100; menu «کار من» › «کارهای من» at `/my-work`, home widget «کارهای من در فرم‌ها»): one list,
  latest change first, of the records of every published form the person may browse that are theirs, with a tab and a
  count for each reason — `owned` (they own it), `assigned` (named in a «مسئول» user/users field of the record's
  version or the current one — the flag written `true` or `"true"`, as the record's page reads it), `watching` (as the record's watchers list counts: their own choice or a comment, having
  created or owning it, being in a «مسئول» field — minus an «unwatch»), `mentioned` (named in a comment not deleted that they read: an internal one only while they read the record through
  its permissions, `RecordSecurity.InternalAcrossForms`).
  Each form's row-level security is in the one WHERE clause (`RecordSecurity.AcrossForms`), so a record the person can
  no longer read — row filter, unique permissions, deny, a form they may not browse — leaves the list and the counts at
  once. Being named in a field hidden from the person, or a sensitive one without ViewSensitive on the record, is not
  told as `assigned` (it would tell the value); they still watch the record, as its page says. Statements do not grow
  with the forms (`FormSchemas.ResponsibleKeys` finds the forms with «مسئول» fields without parsing every version).
  Each item: `id`, `formId`, `formTitle`, `workspaceName`, `number`, `title` (masked when saved), `status`,
  `statusLabel`, `updatedAt`, `version`, `reasons`, `link`, `assign`.
- **«به من بسپار»** (`POST /api/me/work/assign { formId, recordId, expectedVersion }`; an item's `assign` is
  `{ field, label }` when there is something for the person to take, else null — decided as the action decides it, so
  it names the field the action fills; a process case's record only for who may design the list, as its save allows,
  others change it from the kartable): the person goes into the record's first «مسئول» field (the record's version's
  definition first) that the record patch lets them fill — not hidden or read-only for them nor in the open step of the
  record's case, a value they see, and kept shown and editable by the form's rules (its own visibleIf and readOnlyIf,
  its containers' visibleIf) in the state the record takes with them in it; a users field keeps the people already in
  it — or, when the record's version has no «مسئول» field, becomes its owner (list design rights, as `$owner` anywhere). Done through the record patch path (`RecordPatch`): 404 for a
  record or form they may not read or browse, 403 without edit rights or when none of the record's «مسئول» fields is
  theirs to change, the case's open step and the form's rules, validation, 409 `version_conflict` with the current
  version, history, audit (`record.updated` / `record.owner_changed`) and automation (`record.updated` rules on the
  field) as any change. The answer is the patch's (`id, readable, version, record`) with `field, label, changed`
  (`changed: false` — already theirs — writes no new version).
- **Acceptance («کارهای من»):** the list and its counts hold only records the person may read and lose one as soon as
  they may not; being named in a field hidden or masked for them is not told; «به من بسپار» goes through edit rights,
  the version seen (409), history, audit and automation, and refuses an owner change to who may not design the list.

## F. Bulk changes — owner: forms
Server `Modules/Forms/Services/BulkOps.cs` (the job `forms.bulk`, engine lane), `Services/Collaboration.Bulk.cs` (the
watchers' notifications), endpoints in `Modules/Forms/BulkEndpoints.cs`, migrations `0150_forms_bulk.sql`
(`forms.bulk_ops`, `forms.bulk_items`) and `0151_forms_bulk_notice.sql` (`forms.bulk_follow_ups`); web `web/src/modules/forms/bulk/**`, the selection of `RecordsPage.tsx` and the
several cards of `views/BoardView.tsx`; tests `tests/Raval.Tests/Forms/BulkTests.cs`.

- **What:** `POST /api/forms/{id}/records/bulk` `{ action, records | query, set?, comment?, mapping?, values? }` — `set`
  (fields, `$status`, or `$owner` alone, as the PATCH of one record takes them), `comment`, `watch`, `unwatch`, `delete`,
  `upgrade` (to the form's current version as `POST …/records/{rid}/upgrade` moves one, MODULES.md §1: one `mapping` of
  dropped fields into added ones and `values` for the fields the current version added; a record already on it is
  reported unchanged, one of a process case fails with the reason, and a version published after the operation started
  stops the records left with «نسخهٔ تازه‌تری…») — on records chosen one by
  one (`records: [{ id, version }]`, the version the person saw) or on every record a query of the records page matches
  (`query`: view, filter, search, RQL, sort, a board's column `group: { field, values, lane?, lanes? }`), resolved when the
  operation starts through the list's own security predicate, so it holds only records the person can read. At most
  5,000 records (a larger selection is refused, never cut short); three operations under way per person. The chosen
  records (or all a query matches) export through `POST /api/forms/{id}/records/export` `{ format, query?, ids? }`.
- **Checked before any record is touched:** the action, field keys of the form, no system, automatic, table or file
  fields, nothing hidden or read-only for the person, no masked value, values of the field's type, people, groups and
  units that exist (named as the directory names them), an active new owner; a comment that names nobody with `@` (a
  bulk comment does not notify people by name once per record).
- **Each record as a single change:** the job runs as the person who started it (with the address they started it from,
  for ABAC conditions), at most 50 records or about 5 seconds per run, through `RecordPatch` (validation of the whole
  record, field access, process field states, the form's rules, row-level permissions, optimistic concurrency on the
  version seen), `RecordStore.Delete` (with the version seen), `RecordStore.AddComment` and `Collaboration.Watch` —
  history, audit and automation once per record. Each record's result is stored (`done`, `unchanged`, `failed` with a
  Persian reason, `skipped`): a record the person may not read fails with the same reason as one that does not exist,
  one changed since it was chosen fails as changed, and a refused save gives the form's own messages. A record being
  changed when the server stopped is reported as of unknown outcome, never changed twice.
- **Progress, cancel, report:** only the person who started an operation sees it (`GET …/bulk`, `…/bulk/{bid}`,
  `…/bulk/{bid}/items?status=`) and can cancel it (`POST …/bulk/{bid}/cancel`): the job stops before its next record and
  the rest are reported as not done. The report names (number, title, link) only the records the person can read now.
  An operation whose job ends without finishing it (the queue's operator cancels or stops the job, its attempts run out)
  is finished as stopped within a minute (`forms.bulk.sweep`, engine lane): the rest are reported as not done, the stop
  is audited and notified like any end; a job given back to the queue before that carries the operation on.
  Finished operations are kept 30 days (`forms.bulk.cleanup`, daily).
- **Notifications:** watchers hear of the operation once — one notification per watcher for all its records they can
  read now, with the debounced per-record notification of each of those changes taken out (§D) — telling the labels of
  the fields changed that are not hidden from them (no values), who changed them only to readers of every record's
  history, and nothing of drafts. It is sent by the watchers' digest once the operation has ended and its records are
  quiet (2 minutes; 10 at the latest), whoever ended it, and tells what changed those records after it until then too
  (an automation rule reacting to the change, a quick edit: «سپس …», labels only) instead of a notification per record
  for each of those changes (`forms.bulk_follow_ups`, migration `0151_forms_bulk_notice.sql`); a change after it is sent
  is told on its own, and so is a change of a record in the recycle bin or brought back after a bulk deletion (the
  operation's notification names its records as they are now). The person who started it gets one notification when it
  ends (or stops), linking to its report
  (`/forms/{id}/records?bulk={bid}`).
- **Web:** the records table chooses rows (kept across pages, with their versions) and, once a whole page is chosen,
  «انتخاب همهٔ N رکورد منطبق»; another view, filter, search or layout starts a new choice. «عملیات گروهی» offers what
  the person's rights on the form allow; the operation is followed in a dialog (progress, «لغو عملیات», then the
  report). On the board, cards are chosen with their checkbox, Ctrl/⌘+click or Space (Escape forgets them) and move to
  a column as one operation (a chosen card dragged takes the others along); a column's menu moves all its cards (every
  page and lane: the board's own query).
- **Acceptance:** a change to 200 records reports each failure in Persian; records the person cannot read or change are
  neither changed nor named; automation runs once per changed record; a watcher of many changed records gets one
  notification; a run changes at most one batch and a cancellation stops before the next record.

## G. Workflow (statuses and transitions) — owner: forms
Server `Modules/Forms/Model/Workflow.cs` (the schema section), `Modules/Forms/Services/RecordWorkflow.cs` (the one place
it is enforced), `Modules/Forms/Validation/WorkflowLinter.cs`, the actions after a transition in
`Modules/Automation/Services/WorkflowRules.cs` (behind `Core/Forms/WorkflowContracts.cs`), migration
`0710_forms_workflow.sql` (`forms.records.resolved_at`, `auto.rules.workflow_transition`); tests
`tests/Raval.Tests/Forms/WorkflowTests.cs` and `WorkflowReviewTests.cs` (every write path: the record page, a board, bulk
changes, imports, rules, a process's start form and case tasks).

- **Definition** (`schema.workflow`, saved and published with the form): `field` — a `select`/`radio` field with fixed
  options, not sensitive nor hidden for anyone: its options are the statuses; `initial` (default: the field's default,
  else its first option; a default of the field must be it); `statuses: [{ value, category: todo|doing|done, color }]`
  (category «انجام‌نشده/در جریان/انجام‌شده», an AntD tag colour); `transitions: [{ id, label, from: [values] | ["*"],
  to, who?: [principals], whoFields?: [user/users/group/orgUnit fields, "$owner", "$createdBy"], condition?
  (Condition JSON), conditionText? (RQL), require?: [fields], screen?: [fields], actions?: [automation actions] }]`.
  `require` are its validators; `screen` the fields its screen shows when it is taken (filled or changed with it in the
  same save, checked as any value; never the status field) — files (those the person uploaded: a signed contract, a
  signature) and tables included, which the move's PATCH takes as a full edit does. One transition per pair of statuses; one from «هر وضعیت»
  (`*`) per target, which a transition naming the source explicitly overrides. The linter refuses the rest in Persian
  (key `workflow`), and sensitive or hidden fields anywhere in conditions, who-fields, required fields or screens (a
  transition must not become an oracle on them). Publishing also resolves the names
  in RQL conditions as the publisher may, and validates the actions as a rule the publisher writes.
- **Enforced on every write** (`RecordWorkflow.Check`, called by `RecordStore.SaveCore`, through which the PUT of a
  record, the board's/calendar's PATCH, bulk changes, Excel imports, automation rules and the process engine write): a
  new record starts in the initial status (an empty field gets it; another value is refused); afterwards the status
  field changes only along a transition from the record's status (a stored empty or unknown status reads as the
  initial one), taken by someone it allows (no `who`/`whoFields`: anyone who may edit the record and change the field;
  the system identity passes), whose condition holds, and with its required fields filled in the record as saved.
  Who and the condition are decided on the **stored** record, so nobody names themselves the reviewer and approves in
  the same save, nor in an earlier one: a who-field names its people only when someone else set it — the person whose
  save last changed it (its latest history row, the record's creation included; `Evaluator.Prepare` reads them for a
  record or a board's page in one statement) does not take the transition through it («انجام «…» برای شما مجاز نیست؛
  «کارشناس» را خودتان تعیین کرده‌اید.»), while one named by another person, a rule or the process engine does
  (`$owner` and `$createdBy` name their person as they stand: the owner changes with list design rights only); the
  condition must hold for the record as the save leaves it as well (`RecordWorkflow.Saved`: the
  values it saves, the status it leaves in the status field), so a value changed with the transition — raising the
  amount in the approving save of «مبلغ < ۱٬۰۰۰٬۰۰۰» — is refused («شرط «…» با مقدارهای تازهٔ این رکورد برقرار نیست.»)
  as two saves would be. A refusal is a 422 whose title is the Persian reason and whose `errors` name the status field (a
  required field: that field) — the bulk report, the import's row errors and a rule run's error carry the same text.
  A transition refused to the person taking it (`who`/`whoFields`, `Evaluator.WhoRefusal`) is security-relevant: the
  save throws `TransitionRefused` (`Core/Forms/WorkflowContracts.cs`, the same 422), and the code that runs its
  transaction audits it once that rolled back, outside it — `record.transition_refused` with the form, the record's
  number, the transition (id, label), the statuses and the reason — the record's PUT (`RecordStore.SaveFromApi`), the
  board's PATCH and bulk changes (`RecordPatch.Apply`) and a process task's form (`ProcessEngine` around the task's
  run). A check of the values (`…/validate`) and a refusal of the values (a condition, a required field) audit nothing;
  a rule's run keeps its error in the rule's runs.
  The current published version's workflow applies to records of every version; a field closed (sensitive/hidden)
  in the record's version reads as empty there, and a status a later version added is no option of the status field of
  an earlier one: its records are not offered transitions to it, and a save asking for it is refused («وضعیت «…» در
  نسخه‌ای از فرم که این رکورد با آن ثبت شده است وجود ندارد.»).
- **`$resolvedAt`** (`forms.records.resolved_at`, «تاریخ انجام»): set when the status enters a «انجام‌شده» status,
  cleared when it leaves the category; a system field of lists, RQL, views, exports, conditions and automation.
  Publishing a version that changes what decides it (the status field, its statuses and their categories, the initial
  status; the workflow added or removed) brings the form's records in line in the publishing transaction
  (`RecordWorkflow.Realign`): a record in a «انجام‌شده» status (a stored empty or unknown status read as the initial one)
  without a date gets the time its status field last changed (its latest history row), one outside the category loses
  its date — every record, for a version without a workflow (with the workflow back, the dates come back from the
  history) — and one in line keeps it; the `form.published` audit event counts them (`resolvedAtRealigned`).
- **Reports:** the form's report dataset (`Modules/Reports/FormDatasets.cs`) has `resolvedAt` («تاریخ انجام», RQL
  `$resolvedAt`) and `statusCategory` («دستهٔ وضعیت»: todo/doing/done of the record's status, a stored empty or
  unknown status read as the initial one) to group, filter and bucket by; the category is a value of the status
  field, hidden and empty on the records of a version wherever that field is for the person.
- **Who reads the definition:** the schema served to people who do not design the form (without ManageLists: the
  fill page `GET /api/forms/by-key/{key}`, `GET /api/forms/{id}` and `…/schema`, the record page, and the definitions
  `IFormRecords.GetForm/GetFormByKey` give other modules — a process's start and task forms) goes through
  `WorkflowDef.ForReaders`: the workflow keeps `field`, `initial`, `statuses` and, of each transition, `id`, `label`,
  `from`, `to`, `require` and `screen`; who takes it, its conditions and its actions (a webhook's address and headers)
  are its designers' only — the rules those actions become are not readable without ViewItems/ManageLists either.
- **What the screens get:** the record (`GET …/records/{rid}`) gets `workflow: { field, status, statuses,
  transitions: [{ id, label, to, require, screen }] }` — the transitions the person may take now (none without edit rights,
  when the status field is hidden or read-only for them, or a deleted record), decided as the move's PATCH decides
  (`RecordWorkflow.Evaluator.Available`): the status field must not be hidden or read-only for them by their field
  access, the open step of the record's case, or the form's own rules (visibleIf, readOnlyIf, a container's condition)
  in the state the transition leaves the record in (the stored data with the target status); its `screen` and `require`
  leave out the fields the person may not fill in that state, and a transition whose required field the record leaves
  empty and the person may not fill there is not offered; the board query gets `workflow: { field,
  initial, statuses, moves }` and every card `transitions`; the PATCH answer's record its new `transitions`. `moves`
  (`RecordWorkflow.Evaluator.Targets`) maps each status to the statuses its records may go to for this person as a
  whole column: the targets of the transitions out of it they could take on some record (one that names only
  principals they are not among is left out; the record's people fields, conditions and required fields are decided on
  each record); all empty when they may not edit the form's records, its workspace is archived, or the status field is
  hidden or read-only for them.
- **Actions after a transition** reuse the automation actions: on publish each transition with actions becomes a
  rule of the form (`auto.rules.workflow_transition`, trigger «تغییر وضعیت» of the field from the statuses it leaves
  to its target, run as the publisher, in the publishing transaction): one history row per transition, so the outbox
  runs them once. The rules page shows them read-only (`workflowTransition`; changing, switching off or deleting one
  is refused: they change in the designer and with the next publish); a transition that loses its actions loses its
  rule. They follow the automation switch and the rules' own limits; a webhook's secret header is not kept in a form
  schema (refused — a keyed webhook is an ordinary rule). A record saved before the workflow existed — without a
  status, or with an option the field no longer has — reads as the initial one: the history row of its first
  transition keeps the stored `from` and names the status it left beside it (`fromStatus`), which status triggers
  read (`TriggerMatch`), so the actions after the transition run for it as for any record.
- **Screens** (web `modules/forms/workflow`, pure logic in `model.ts` with its tests): the designer's «گردش کار» tab
  (`WorkflowEditor`, full width) chooses the status field and the initial status (the field's default follows it), sets
  each status's category and colour, lists the transitions (order = order of the buttons) and draws the state diagram
  (`layoutDiagram`: a column per category from right to left, a curved arrow per source, a transition from any status as
  an arrow from above; a transition's name opens it). A transition's drawer edits its title, id, sources, target, who
  (principals and people fields), condition (ConditionBuilder and RQL text), required fields, the fields of its screen
  («صفحهٔ گذار») and actions (the automation action editor, without a secret header). The designer's checks (`checkWorkflow`, key `workflow`) mirror
  the server's linter; a renamed field stays referenced (`renameField`) and saving drops the statuses of options the
  field no longer has (`syncWorkflow`). The record page shows the status as a coloured tag and a button per transition
  the person may take (`TransitionButtons`: the first three, the rest under «گذارهای دیگر»): one PATCH with the status
  and what its screen filled or changed, at the version shown — the transition's screen and the required fields the
  record leaves empty are shown first (`screenOf`, `TransitionScreen`; the required ones checked), a refusal shows the
  server's Persian reason, a record changed meanwhile loads again. The status field is read-only in
  the record's edit form and in a new record's form, which shows the initial status (`workflowView`); values filled
  from a document leave it out.
- **The board as the workflow** (web `views/board.ts` `moveTransition`/`canMove`, `BoardView`): a new board of a form
  with a workflow opens on its status field (`defaultOptions`); its columns are the statuses with their colours
  («بدون مقدار» only while records saved before the workflow are in it). A move that changes the status — a column of
  the status field, or a lane of it — is a transition: a card goes only where a transition it offers leads (other
  cells refuse the drop and are dimmed, the card's «انتقال به» names each move by its transition, Alt+←/→ passes over
  the statuses it cannot reach), never to an empty status; a record without a status moves as the initial status and
  may be given it. A transition with a screen, or whose required fields the card leaves empty, shows them first (the
  record page's `TransitionScreen`) and what is filled there goes with the move's PATCH. A moved card offers its next transitions once the server's
  answer brings them. Chosen cards move each along its own transitions (the menu lists the statuses some chosen card
  may reach); a whole column moves to the statuses `moves` lists, every record decided again by the bulk change (the
  refusals in its report, in Persian). The server refuses the same moves on every path.

---

**Integration order:** B's parser is used by A (search box, saved views) and C (conditions). Each part works without
the others (A and C accept Condition JSON; B's component is optional in A's page) so the parts can be built in
parallel and wired together at merge.
