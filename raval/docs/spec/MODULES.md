# Raval modules — ownership, contracts and acceptance

The platform core (`server/src/Raval.Server/Core`, `App`, `Modules/Workspaces`, `web/src/app`, `web/src/lib`,
`web/src/components`) is shared. Each feature module below owns its folders; it may **use** core and the
contracts of other modules but must not edit files it does not own. Migration numbers follow the ranges in
`CLAUDE.md`. Every module ships server tests (`server/tests/Raval.Tests/<Module>/`) that use `TestApp`
(in-memory server on a fresh database, `FakeAiGateway`) or `TestDb`.

Base tables of every module already exist (`Migrations/0003_content.sql`); a module adds columns/tables in its
own migration files. Persian UI text everywhere; English code and comments.

---

## 0. Workspaces — core
Server `Modules/Workspaces/**`, web `web/src/modules/workspaces/**`, tests `tests/Raval.Tests/Workspaces/`.

- Created by holders of `create_workspaces` (the creator gets full control). «تنظیمات» on the workspace page
  (`manage_workspace`) changes the name and description (`PUT /api/workspaces/{id}`, trimmed, the securable renamed,
  audited `workspace.updated`; the key stays: another one is refused, 422 on `key`) and archives or restores the workspace after a confirmation
  (`POST /api/workspaces/{id}/archive[?restore=true]`: idempotent, answers `archivedAt`, audited
  `workspace.archived` / `workspace.restored`). The list has a «بایگانی‌شده» filter (`GET /api/workspaces?archived=true`).
- **An archived workspace is frozen until it is restored** (`WorkspaceGuard`): writes into its forms, records,
  processes and document libraries are refused with 409 `workspace_archived` and a Persian message naming it — records (save, PATCH, delete,
  restore, owner, Excel/CSV import and its preview), record comments (written, edited, deleted), the files attached to a
  record (added or removed), links (from either end), form design and
  publishing, process design, publishing and archiving, decision tables, case comments and files, case starts by
  hand, by message or signal (the archived workspace's processes are not candidates), by timer and by automation, and
  in its libraries uploads (refused before the file is read; a file sent through `POST /api/documents` names the
  refusal on its line), new versions, check-out and check-in, publishing and approval, metadata, moves, summaries,
  deletes, version restore and removal, folders, the recycle bin (restore, purge), library settings and removal, and
  new libraries (`LibraryService.RequireWritable`).
  What is the reader's own stays open: saved views, watching a record, permissions (`PermissionsPanel`); re-indexing
  a library or a document and the recycle bin's retention purge (`docs.purge`) keep running.
  Each write asks inside its own transaction (`FormStore.RequireWritable(form, tx)`, `WorkspaceGuard.RequireWritable(tx, ids)`:
  the workspace row key-share locked until it commits; archiving takes it for update, so an archive waits for the writes
  in flight). Its content stays readable at its address and in lists scoped to it (`?workspaceId=`; the record page
  answers `form.archived` and no edit, delete or comment rights, list items `editable: false`, form summaries
  `workspaceArchived`, decision tables `canEdit: false`); global lists — workspaces, `/api/forms`, `/api/forms/mine`,
  `/api/processes`, startable processes, `/api/decisions`, `/api/libraries` — leave it out.
- Archiving is refused (409 `in_use`) while cases of its processes are active or suspended, and while cases of other
  workspaces' processes that work with its forms are (a form key is unique across workspaces: their version shows one
  at a start or a step or saves records in one, their case record is in one, or an open step shows one). While it is archived a
  timer start's occurrences pass without a case (the next one stays queued, so the timer starts cases again once it is
  restored), a call activity of another workspace's process into one of its processes stops as an incident (retried
  after the restore), automation runs are skipped with `workspace_archived` and a schedule's occurrence passes with
  the reason on the rule (`last_error`); its rules are not created, changed, switched or deleted.
- Not covered yet: the documents pages still offer their write actions in an archived workspace (the server refuses
  them; the permission codes they read are not trimmed), new reports in an
  archived workspace are refused as «not found» (`Reports/Saved.cs`), and a case another workspace's process starts
  after the archive still reaches the archived workspace's forms (the step is refused with `workspace_archived`, a record
  task stops as an incident) until it is restored.

---

## 1. Forms & lists — owner: forms
Server `Modules/Forms/**`, web `web/src/modules/forms/**` **and** the shared form files
`web/src/components/forms/**` (schema, renderer — other modules only import them), tests `tests/Raval.Tests/Forms/`.
Migrations `01xx`.

Implements `IFormRecords` (`Core/Forms/FormContracts.cs`) and registers it as a singleton/scoped service.

