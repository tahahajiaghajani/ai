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
- **Links** (`forms.record_links`): relates to / blocks / is blocked by / duplicates / parent–child between records
  of any forms; the other end is shown only when readable (otherwise «رکورد محرمانه» without title or number).
- **Activity stream** on the record page: history, comments, links, automation runs and process steps of the
  record's case, merged by time, filterable.
- **Acceptance:** a watcher gets one notification for three quick edits; a mention of an outsider is refused; a link to
  a record the viewer cannot read never shows its title.

## E. Bulk changes — owner: forms
Server `Modules/Forms/Services/BulkOps.cs` (the job `forms.bulk`, engine lane), `Services/Collaboration.Bulk.cs` (the
watchers' notifications), endpoints in `Modules/Forms/BulkEndpoints.cs`, migrations `0150_forms_bulk.sql`
(`forms.bulk_ops`, `forms.bulk_items`) and `0151_forms_bulk_notice.sql` (`forms.bulk_follow_ups`); web `web/src/modules/forms/bulk/**`, the selection of `RecordsPage.tsx` and the
several cards of `views/BoardView.tsx`; tests `tests/Raval.Tests/Forms/BulkTests.cs`.

- **What:** `POST /api/forms/{id}/records/bulk` `{ action, records | query, set?, comment? }` — `set` (fields, `$status`, or
  `$owner` alone, as the PATCH of one record takes them), `comment`, `watch`, `unwatch`, `delete` — on records chosen one by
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

---

**Integration order:** B's parser is used by A (search box, saved views) and C (conditions). Each part works without
the others (A and C accept Condition JSON; B's component is optional in A's page) so the parts can be built in
parallel and wired together at merge.