- **Designer:** drag & drop palette of every field type in `schema.ts` (`FIELD_TYPE_LABELS`) and containers
  (section, columns, tabs), property panel per field (label, key, required, default, placeholder, help, options,
  validation incl. min/max/length/pattern/expression, `visibleIf`/`requiredIf`/`readOnlyIf`/`calc` with syntax
  check, sensitive + mask, field access by principal, unique, indexed, width), live preview, JSON view,
  versions (draft → publish creates `forms.form_versions`; records keep their version), form settings
  (numbering prefix + Jalali-year reset, title template, drafts, item-level read/edit = SharePoint's "own items").
  Static HTML («متن ثابت») keeps only an allowlist (a few formatting tags without attributes, links to http(s),
  mailto or the app's own paths that open in a new tab; scripts, styles and embedded content dropped with their
  content, any other tag unwrapped): the server cleans it when a schema is created, saved, restored and published
  and serves older versions cleaned (`Model/StaticHtml.cs`); the browser cleans it again before it shows it
  (`sanitizeHtml` in `FormRenderer.tsx`, the same lists).
- **AI:** "generate a form from a Persian description" (LLM → schema JSON constrained by a JSON schema, then
  validated and normalised server-side; suggest validators from field names, e.g. «کد ملی» → nationalCode),
  "fill from document" (upload a PDF/DOCX/image text → LLM extracts values for the form's fields; sensitive
  fields excluded), "suggest values" from history (most frequent values, no LLM). All AI features degrade.
- **Records (lists):** create/read/update/delete with optimistic concurrency (`version`), numbering
  (`core.counters`, row-locked), history (`forms.record_history`, per-field from/to), comments, files
  (`forms.record_files` + an `IBlobAccess`), item-level unique permissions (securable per record, PermissionsPanel),
  row-level security from `AccessService.Rows` + item-level setting, sensitive-field masking without the
  `ViewSensitive` permission, server validation identical to `validateForm` plus validators of Iranian types,
  unique checks, read-only/hidden fields dropped from input, calc recomputed on the server.
- **Lookups as relations** (`Services/RecordStore.Lookups.cs`): a lookup holds `{value, label, recordId}` of a
  record of its source form, or with `multiple` a list of them (filtered by RQL as a multi-select; neither unique,
  indexed, a board column nor a group). The server reads the chosen record **as the person saving may read it** —
  the options they may choose (`SourceOptions`), that record's version, permissions and field access
  (`RecordSecurity.ForReader`): `fill` {target: sourceField} of a lookup of one record copies its values into fields
  of this form (read-only there, as a calculation; a value the person reads masked is withheld and left empty, never
  the mask; a sensitive source fills only a sensitive field; a field hidden from anyone is never copied — the linter
  refuses these at publish), and `lookupValue(field, 'column')` (both evaluators) reads a column the server took with
  the choice (`fields` in the value: never a sensitive or hidden one; the column is written as text, so the server
  knows it). Records chosen before keep what was taken then; only new choices are read — with the values the record
  will hold (`PickQueries` on the derived data): the field a lookup `dependsOn` as filled or calculated, and as kept
  when the person may not change it (read again after the save restores it), so the record a lookup fills from is the
  one it stores; a value that resolves to another record by the time the save checks it (one changed meanwhile) is
  refused. `GET /api/forms/{id}/pick/{field}?value=&depends=&version=`
  answers what the save will take (the form shows it before saving). The record page's «رکوردهای مرتبط»
  (`GET /api/forms/{id}/records/{rid}/related?form=&field=&page=&pageSize=`) lists, per form and lookup field, the
  records that point to a record through `RecordQuery` (`ListQuery.Refers`: the records list's own trimming — row
  filters, hidden and sensitive fields, versions) on the GIN index `forms.lookup_refs(data)` (migration 0160).
- **Rules over other records and systems** (`Services/RecordStore.Rules.cs`), run when a record is saved other than as a
  draft (`SaveCore`: API, imports, process engine, automation, board moves, restore from the recycle bin) and by
  `POST /api/forms/{id}/validate`, once the record itself is valid; drafts are neither checked nor counted. An error
  without a field of its own is keyed `_` (the form shows it above its fields).
  - *Uniqueness:* a `unique` field may add `uniqueWith: [keys]` (the combination is unique; an empty partner is a value of
    it too), `uniqueWhere` (a condition: unique only among the records it holds for, and only when it holds for this one —
    the same SQL decides both) and `uniqueMessage`; a value (combination) is checked under an advisory lock.
  - *Named checks* (`settings.checks[]`: `key, label, form?, where (RQL), match [{field, value}], min?, max?, message,
    field?`): an RQL count of the live records of `form` (this form when empty, the record itself left out) that are not
    drafts, match `where` and hold this record's values in their `match` fields; outside `min..max` (at most 0 when neither is
    given — «no open request for this customer») the save is refused with the check's own Persian message. The count is
    the form's rule (it reads every record, like uniqueness) and answers only that message — never a count or a record —
    and it never reads a field sensitive in any version or hidden from anyone in the counted form: the linter refuses
    them, and a check that comes to need one (or whose form is gone) refuses saving with a message naming it. Publishing
    a new or changed check — over another form or this one — needs reading every record it counts
    (`RecordSecurity.ReadsEvery`): `ViewItems` on that form without a row filter, not «own records only» (unless
    ManageLists), and every record of it with unique permissions; the refusal names that form (its 403 offers «درخواست
    دسترسی»). Checks published unchanged are not asked again.
  - *Inquiries* (`settings.inquiries[]`: `key, label, connection, method GET|POST, path, body?, okIf, message, field?,
    timeoutSeconds 1–30 (10), onError block|allow`): a request through a process connection (`Modules/Process/Connectors/
    FormInquiries.cs` behind `IFormInquiries`: its base URL, credentials, allowed hosts; `{{field}}` sends a value,
    `{{secret.x}}` a secret of the connection) whose answer must satisfy `okIf` (an expression over `response`
    {status, headers, body} and the fields). Made by every save of a person — through the API (a full edit, a PATCH:
    inline edits, board, calendar and timeline moves, bulk changes), /validate, an import and its check, a process's
    start and task forms — outside any database transaction (`FormInquiryRun` in `RecordSaveOptions.Inquiries`: the save
    throws `FormInquiriesDue` for the due ones, the caller's transaction rolls back, `FormInquiryRun.Attempts` makes them
    at once, each within its time limit, and runs the transaction again with the outcomes; an import passes over its rows,
    makes the inquiries of the rows that need them — 4 rows at once, for at most 2 minutes, a row not reached failing with
    «استعلام «…» در این بار ورود انجام نشد؛ این ردیف را دوباره وارد کنید» — and passes again), when the record is
    submitted for the first time or a field it sends or compares its answer with changed (an outcome answers for those
    values only). A person's save on a path that cannot make one (automation run as its author: its transaction holds the
    record) is refused with «این تغییر استعلام «…» لازم دارد؛ از صفحهٔ رکورد ثبت کنید» on the inquiry's field — nothing
    is stored that an inquiry was not asked about; the system's own saves (service tasks, automation run as the system)
    make none. Every call is audited `record.inquiry` (inquiry, connection, mode save|validate|import|import-check|process,
    outcome, status, code, ms and the fields sent by name — never the values). Publishing a changed inquiry needs
    `DesignProcess` on its connection (a refusal is audited `form.connection_refused`).
  - A check without saving (/validate) gives no answer that reads a value sensitive for the person (no oracle on it).
- **Views:** saved list views (columns, ConditionBuilder filter, sort, group by, page size; personal/shared),
  full-text search (`search` tsvector via `core.fa_tsv`), Excel export (ClosedXML, respects permissions and
  masking, audited) and Excel/CSV import with a column-mapping step and per-row errors, print view. The import
  names people by id, username, employee number or a name no one else has; units by id, code, path («منطقه/واحد»
  or the whole path) or a unique name; groups by id or name: a name that fits several (or none) fails its row with
  a message on that field, never picks one of them.
- **Indexes:** fields marked `indexed` get an expression index (`create index concurrently if not exists … on
  forms.records ((data->>'key')) where form_id = '…'`) created by a job on publish.
- **API** (`/api/forms`): forms CRUD + publish + versions, `GET /api/forms/{id}/schema?version=`,
  records `/api/forms/{id}/records` (list with `filter` condition JSON, `q`, `sort`, `page`), record CRUD,
  history, comments, export, import, ai/generate, ai/extract.
- **Web:** workspace tab «فرم‌ها و فهرست‌ها», designer page, form fill page (`/forms/:key/new`), records list page
  with views, record page (data, history, comments, permissions), nav item «فرم‌های من» (work).

## 2. Process engine & Kartable — owner: process
Server `Modules/Process/**`, web `web/src/modules/process/**`, tests `tests/Raval.Tests/Process/`.
Migrations `02xx`. Uses `IFormRecords` for task forms (mock it in tests until merged) and `FormRenderer`.

- **Modeling:** bpmn-js modeler (keep the bpmn.io watermark — its licence requires it) with a moddle
  extension `raval` (namespace `http://raval.ir/bpmn`) and an own RTL properties panel (AntD) for: user task
  (form key + version binding, per-step **field-state matrix** hidden/readonly/editable/required, assignment
  rule, candidate users/groups/units/roles, deadline and goal, reminders, escalation levels, allowed
  actions), service tasks (connectors below), script task (Jint), business-rule task (decision table key),
  gateways conditions (expression or ConditionBuilder), timers (ISO 8601 durations/dates, Jalali cron),
  messages/signals, call activity (process key + version binding latest/fixed), multi-instance
  (collection, element variable, completion condition, parallel/sequential; the condition also reads `results` —
  every vote so far as {index, item (the collection's item at the vote's place, with or without an element variable),
  outcome, by, onBehalfOf, comment, at} — and `result`, the vote just cast), and
  a **committee** on a user task (`committee` {members picked or a collection expression, chair = a member's id or an
  expression, quorum = approvals needed (default more than half), chairMustApprove, vetoOutcome, approveOutcome
  `approve`, rejectOutcome `reject`}; the panel writes the parallel multi-instance, element variable `member`, the
  per-member assignment {rule variable} and `votes`). The vote ends as soon as it is decided (the chair's veto, enough
  approvals with the chair's when required, or approval out of reach); the decision is the step's `outcome` (and
  `tasks.<step>` {outcome, approved, reason, minutes}), the minutes («صورتجلسه», `bpm.committee_minutes`: the rule,
  every member's vote, comment and time, who voted for whom, the members who did not vote) are kept with the case
  and printed from the case page (`/instances/:id/minutes/:mid`), the history shows `committee_decision` and the audit
  `process.committee_decided`. A committee whose chair is not a member, with no members, more approvals needed than
  members or one person listed twice raises a `committee` incident; the linter checks the same where it can. **One
  person, one vote:** the person of each member's place is kept with the vote (loop `people`); a member's vote is never
  routed to someone who has another vote in the committee (another member, whoever holds another member's open vote or
  cast one) — an out-of-office deputy who has one is passed over and the vote stays with the member, noted; any other
  such route (the rule, maker-checker's manager) raises a `committee` incident on that vote. Casting a second vote, or a
  member's vote as another member's deputy, is refused (403 `committee_vote`, audited outside the rolled-back
  transaction as `process.committee_vote_refused`; the task page shows why and offers nothing), and so is claiming,
  forwarding, delegating or reassigning a member's vote to such a person. The decision counts people, not tasks: of one
  person's votes only the first counts (the minutes mark the others `counted: false`). A **simple designer** too:
  a linear approval chain (steps + approvers + conditions) that generates BPMN with auto layout.
  **Lint** before publish: dead ends, missing default flow, user task without assignment, service task without
  error path, timer-less long waits, unknown forms/decisions, maker-checker conflicts.
- **Engine:** BPMN 2.0 executable subset — start (none, timer, message), end (none, terminate, error, message),
  user/manual/service/script/send/receive/business-rule tasks, exclusive/parallel/inclusive/event-based
  gateways, intermediate catch/throw (timer, message, signal), boundary events (timer interrupting and
  non-interrupting for SLA/escalation, error, message), embedded sub-process, call activity, multi-instance.
  Tokens in `bpm.tokens`, one instance row lock per step (`select … for update`), synchronous continuation
  until wait states inside the request's transaction; async continuations/timers/retries through jobs
  (lane `engine`); incidents for failed service tasks with retry from the UI; every node logged in
  `bpm.activity_log` (process mining reads it). Process versions: publish parses + validates the XML into
  `process_versions.model`; running instances stay on their version; instance migration to a newer version
  (node mapping, audited, needs `ManageInstances`). A signal a process throws (job `bpm.signal`) starts each
  process with a matching signal start once: each start is recorded in the job's payload (`started`) in its own
  transaction, one that cannot start does not keep the others from starting, and the job's retries start only those.
- **Connectors (service task):** HTTP/REST (method, URL template, headers, JSON body template, response
  mapping, timeout, retry), SOAP (envelope template + XPath mapping — banks' ESBs are SOAP), email,
  notification, create/update form record, AI task (prompt template over variables → variable, with JSON
  schema; autonomy levels suggest/act), set variables, DMN decision.
- **Connections («اتصال‌های سرویس», `bpm.connections`, `/api/process-connections`, page `/process-connections`):**
  credentials of REST/SOAP calls never live in a model (draft, published version, downloaded BPMN, API answer).
  A connection is named (`connector.connection` in `raval:config`) and holds a base URL and what is sent to it:
  basic or bearer authentication, secret headers (X-Api-Key …), secret values a request reads as
  `{{secret.name}}` (URL, headers, JSON body, SOAP envelope — escaped like any value), a client certificate
  (PFX, TLS client authentication, presented only to the base host) and an optional pinned SHA-256 server
  certificate. Secrets are encrypted with the server's secret protection, answered as the mask `••••••••`
  (sent back unchanged it keeps the stored value) and kept only for the scheme, host and port they were
  typed for: moving the base URL elsewhere needs every secret typed again. A call through a connection
  goes only under its base URL (an absolute URL elsewhere is refused at run time and by the linter's
  `connection_url`); a redirect to another host drops the connection's headers; the connector allow-list
  still applies. Integration administrators (`integrations`) create, change and delete connections (a
  connection still used by a non-deleted process is not deleted); a designer puts one in a model only with
  «طراحی فرایند» on the connection (its own ACL; the creator gets Full Control) — checked when a draft
  changes or adds a call through it and for every call at publish, refusals audited
  (`process.connection_refused`). Saving or publishing a model with a credential typed into it (a credential
  header — Authorization, Cookie, X-Api-Key and any client «…-Key» such as Ocp-Apim-Subscription-Key or
  x-functions-key, not Idempotency-Key — with literal text, user:password in the URL, a password/token/apiKey/
  pin query parameter, envelope element (CDATA and comments included) or JSON body property with a literal
  value, a bare number too) is refused (422 `inline_secret`). At such a place only a placeholder that reads a
  value is fine — a variable path (`Bearer {{loginToken}}`), `{{secret.name}}` or `{{toNumber(secret.name)}}`;
  any other placeholder expression (`{{'eyJ…'}}`, `{{'Bearer ' + t}}`) is text written into the model, the
  request's structure is read around placeholders, never inside one, and a name a placeholder writes
  (`?{{'apikey'}}=…`) is read as a credential's name. At start-up the server moves credentials found in stored
  models into connections (one per destination and set of credentials, found again by fingerprint; the
  literal — also a constant written inside a placeholder — becomes `{{secret.name}}`, a JSON number
  `{{toNumber(secret.name)}}`, a URL's user:password becomes basic authentication) and rewrites the
  draft, every version's XML and its parsed model; a task whose host comes from case variables
  (`host_from_variables`) or whose credential a placeholder computes from case values (`computed_credential`)
  is left as it is and reported once (`process.connection_move_skipped`); moved connections are usable by system
  administrators until their use is granted.
- **Decision tables (DMN):** editor + evaluator, hit policies UNIQUE, FIRST, PRIORITY, ANY, COLLECT (+ sum/min/
  max/count), RULE ORDER; input expressions and FEEL-like unary tests mapped to the condition language
  (`< 1000`, `[1..5]`, `"a","b"`, `-`); amount-based authority matrix example. Drafts (migration 0252): saving keeps
  an edit as the table's draft (`PUT /api/decisions/{id}` answers the published `version` and `draft`; rules equal to
  the published ones leave none; `DELETE /api/decisions/{id}/draft` drops it; name and description apply at once), and
  publishing it (`POST /api/decisions/{id}/publish`, with a note or the draft's; 409 `no_draft` without one; audited
  `decision.published`) makes it the table's next version, immutable in `bpm.decision_versions` (who drafted it, who
  published it). A table's `version` and `definition` are always the published ones — what a process version is
  pinned to and what `POST /api/decisions/{id}/test` evaluates — so an edit reaches no process until the table is
  published, and then only process versions published after it; the editor works on the draft («پیش‌نویس
  منتشرنشده», «انتشار», «دور انداختن پیش‌نویس») and the list marks tables with one (`hasDraft`). A process's lint
  and publish warnings name what the publish takes: `decision_changed` (a table at another version than the process's
  current version decides with, or another table under the key) and `decision_draft` (a draft left out). The approval
  a table publish should wait for (deployment governance) is not built: a designer of the workspace publishes.
  Governance (migration 0251): a table key belongs to a workspace (unique there, the
  same key elsewhere is another table) and a model's keys resolve in its process's workspace (lint
  `unknown_decision`, the designer's picker asks `/api/processes/reference?workspaceId=`); publishing a process
  version pins each table it names at its published version then (`bpm.process_decisions`, listed in the
  `process.published` audit), and the engine decides only with the pinned version — a published table version reaches
  process versions published afterwards, never a running case (case migration to another version takes that version's
  pins; versions published before 0251 were pinned to the table's version at the upgrade, and one whose table was
  gone then is pinned to the table of that key — of its workspace first — when it first decides once the table is
  back). Each decision records
  on its step (`bpm.activity_log.data.decision`, shown in the case history) the table, its version, the hit
  policy and the matched rules (numbered from 1) — never input or output values. The table page lists the
  process versions deciding with it (`usedBy`, trimmed like the process list). Deleting a table the current version
  of a live process decides with is refused (409 `in_use`, naming the processes as `usedBy` does and only counting
  those the person may not see); otherwise it is soft-deleted (gone from lists, pickers and new models, key
  free again) and kept with its versions for the older process versions pinned to it (`keptFor`); the database
  refuses to remove a pinned table version.
- **Kartable (Persian inbox):** folders current (assigned or claimable by me/my groups/units/roles), follow-up
  (cases I started or forwarded), done, drafts, group queues; actions on a task: complete with outcome
  (approve/reject/custom), claim/unclaim, **forward/refer** with a margin note kept in history, CC
  (informational copy), **return** with reason to the previous step, the initiator, or any earlier completed step
  of the case's path (same scope, not a multi-instance step, before this step on the process's way forward — not a
  side path's step such as a timer's reminder, not a later step a rework loop's earlier round did
  (`ProcessModel.Precedes`) — and not into a parallel branch that has joined since; to the person who did it
  there; the previous step is refused, not skipped, when it is not such a step; neither goes back while another
  branch runs beside the task or waits for it at the join (`EngineRun.CanGoBack`), and one instance of a
  multi-instance step returns nowhere — the task page offers only the returns the engine takes), «در انتظار اطلاعات» that pauses
  the SLA, add comment/attachments, delegate.
  Delegation (`iam.delegations`) honoured in candidate resolution; audit "done by X on behalf of Y".
  **Maker-checker:** the initiator (and anyone who did an earlier step marked exclusive) cannot complete an
  approval step when `SecuritySettings.MakerChecker` is on.
- **Banking acts:** **initial («پاراف») and signature («امضا»)** of the task's holder, recorded in the task's
  actions with the person, the time, the step and the seal of the case data they read (the saved form data as
  they may read it, without their unsent draft, and the case's files): an HMAC-SHA-256 under a key derived from the
  installation's master key, so the seal shown in the history and on the printout to people who read a value
  masked gives nothing of it away (nobody can recompute it off the server); refused when the case changed
  after the page was read (`seal_changed`) or the same act over the same seal exists (`already_sealed`). A
  signature re-checks the person: the one-time code of their two-step sign-in, else their password (failures
  count toward the account's lockout). **Bulk** complete (one outcome the selected steps share), forward (one
  receiver and margin note) and initial over up to 100 selected tasks, each through the same engine call and
  checks as the single action, with a result per task (`process.tasks_bulk` audits the whole). **Recall** of a
  forward while its receiver (or a member of the queue it went to) has not opened, acted on (a bulk initial too)
  or claimed it, nor read the case (its page, printout or summary) or written in it (`bpm.tasks.opened_at`,
  `ProcessEngine.MarkCaseOpened`), back to the holder it replaced; a receiver the forward brought into the case
  leaves it (unless another step of it is or was theirs) and is told with a link to their kartable. **Printable case file**: letterhead, Jalali dates, the
  step's form, the steps, initials and signatures with their seals, the history and the files; every opening
  is audited (`process.case_printed`).
- **SLA risk where the work is done:** each open task of the current and group folders, and the task page, carries
  the analytics module's prediction (`ITaskRisks`, under the person's process scope): the level, the probability of
  missing the due time, the probable finish and its basis (the step's or the process's history, else the share of
  the working budget spent). `risk=high` keeps the tasks predicted to miss their due time (high risk or past it),
  `sort=risk` puts the riskiest first (past due, then the likeliest; at most 2000 tasks of a folder are read for
  either, else 503 `risk_unavailable` without the analytics module). The first time a held task turns high-risk
  (its due time still ahead) a job every 15 minutes (`analytics.sla-risk.alerts`, lane `reports`) tells its holder
  and the holder's manager (`task.sla_risk`, once per task: `bpm.task_risk_alerts`); the manager only when they
  may read the case. A task waiting in a queue is told to whoever takes it, if it is still at high risk then.
- **Incidents across cases («خطاها»):** `GET /api/incidents` lists the incidents of the cases a person monitors
  (`MonitorInstances` on the process with its row filters, or on a case with unique permissions), filtered by process,
  step (of the chosen process), kind, age (`olderThanHours`), status (open, resolved, all) and a search over the case's
  number and title and the error; the filters offer the processes of the incidents the person monitors and the steps and
  kinds of the chosen process, each with its count. `POST /api/incidents/retry` and
  `/api/incidents/cancel` (a reason required; each case cancelled once, and only for an incident still unresolved, checked
  in the cancel's transaction: a stale selection never cancels a case that went on) take up to 100 selected incidents, each through
  the engine call of the case page (`ManageInstances` on its case), with a result per incident; `process.incidents_bulk`
  audits the whole. `incidents=true` on `/api/instances` keeps the cases with an unresolved incident. A raised incident
  queues its process's notice (`bpm.incident-notice`, lane `engine`, one per process; `bpm.incident-notice-sweep` every
  half hour queues what that missed): the people granted `MonitorInstances` on the process hear of the new incidents of
  the cases they monitor (`process.incident`) — every monitor is weighed (up to 1000) before the notice is limited to 50
  of those who monitor a case of them, the ones granted only some cases (a branch's monitor) first —, at most once every half hour per process
  (`bpm.incident_notices`), each incident once (`bpm.incidents.noticed_at`), with the count and the latest case and
  step — never the error text, which may go out by email or SMS.
- **Assignment rules** (`Engine/Assignment.cs`, editor `designer/editors.tsx`): user, candidates (users, groups,
  units, roles in units — units and roles in units **with their sub-units** on request, written out on the task),
  initiator, **role in a unit** (`roleInUnit` {roleId, unitFrom initiator | variable | fixed | expression,
  unitVariable/unitId/unitExpression, unitKind = the nearest unit of that kind at or above, includeSubUnits,
  pick queue | leastLoaded}; `initiatorRole` is the older spelling with the unit from the initiator) — «رئیس
  شعبهٔ آغازگر» and «رئیس شعبه‌ای که در فرم انتخاب شده», the **head of a unit** (`unitManager` with the same
  unit sources; {unitId} alone is a fixed unit, no climbing when the unit has no manager), direct manager of the
  initiator / of the previous performer, manager chain up N levels, expression or variable naming **people,
  groups, units or roles** (an id, a username, `group:نام`, `unit:کد`, `role:کد` or `role:کد@کد-واحد`, a picker's
  {type, id}, or a list of them), lane default, round-robin, least-loaded, **skill** ({skills: [{skillId,
  minLevel 1–5}], optional pool of principals, pick leastLoaded | queue}; skills in `iam.skills`/`iam.user_skills`,
  kept on «مهارت‌ها و ظرفیت» `/admin/skills`), same as step X. Round-robin, least-loaded and the skill rule pick
  among the people **available now**: not away (an active out-of-office delegation covering the process), on
  duty (their own working days/hours from `iam.work_profiles`, else the business calendar; a start after the end
  is a shift past midnight) and under their capacity (open tasks) — each filter only when it leaves someone.
  Least-loaded weighs each open task by priority (−2…4 → ×½…×2), ½ while it waits for information, +1 when
  overdue and +½ when due within a day; fewer tasks, then the stronger skill break ties. A rule that finds
  nobody raises an assignment incident naming what is missing.
- **Business calendar & SLA:** working days/hours (`CalendarSettings`) and holidays (`core.holidays`) for due
  dates in working time; SLA status on tasks/instances (on_track / at_risk / breached), reminders and
  escalations through jobs (`bpm.sla`), notifications: a task's at-risk, overdue and reminder notices go to its
  assignee, else to its whole queue (its candidate users and the members of its groups, units and roles, at most
  `LivePushLimit`, without the people maker-checker keeps from it). A step's `due` and the case's `settings.due`
  (`EngineRun.DueAndWarn`, editor `designer/sla.tsx`) take the **deadline** from a decision table
  (`decisionKey`; its `decisionOutput` column, else `deadline`/`due`, else a one-output table's value — the table of
  the process's workspace at the version the process version pinned, as a business rule task's: a model's due tables
  are pinned at publish, one the settings name at its first use, and never another workspace's), else an
  `expression` over the variables (a plain path such as `promisedAt` reads the variable, missing = no value),
  else the fixed `duration` (also the fallback when the table or the expression gives nothing). A value is an
  ISO duration, a date or date-time (ISO = Tehran's wall clock, or Jalali `۱۴۰۵/۰۸/۲۰ ۱۲:۰۰`), a number of days
  (rounded up, ≤ 0 = now) or {deadline, goal}; durations count working time unless `businessTime: false`. The
  **goal** (at risk) is that value's `goal`, else `goal` after the start, else `warnBefore` before the deadline,
  else 80% of the time, and never after the deadline. A value that is no deadline raises an incident on the step
  (kind `sla`, `expression` or `decision`) and refuses a person's start of the case (422 `sla`); an event's start
  (a timer, a signal, a message a process threw — `StartInput.Unattended`) has nobody to refuse, so the case starts on
  the fixed `duration` (no deadline without one) with an incident of the case itself (kind `sla`, no token; retrying
  it closes it) — a timer's cycle goes on and the message is not lost. The linter and saving the process settings
  check the sources. **Escalation levels** (`escalations[]`; the older single `escalation` is
  still read): {label, on goal | deadline | pastDeadline (`after` past the deadline, then every `repeat`, `times`
  in all, 1–100) | start (`after` from the task's start; a row without `on` is start when it has `after`, else
  deadline), action notify | reassign, to = an assignment rule (empty = the holder's manager, honouring their
  delegation)}; a role, group or unit target notifies every holder and reassign hands the task to that queue
  (only the first round reassigns). Whom a level only notifies becomes a participant of the case (role `escalation`),
  so the notice's link opens the task (read-only) and its case. Passing the goal and the deadline is recorded once each as task action
  `sla_goal`/`sla_deadline` (task id null for the case's own) with audits `process.task_goal_passed`,
  `process.task_deadline_passed`, `process.instance_goal_passed`, `process.instance_deadline_passed`; each level
  as action `escalate` {level, label, on, round, action, targetName, reached} with audit `process.task_escalated`,
  shown with its label in the case's history; `escalation_level` keeps the highest level reached. «در انتظار
  اطلاعات» parks the task's jobs and the answer moves the goal, the deadline, the reminders and the levels by the
  paused time; a suspended case's jobs are parked too and what came due fires when it is resumed.
- **Numbering:** case numbers with Jalali year (`core.counters`).
- **AI:** generate a process from a Persian description (LLM → simplified JSON model → validated → BPMN XML
  with DI auto-layout, never auto-published), suggest the next assignee, summarise a case's history for the
  task page (only the case data the requester may read, never a sensitive field). A case's data is read through the
  forms of every case of its call tree (a call activity hands the variables both ways): their sensitive and hidden
  fields hold in each case, also after such a form is deleted, for summaries and AI service tasks alike.
- **API** (`/api/processes`, `/api/tasks`, `/api/instances`, `/api/incidents`, `/api/decisions`): definitions CRUD, draft XML save,
  lint, publish, versions, start (with start form), instances list/detail (diagram highlight data, variables,
  history, tasks, incidents, committee minutes; `GET /api/instances/{id}/minutes/{minutesId}` for those who may see
  the case), cancel/suspend/resume/migrate/retry, kartable folders, task detail (form schema +
  field states + data, the seal, how a signature is confirmed, the steps it may return to, the SLA risk), task actions
  (`/api/tasks/{id}/paraf|sign|recall`, `/api/tasks/bulk`), the case file (`/api/instances/{id}/print`),
  the incidents across cases with bulk retry and cancel (`/api/incidents`), decisions CRUD + test. The case page gives monitors the variables as the
  case's forms let them read them (hidden fields left out, sensitive ones masked: `maskedVariables`), and a manager
  sets or removes only variables they read.
- **Web:** workspace tab «فرایندها», designer (bpmn-js + properties), simple designer, start page, kartable
  (nav «کارتابل», group work, with counts, bulk actions on selected tasks, recall from the follow-up folder, the risk
  tag, «فقط پرریسک» and the sort «بیشترین ریسک مهلت»), task page (with «ریسک مهلت»), instance page (BPMN viewer with active/completed node highlight, timeline), the printable case file
  (`/instances/:id/print`), monitoring list (with «فقط دارای خطا») and its «خطاها» (`/cases/incidents`), decision table
  editor, a home widget «کارهای من».
- Permissions: `StartProcess` to start, `DesignProcess` to model/publish, `MonitorInstances` to see all
  instances, `ManageInstances` for admin actions; participants (initiator, assignees, candidates, CC) see their
  cases; process securable per definition (child of the workspace); instances may have unique permissions.

## 3. AI platform — owner: ai
Server `Modules/Ai/**`, web `web/src/modules/ai/**`, tests `tests/Raval.Tests/Ai/`. Migrations `035x`.
Implements `IAiGateway` (register with `services.AddSingleton<IAiGateway, …>()` — it replaces `NullAiGateway`).

- **Providers:** `managed` (bundled llama.cpp `llama-server` started and supervised by Raval) and `openai`
  (any OpenAI-compatible endpoint: vLLM, Ollama, LM Studio, TGI, LocalAI or a cloud API when allowed) with
  chat (streaming SSE), embeddings, rerank (`/v1/rerank` or llama.cpp `/rerank`), JSON-schema output
  (llama.cpp `json_schema`; OpenAI `response_format`), token counts. Model roles: chat, chatLarge, embed, rerank;
  routing with fallback across providers; circuit breaker per provider.
- **Managed runtime (llama.cpp):** binaries at `<app>\llama\{cpu,vulkan,cuda}\llama-server(.exe)` (`raval.json`
  `ai.llamaDir`), models `*.gguf` in `<data>\models` with `models.json` (name, file, role, ctx, sha256, licence);
  import a model file from the admin UI or `raval models import <file>`; hardware-aware launch: backend from GPU
  detection (`llama-server --list-devices`), `-ngl` from free VRAM, threads from `HardwareProfile.AiThreads`,
  `--parallel` slots = `HardwareProfile.AiSlots`, context = `AiContext × slots`, `--cont-batching`, mmap,
  bind 127.0.0.1 + random API key, health checks, restart with backoff, **idle unload** under memory pressure
  and lazy load on demand ("در حال بارگذاری مدل" state), Windows Job Object so children die with the service,
  logs to `<data>\logs\llama-*.log`. Separate processes for chat, embeddings and reranker.
- **Scheduler (the heart):** priority classes Interactive > Standard > Background > Bulk (`AiPriority`) with
  aging; weighted fair share between people inside a class (deficit round-robin); at least one slot reserved
  for Interactive; per-user concurrency (default 2) and daily token quota; queue limit with `AiBusyException`
  (Retry-After, estimated wait); **position and ETA streamed** to waiting callers (`AiDelta.Queue`);
  cancellation when the caller disconnects; adaptive concurrency (AIMD on latency) below the configured slots;
  admission control from `ResourceGovernor` (High pressure: Background waits, Bulk only off-peak/idle; Critical:
  Interactive only, smaller model/shorter context = brownout); embeddings batched; timeouts; usage rows in
  `ai.usage` (queue_ms, duration, tokens, status). Metrics for the admin page.
- **Settings:** `[SettingsSection("ai", Perm.ManageAi)] AiSettings` (enabled per feature, quotas, limits,
  prompts overrides in `ai.prompts`, sensitive-data rule).
- **API** `/api/ai`: status (per capability: available, model, state), `POST /api/ai/chat` (SSE: events
  `{type:"queue",position,eta}`, `{type:"delta",text}`, `{type:"final",…}`, `{type:"error",title}`) — a general
  assistant whose tools are read-only Raval APIs is a later step; admin: providers CRUD + test, models list/import/
  remove/activate, runtime start/stop/restart, queue snapshot, usage report.
- **Web:** admin page «هوش مصنوعی» (runtime status, hardware, models, providers, queue live view, usage chart),
  a reusable `AiStreamView` component (queue position, streamed text, citations slot) in `web/src/modules/ai/`.
- Tests with a fake OpenAI-compatible HTTP server (in-process Kestrel/TestServer handler) for the provider and
  scheduler (fairness, priorities, quotas, cancellation, busy).

## 4. Documents & RAG — owner: documents
Server `Modules/Documents/**`, web `web/src/modules/documents/**`, tests `tests/Raval.Tests/Documents/`.
Migrations `030x`. Uses `IAiGateway` (tests: `FakeAiGateway` embeddings).

- **Libraries** (securable per library, child of workspace), folders (optional unique permissions), documents
  (unique permissions possible), versions major/minor with comments, check-out/check-in, content approval
  (draft → pending → published, `ApproveItems`), metadata columns per library (typed, using the form field types),
  tags, recycle bin (soft delete + restore), upload (single/multi/zip), preview (PDF in browser, text, images),
  download (audited; `ExportData`). Document files are served only by the documents endpoints (`/preview`,
  `/download`, which apply the document's own access and audit), never through `/api/files`.
- **Ingestion (lane `ingest`, job per document version):** text extraction — PDF (PdfPig; Persian RTL word order
  fixed per line), DOCX/XLSX/PPTX (OpenXml), TXT/MD/CSV/HTML, images (OCR is a later step, mark `skipped`);
  Persian normalisation for indexing only (display keeps the original); structure-aware chunking (headings,
  Persian legal structure «ماده/تبصره/بند», ~500–800 tokens, overlap), `tsv = core.fa_tsv(content)`, embeddings
  in batches (`AiPriority.Background`, re-index = Bulk), store `embedding` + `embed_model`; HNSW index created at
  run time for the active model's dimension: `create index if not exists chunks_hnsw_<model> on docs.chunks using
  hnsw ((embedding::vector(N)) vector_cosine_ops) where embed_model = '<model>'`; status on the document.
  Re-embed when the embedding model changes.
- **Search & RAG:** hybrid retrieval — full-text (`fa_tsquery`) + trigram + vector (`<=>` on the same cast
  expression, `set local hnsw.iterative_scan = relaxed_order` so permission filters keep recall) fused with
  RRF, optional rerank; **permission trimming inside the query** (library rows readable + document
  `securable_id`/`acl_id` via `AccessService.AclIdsWith`), never filter after top-k; answer generation with
  numbered citations validated against retrieved chunks, "در اسناد پیدا نشد" below a score threshold, streaming
  (SSE, same event shape as `/api/ai/chat`), conversations (`docs.conversations/messages`) with feedback,
  per-library AI switch, summaries of documents (Background), "ask this document".
  Without embeddings (no model): full-text + trigram only, still with citations.
- **API** `/api/libraries`, `/api/documents`, `/api/rag` (search, ask SSE, conversations).
- **Web:** workspace tab «اسناد», library page (folders, list, upload, metadata, versions, check-out,
  permissions), document page (preview, versions, metadata, summary, ask), nav «پرسش از اسناد» (insights) chat
  page with citations that open the document.

## 5. Reports, dashboards & analytics — owner: reports
Server `Modules/Reports/**` and `Modules/Analytics/**`, web `web/src/modules/reports/**` and
`web/src/modules/analytics/**`, tests `tests/Raval.Tests/Reports/`. Migrations `04xx`.

- **Semantic layer:** datasets with Persian labels — system datasets (process instances, tasks, activity log,
  documents, users, audit (admins only), AI usage (admins only)) and one dataset per published form (fields from
  the form schema via `IFormRecords.Fields` or by reading `forms.form_versions` directly: types → dimension/
  measure, select options → labels). Every dataset defines its **row security** (forms: `AccessService.Rows` +
  row filters + item ACLs; processes: monitor permission or participation) and masks sensitive fields.
- **Query spec** (JSON): `{dataset, dimensions:[{field, bucket?: day|week|jalali_month|jalali_quarter|jalali_year|hour}],
  measures:[{field?, agg: count|count_distinct|sum|avg|min|max|median|p90}], filters: Condition,
  timeRange?: {field, last?: n days | jalaliYear | thisMonth…}, sort, limit, compare?: previous_period}` compiled
  to parameterised SQL (never string-concatenated values; identifiers only from the catalogue), with statement
  timeout and row cap; results cached briefly per (spec, ACL set).
- **NL → report:** Persian question → spec via LLM constrained by a JSON schema built from the catalogue
  (dataset/field enums), validated, executed; **rule-based Persian fallback** without AI (dataset/field
  names, «تعداد/مجموع/میانگین/بیشترین/کمترین», «ماهانه/فصلی/سالانه/روزانه», «امسال/ماه گذشته/۳۰ روز اخیر»,
  «به تفکیک …», chart words «دایره‌ای/میله‌ای/خطی/…»). Chart recommendation heuristics; narrative insights
  computed deterministically (max/min/share/trend/change %) and optionally polished by the LLM using only those
  numbers. The polished text is kept only when it keeps to the facts (`FactCheck`), else the rule-based text is shown:
  every number — in digits or in words («چهارصد و پنجاه»), with its magnitude («میلیون»، «هزار میلیارد») and unit
  («٪»، «برابر»، ریال/تومان, durations), fraction words («نیمی»، «یک سوم») too — is a number of a fact, and a vague one
  («هزاران»، «صدها»، «چند صد») is none; a grouping value (any of the result's, not only those the facts name), time
  bucket, compared period or measure is tied to the nearest number of its clause (unless another value is nearer to
  it) and that number must be its own (`Fact.Pairs`); a number no grouping value ties is checked against its
  sentence's values or — when its sentence names none — those of a sentence next to it that names some and states no
  number; names listed before «به ترتیب» pair in order with the numbers after it. A word of direction — a noun of
  change («افزایش»، «کاهش»، «رشد»، «افت» …), a comparative («بیشتر/کمتر»، «بالاتر»), a verb («کاسته شده»، «بالا رفته»),
  denied or not («نداشته»، «بدون») — is read from what it is measured against («نسبت به»، «از … تا»; `Fact.Since`):
  with numbers it must be the direction of a fact they are of, none may turn a fact's direction or give one to a flat
  trend, a share is no change, and «بالا/پایین» may not turn a level a fact calls unusual. The report's period may be
  named freely — its numbers with their own unit only («۳۰ روز», not «۳۰ درخواست»), a year only as a date. The
  insights' AI recommendations pass the same check as advice (a change word no insight gives a direction to is a goal
  there) and are dropped otherwise.
- **Visuals (ECharts):** KPI card, table, pivot, bar/column (grouped/stacked), line/area, pie/donut, scatter, bubble,
  heatmap (calendar too), funnel, gauge, treemap, sankey, radar, map-less geo none; Persian digits and labels,
  RTL legends. A **bubble** chart («حبابی») takes at most one grouping and three numeric measures — the first two on
  the axes, the third as the bubble's area (its diameter by the square root, 6–48 px) —, colours each group (the
  seven largest of more than eight, the rest grey as «سایر») and names the size measure under the chart; the advisor
  picks it for exactly three measures over more than twelve groups (radar for fewer). Points (scatter, bubble) and
  radars count only numeric measures: a date measure is no axis of them. A **bar, line or area chart of one
  grouping** (not stacked) draws every measure unless one is chosen («سنجه»): each value axis holds one unit (format
  and unit), the main one on the right, a second on the left (its ticks aligned to the first's lines; the legend adds
  «(محور چپ)» to its measures); by default the first unit's measures take the chart's own mark on the main axis and
  the second unit's are lines on the second; a third unit has no axis until one is freed. «سری‌ها» sets each
  measure's mark (bars or a line), axis or hiding — kept in the saved visual as `visual.series` (per measure column:
  `type` bar|line, `axis` right|left, `hidden`); a measure asked onto an axis another unit holds is drawn on the free
  one, and the tooltip gives every value in its own format. Other charts show one unit at a time. A **funnel** draws a single grouping's stages in their order, never by size — the result's `stages`:
  a select's options, process steps (`FieldDef.StageSql`) by where in their cases they come — with the conversion
  from the first and the previous stage; it takes 2–10 stages of an uncut result. **Goals** (a saved report's
  `visual.goals`, per measure column `m0`…, set in «هدف» by whoever may change the report): a target (green when
  met), a red line (amber between the two, red beyond; without one red as soon as the target is missed), `better:
  lower` to mirror it, the gauge's `min`/`max`, and up to 10 table cell rules (`gt|gte|lt|lte` a value → good,
  warning or critical; the first that holds wins, else the target decides). KPI tiles take the status colour and
  show «نسبت به هدف», gauges draw the red/amber/green track and a mark at the target, table cells their colours.
  The server keeps only what it knows of a visual (`Visuals.Clean`) and refuses a goal that contradicts itself
  (422; the same checks in `charts/goals.ts`). A visual is of its spec's measures: when they change, its goals,
  series and chosen measure follow their measure (its aggregation of its field, the n-th of equal ones the n-th) to
  its new column and go with a measure removed — the saved one when a spec is saved without a visual
  (`Visuals.Realign`), the one being edited when the report page previews an edited spec (`visual.ts`); a visual
  saved with a spec is that spec's. A **pivot** takes 2–3 groupings and any measures: the last
  grouping across (every measure under each of its values, then «جمع»), the others down — an outer grouping's
  line folds its inner ones and carries their subtotals —, «جمع کل» at the foot. Every subtotal is the
  database's, from one `grouping sets` query over the same rows (`QueryResult.pivot`: `rows`, `column`, `totals`
  each with `by`), so an average, a median or a result cut by its limit totals exactly as the whole data does;
  a list (multi-select) grouping counts a record once per total (a query per grouping set), and a masked
  column's values are grouped as they are shown. Only a result drawn as a pivot gets them (`ReportEngine.Run`'s
  `chart` — the saved visual's type, a widget's chart, an Excel sheet's, the screen's: `POST /{id}/run` with
  `chart`, the ad hoc spec's — else the spec's or the advisor's, `ChartAdvisor.Drawn`); any other result runs its
  grand total alone, and one switched to a pivot on screen is run again for them. A cut result's are those of the
  groups it lists; more than a query returns are none (`complete: false`). A time bucket a result fills in without
  records (its zero rows) has its total too — zero, an average none —, as one with records has the database's. A cut
  pivot says, on screen as in Excel, that it lists its first rows and its totals count every record. Excel draws the same layout (header rows, bold group lines
  with their inner lines outlined under them) when the report is drawn as a pivot: the saved visual's type, or
  the chart on screen (`GET /api/reports/{id}/export?chart=`; the ad hoc export's `spec.chart`).
  **Infographic** mode: KPI tiles + charts + narrative blocks; export PNG/PDF (client) and
  Excel (server, ClosedXML). Dashboards (grid layout, global filters), saved reports (securables),
  scheduled reports (Jalali schedule, email Excel through `notify` lane).
- **Exports, prints and images:** one rule for every way a report's data leaves the screen — Excel, scheduled
  delivery, the browser's print/PDF and PNG: «خروجی و چاپ» (`ExportData`) on the saved report or dashboard and on
  its data (a dataset's `Scope.CanExport`; a dashboard widget as a sheet of the dashboard's Excel file). Every
  output (`/query`, `/nl`, `/{id}/run`, each dashboard widget) carries `canExport`, and a dashboard run its own;
  the web offers no print, PDF, PNG or Excel without it and prints such a card as a notice only. A print or image
  is allowed and audited by the server before the browser makes it (`POST /api/reports/printed` with the spec,
  `/api/reports/{id}/printed`, `/api/dashboards/{id}/printed` with an optional `widgetId`; `format` print|png;
  audit `report.printed` / `dashboard.printed`); a print the browser starts itself (Ctrl+P) is logged as it starts.
  An image is a PNG of a whole report card (chart, KPI tiles, table or pivot with its title, tags and narrative),
  a dashboard widget's card, or the whole dashboard or infographic (its title, period and every widget), made in
  the browser without a library or the server (`web/.../charts/snapshot.ts`): the part is copied with its on-screen
  styles into an SVG `<foreignObject>`, each chart as its own image and the bundled Vazirmatn embedded, and drawn
  on a canvas at twice its size. It shows what the print shows (`.rpt-snapshot` in `reports.css`): no controls, no
  pager, and a widget whose data may not leave the screen as its notice. A dashboard's print and image carry its
  title, period, unit and date (`.rpt-print-title`).
- **Analytics (real data, no LLM needed):** process mining from `bpm.activity_log` (directly-follows graph with
  frequency/performance, variants, rework/loops, handovers between people/units, bottlenecks, conformance against
  the model's flows); forecasting (Holt-Winters/ETS with intervals) of case and task volumes; **SLA-breach risk**
  per open task (empirical remaining-time distribution per process+node, by business time) shown in the kartable
  and on the task page (`ITaskRisks`), with the notice to a task's holder and their manager the first time it turns
  high-risk (`SlaRiskAlertJob`, every 15 minutes, once per task); workload per person/unit and assignment suggestion (least loaded,
  fastest historical handler); anomaly detection (robust z-score/MAD against the same weekday, and a Poisson tail)
  on daily metrics by the business calendar (`core.holidays`, working weekdays): an official holiday is neither an
  unusual day nor a day to compare with, the first working day after a holiday on a working weekday (the work it
  held back) only a drop, and with less than four weeks of history a working day is compared with working days and a
  day off with days off — in `/api/analytics/anomalies` and the daily insights alike; an `insights` job
  (lane `reports`, daily) writing `rpt.insights` with Persian titles; LLM recommendations from those numbers
  (Background priority), each kept only when it keeps to the insights' numbers, names and directions (`FactCheck`, as
  for narratives).
- **API** `/api/reports` (catalogue, query, nl, CRUD, export, printed), `/api/dashboards`, `/api/analytics/*`.
- **Web:** nav «گزارش‌ساز هوشمند» (insights): question box + generated chart + editable spec (manual builder:
  dataset, dimensions, measures, filters, chart type), save; dashboards and infographic pages; «تحلیل فرایند»
  page (DFG/sankey, variants, bottlenecks, forecast, SLA risk with the case, the holder and a link to the task,
  workload, insights).

## 6. Identity, administration & notifications — owner: admin
Server `Modules/Identity/**`, `Modules/Admin/**`, `Modules/Notifications/**`, web `web/src/modules/admin/**`,
tests `tests/Raval.Tests/Admin/`. Migrations `05xx`.

- Users (CRUD, enable/disable, unlock, reset password, force change, attributes for ABAC, manager, org unit,
  import from Excel/CSV, export), groups (local, dynamic rule with ConditionBuilder over user fields, nested,
  owners, members with expiry), org chart (tree editor, unit kinds, managers, codes, move), business roles and
  holders per unit, **skills and work profiles** (`/api/admin/skills`: a catalogue of skills, each person's skills
  at levels 1–5, own working days/hours and capacity — kept by `ManageOrgChart`, people's entries also by
  `ManageUsers`, never one's own unless a system administrator; audited `org.skill_*`, `org.user_work_changed`),
  delegations (out-of-office), access requests (from every refusal page and item menu, optionally
  confirmed first by the requester's manager, decided by the managers of the securable, expiring when nobody decides;
  see ACCESS.md), access reviews (snapshot of a securable's assignments, keep/remove decisions applied), API tokens,
  active sessions (list/revoke), "permissions of a user" report (all securables where a user/group has access)
  and an **oversharing report** (securables open to everyone/large groups, unique-ACL counts); these reports, the
  separation-of-duties violations and access review decisions export to Excel for auditors (see ACCESS.md).
- **Directory (LDAP/Active Directory):** settings section (server, port, LDAPS/StartTLS, bind DN/password secret,
  base DN, user/group filters, attribute map, default unit), test connection, `IDirectoryAuthenticator`
  implementation (bind as the user, create/refresh the user row, map groups), scheduled sync (users, groups,
  memberships, manager, department → org unit mapping), Windows SSO resolution (`DOMAIN\user`).
- Notifications delivery: the `notify.deliver` job (email via MailKit from `NotificationSettings`, SMS via the
  HTTP template), per-user preferences (in-app / email / SMS per kind), templates with variables.
- Operations: nightly backup job (`pg_dump -Fc` via the bundled `pg_dump` path from `raval.json` db.pgBinDir +
  blobs mirror, retention from `BackupSettings`), retention cleanup job (`RetentionSettings`), audit verify
  weekly, health checks endpoint for the admin page (db, disk, queue, AI, backup age, certificate expiry).
- **Web (admin, group «مدیریت»):** users, groups, org chart, roles, skills and capacity («مهارت‌ها و ظرفیت»), permission levels editor (catalogue),
  system root permissions (global levels) via PermissionsPanel on the system securable
  (`00000000-0000-0000-0000-000000000001`), security policy, directory, notifications, calendar & holidays,
  storage, backup, retention, queue console (lanes, pause/resume, jobs, retry/cancel), resource monitor (live
  CPU/RAM/pressure, lanes, AI), audit log viewer with filters + chain verification, sessions, delegations,
  access requests/reviews, reports of access, and a «راهنما» help page. Every settings form has «تاریخچه»: the
  section's versions (who changed which fields from what to what; secrets only as changed), compared with now and
  restored.

## 7. Packaging, installer & CI — owner: packaging
`server/src/Raval.Server/App/Cli/**` (install verbs, registered through `Cli.RegisterInstallCommands`),
`packaging/**`, `.github/workflows/raval.yml` (repository root), `docs/INSTALL_FA.md`.

- `raval setup` (Windows; idempotent; also used for upgrades): data dir, `raval.json` (master key, setup token,
  ports with automatic fallback when busy, host name), PostgreSQL initdb (UTF8, locale C, `--auth=scram-sha-256`)
  with tuning from the hardware profile (`shared_buffers`, `effective_cache_size`, `work_mem`,
  `maintenance_work_mem`, `max_connections`, WAL), listen 127.0.0.1 only, `pg_hba` local scram only, service
  `RavalDB` (`raval.exe db-service`: PostgreSQL in a job object that ends all of it with the service, leftovers of
  the installation ended before each start, an error exit code when PostgreSQL ends so Windows' recovery actions
  restart it; virtual account `NT SERVICE\RavalDB`, ACLs on the data dir), database + app role
  + extensions (`vector`, `pg_trgm`, `citext`, `pgcrypto`), migrations, TLS (bank PFX or a generated
  self-signed certificate for the host name), app service `Raval` (`sc.exe`, virtual account, delayed auto
  start, recovery restart, depends on RavalDB), firewall rule, `setup-url.txt` with the first-run link, model
  files found next to the installer copied to `<data>\models`. `raval uninstall [--purge]`, `raval status`,
  `raval backup [--out]`, `raval restore <file>` (stops the service), `raval models list|import`.
  Linux/macOS: the same verbs print what they would do or support a `--dev` mode where it makes sense.
- `packaging/deps.json`: pinned URLs + SHA-256 of PostgreSQL 17 Windows binaries (EDB zip), pgvector tag +
  commit (built with MSVC on the runner), llama.cpp Windows release zips (cpu, vulkan), Inno Setup; optional
  model pack (Qwen3 instruct GGUF + bge-m3 GGUF from Hugging Face, licences Apache-2.0/MIT).
- Installer: **Inno Setup** EXE (`packaging/windows/raval.iss`): Persian/English wizard, components (core,
  AI runtime CPU/GPU, models if present beside the installer), pages for data folder, host name, ports, AI
  profile (auto/laptop/server/off); silent mode (`/VERYSILENT /DIR= /DATADIR= …`); runs `raval setup`; opens the
  first-run page; uninstall runs `raval uninstall` (data kept unless chosen); upgrades in place (services
  stopped/started, migrations).
- CI `.github/workflows/raval.yml` (paths `raval/**`): Linux job (dotnet build/test with a `pgvector/pgvector:pg17`
  service, web typecheck/build/test), Windows job (fetch + verify deps, build pgvector, publish self-contained
  win-x64 ReadyToRun, bundle web, build installer, **silent install smoke test on the runner** — services up,
  `/api/health`, first-admin, login, create workspace —, uninstall), upload artifact, publish a GitHub release
  `raval-v<version>` (main) or a pre-release `raval-preview-<branch>`.
- `docs/INSTALL_FA.md`: requirements per size (laptop → large bank server), install (GUI/silent), first run,
  certificates, AD, models, backup/restore, upgrade, uninstall, troubleshooting.
