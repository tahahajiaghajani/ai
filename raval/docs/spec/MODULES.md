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
  record (added or removed), links (from either end), form design (its print templates too) and
  publishing, process design, publishing and archiving, decision tables, case comments and files, case starts by
  hand, by message or signal (the archived workspace's processes are not candidates), by timer and by automation, and
  in its libraries uploads (refused before the file is read; a file sent through `POST /api/documents` names the
  refusal on its line), new versions, check-out and check-in, publishing and approval, metadata, moves, summaries,
  deletes, version restore and removal, folders, the recycle bin (restore, purge), library settings and removal, and
  new libraries (`LibraryService.RequireWritable`).
  What is the reader's own stays open: saved views, watching a record, exporting and printing records (a print kept in
  `forms.record_prints` is the log of a read, as its audit is), permissions (`PermissionsPanel`); re-indexing
  a library or a document and the recycle bin's retention purge (`docs.purge`) keep running.
  Each write asks inside its own transaction (`FormStore.RequireWritable(form, tx)`, `WorkspaceGuard.RequireWritable(tx, ids)`:
  the workspace row key-share locked until it commits; archiving takes it for update, so an archive waits for the writes
  in flight). Its content stays readable at its address and in lists scoped to it (`?workspaceId=`; the record page
  answers `form.archived` and no edit, delete or comment rights, list items `editable: false`, form summaries
  `workspaceArchived`, decision tables `canEdit: false`); global lists — workspaces, `/api/forms`, `/api/forms/mine`,
  `/api/processes`, startable processes, `/api/decisions`, `/api/libraries` — and what searches across workspaces —
  the header search's documents, a question asked of every library (`/api/rag/search`, `/api/rag/ask` without a
  workspace, library, folder or document: `DocAccess.Libraries(skipArchived)`) — leave it out; a question that names
  it, its libraries, folders or documents reads them.
- Archiving is refused (409 `in_use`) while cases of its processes are active or suspended, and while cases of other
  workspaces' processes that work with its forms are (a form key is unique across workspaces: their version shows one
  at a start or a step or saves records in one, their case record is in one, or an open step shows one). While it is archived a
  timer start's occurrences pass without a case (the next one stays queued, so the timer starts cases again once it is
  restored), a call activity of another workspace's process into one of its processes stops as an incident (retried
  after the restore), automation runs are skipped with `workspace_archived` and a schedule's occurrence passes with
  the reason on the rule (`last_error`); its rules are not created, changed, switched or deleted.
- Not covered yet: new reports in an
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
  versions (draft → publish creates `forms.form_versions`; records keep their version until they move, see «Record
  versions»), form settings (numbering prefix + Jalali-year reset, title template, drafts, item-level read/edit =
  SharePoint's "own items", what moves records of older versions).
  Static HTML («متن ثابت») keeps only an allowlist (a few formatting tags without attributes, links to http(s),
  mailto or the app's own paths that open in a new tab; scripts, styles and embedded content dropped with their
  content, any other tag unwrapped): the server cleans it when a schema is created, saved, restored and published
  and serves older versions cleaned (`Model/StaticHtml.cs`); the browser cleans it again before it shows it
  (`sanitizeHtml` in `FormRenderer.tsx`, the same lists).
  A section or a tab that shows nothing now — its fields wait for a later step of the process or for a condition — is
  left out with its title, on the page and on paper alike (`showsAny` in `FormRenderer.tsx`, `RecordPdf`).
- **Context and defaults:** expressions (conditions, calculations, rules, defaults) read who fills the form and when:
  `$me`, `$myUnit`, `$myRoles`, `$today`, `currentUser()`, `currentUnit()`, `hasRole('code')`, `today()`, `age(date)`
  (whole Jalali years), and helpers by Persian names (`امروز()`, `من()`, `واحد_من()`, `نقش_دارد()`, `سن()`, `جمع()` …).
  A field's default expression (`defaultExpr`: applicant = `currentUser()`, branch = `currentUnit()`, date = `today()`)
  is decided by the server once, when the record is created, for the person creating it; a value that does not fit the
  field gives way to its fixed default, and a read-only one cannot be sent from the browser. `GET /api/forms/context`
  gives the browser the same values for its preview (the person's own name, title, unit and role codes only). The
  designer offers ready picks («من»، «واحد من»، «امروز») and lint names unknown variables and helpers called without
  parentheses.
- **Record versions** (`Services/RecordStore.Upgrade.cs`, `UpgradeEndpoints.cs`, web `modules/forms/upgrade/`): a record
  keeps the form version it was saved with until it moves to the current one — on its own (`POST /api/forms/{id}/records/
  {rid}/upgrade` `{ mapping?: [{ from, to }], values?, version?, formVersion? }`; `GET` the same path previews it for the
  person: the current version's form, the record as it would move, masked and trimmed for them, the fields it drops and
  adds, what the current version's rules find and why it may not move), in bulk (the bulk action `upgrade`, WORK.md §F;
  `GET /api/forms/{id}/upgrade` counts, through the list's security predicate, the records of each older version and lists
  the fields to map and to give), or by an edit: a full save (`PUT`, also `…/validate`) names the version the page edited
  on (`formVersion`): the current one moves it, the record's own keeps it, any other is refused (409
  `form_version_changed`: a version was published meanwhile); without one the form's settings decide — `upgrade.edits`
  (default on for lists, off for forms) and `upgrade.drafts` (default on: a draft saved or submitted moves), a move the
  record then cannot make leaving it on its version. A move carries every value both versions hold (normalised to the
  current field, a table's cells by column), a value of a field the current version dropped into one it added when the
  mapping says so (same kind of value; a sensitive value only into a field that masks it at least as much — sensitive,
  and masked whole, `mask: "all"`, when it was; never into a field read-only for the record), the fixed defaults and the
  values given of fields it added; the dropped values stay in the record's
  history. The record is then saved as an edit under the current version (its rules, unless a draft; access, row-level
  permissions, the version seen, archived workspace — the right to edit it first: a person without it is refused, 403,
  before anything of the move is decided, so a move or its `/validate` tells why a record would not move only to someone
  who may edit it), with a history row `upgrade` (or `update` when the person changed
  values too) holding `$formVersion` `{ from, to }` and the audit `record.upgraded`; automation (WORK.md §C) reads either
  row as a change of the fields the move gave values (mapped, defaulted, given, normalised), never of the version itself
  nor of a value it only dropped (`TriggerMatch.ChangedFields`): `record.updated` and `record.status` fire once for it,
  a bulk move's records each once. A move never shows a value to more
  people than its version did, nor more of it: a value leaving a sensitive field or a column, one the current version
  masks less (its last four characters where the record's version masked it whole), or a field hidden for someone the
  current version no longer hides it from, moves only for a person with list design rights who reads it; the record page
  shows history rows masked and trimmed by every version they span (the strongest mask of them). Nothing about a move tells
  a person anything of a value hidden from them: such a field is decided without its value (a pair taking it, or a version
  that would show it or more of it, refuses the move whether it holds anything or not; its reasons come under
  `refused.$hidden`), and the preview leaves out what the rules find in a field that reads a value hidden or masked for
  them (a condition, calculation or validation, a container's condition too, through calculations: `ReadingUnread`). A record of a process case keeps its version (409
  `in_case`); PATCH, import, automation and process steps keep a record's version.
- **AI:** "generate a form from a Persian description" (LLM → schema JSON constrained by a JSON schema, then
  validated and normalised server-side; suggest validators from field names, e.g. «کد ملی» → nationalCode),
  "fill from document" (upload a PDF/DOCX/image text → LLM extracts values for the form's fields; sensitive
  fields excluded), "suggest values" from history (most frequent values, no LLM). All AI features degrade.
- **Records (lists):** create/read/update/delete with optimistic concurrency (`version`), numbering
  (`core.counters`, one transaction at a time per form; a record takes its number when first submitted, a draft none; a
  number no other record of the form has — the form's counter goes on past the numbers its cases took), history (`forms.record_history`, per-field from/to), comments, files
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
  masking, audited) and Excel/CSV import with a column-mapping step and per-row errors. The import
  names people by id, username, employee number or a name no one else has; units by id, code, path («منطقه/واحد»
  or the whole path) or a unique name; groups by id or name: a name that fits several (or none) fails its row with
  a message on that field, never picks one of them.
- **Prints** (`Modules/Forms/Print`): «چاپ» on a record is a PDF the server draws (`Core/Pdf`: Vazirmatn embedded,
  Jalali dates, Persian digits, values as the screen shows them) by one of the form's **print templates**
  (`forms.print_templates`, the designer's «قالب‌های چاپ», designed with «طراحی فرم و فهرست», audited
  `form.print_template_created|updated|deleted`, at most one default; without one, the record's title and every field
  the reader sees): headings and text with `{{key}}` placeholders (fields and the values of `PrintLayout.SystemKeys` ↔
  the web's `PRINT_SYSTEM`: `$number`, `$title`, `$status`, `$createdAt`, `$today`, `$printedBy` …), fields (some, or all
  the reader sees: sections as headings, grids as tables, images drawn, a value longer than a table's row holds on a page
  — fewer lines on a landscape one — whole as paragraphs under its label), a block repeated over a grid's rows (a table of
  its columns, or a paragraph per row with `{{column}}` and `{{$index}}`), rules and up to four signature boxes. The
  pictures of image and signature fields are the record's own JPEG or PNG files of at most 8 MB, at most 24 of them
  within 48 million decoded pixels and 48 MB of picture data per print (`RecordPrints.MaxImagesPixels`/`MaxImagesData`;
  past either a picture is named by its file): `PdfImage` inflates a PNG only as far as the picture it declares needs and
  decodes it a row at a time, so a small file cannot make the server inflate gigabytes. A saved
  template is checked block by block (422 keyed `name`, `blocks[2].text` …); its preview draws labels in place of
  values (no record, nothing kept). A print shows what the person printing may read — fields hidden for them left out,
  sensitive values masked without «دیدن داده‌های حساس» — and needs «خروجی و چاپ» on the record or owning it; a record of
  an archived workspace prints too (a print is a read: it changes nothing there), its templates are frozen with its forms
  (409 `workspace_archived`). Every print is kept with the record (`forms.record_prints`: the file, the record
  version, the fields shown and those masked) and audited `record.printed`; its file goes later only to those who may
  print the record and see everything it shows (`PrintBlobAccess`; every read of it, shown in the browser or saved, audited
  `record.print_downloaded` on the record by `PrintReadAudit`), a print of an earlier version of the record only to
  those who may read its history («مشاهدهٔ نسخه‌ها», or owning it, as on the record page). Its **QR** and footer link
  open `/verify/{token}`: the print's id and the start of an HMAC of the record version (form, record, version, form version, number, status,
  data) under a key derived from `security.masterKey` (`PrintSeal`; without the key printing answers 503
  `no_master_key`), so whoever holds the paper learns, without signing in, whether this server printed it, of which
  form, record number and version, when, and whether the record changed or was deleted since — never a value. The QR
  carries the «عمومی» settings' address (`PublicUrl`), else the name setup gave the server (`server.hostName` with its
  HTTPS port, else its HTTP one: `GeneralSettings.SiteUrl`) — never the Host a request names, which its sender chooses.
- **Indexes:** fields marked `indexed` get an expression index (`create index concurrently if not exists … on
  forms.records ((data->>'key')) where form_id = '…'`) created by a job on publish.
- **API** (`/api/forms`): forms CRUD + publish + versions, `GET /api/forms/{id}/schema?version=`,
  records `/api/forms/{id}/records` (list with `filter` condition JSON, `q`, `sort`, `page`), record CRUD,
  history, comments, export, import, ai/generate, ai/extract, the context of expressions (`GET /api/forms/context`),
  record versions (`GET /api/forms/{id}/upgrade`, `GET|POST /api/forms/{id}/records/{rid}/upgrade`); prints
  `POST …/records/{rid}/print` (`{templateId?}` → the PDF) and `GET …/records/{rid}/prints`, templates
  `/api/forms/{id}/print-templates` (CRUD, `POST …/preview`), and `GET /api/verify/{token}` without sign-in.
- **Web:** workspace tab «فرم‌ها و فهرست‌ها», designer page (tab «قالب‌های چاپ»), form fill page (`/forms/:key/new`),
  records list page with views, record page (data, history, comments, permissions, «چاپ» with the templates and
  «چاپ‌های پیشین»), nav item «فرم‌های من» (work; `GET /api/forms/mine` lists the forms everyone fills on their page
  first — an assignment in force lets everyone add records and `itemLevel.edit` is not `none` —, then by title: the
  home page's widget shows the first six), and `/verify/:token` outside the sign-in and the shell (a module's
  `publicRoutes`).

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
  error path, timer-less long waits, unknown forms/decisions, maker-checker conflicts, a flow into a boundary event
  (`boundary_incoming`: the event happens on its activity, and a path into it would go on past the activity as if it
  had; the designer draws none, and `BpmnWriter.Normalize` never leads a start it makes, nor any flow, into one).
- **Engine:** BPMN 2.0 executable subset — start (none, timer, message), end (none, terminate, error, message),
  user/manual/service/script/send/receive/business-rule tasks, exclusive/parallel/inclusive/event-based
  gateways, intermediate catch/throw (timer, message, signal), boundary events (timer interrupting and
  non-interrupting for SLA/escalation — an interrupting one lets what its steps' deadlines planned up to its moment
  happen first, see Business calendar & SLA —, error, message), embedded sub-process, call activity, multi-instance.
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
  approval step when `SecuritySettings.MakerChecker` is on; an escalation level's default target that is one of them
  goes on to the manager above them (Business calendar & SLA).
- **Banking acts:** **initial («پاراف») and signature («امضا»)** of the task's holder, recorded in the task's
  actions with the person, the time, the step and the seal of the case data they read (the saved form data as
  they may read it, without their unsent draft, and the case's files): an HMAC-SHA-256 under a key derived from the
  installation's master key, so the seal shown in the history and on the printout to people who read a value
  masked gives nothing of it away (nobody can recompute it off the server); refused when the case changed
  after the page was read (`seal_changed`) or the same act over the same seal exists (`already_sealed`). A
  signature is given in the person's own session (an API token is offered none and refused one, `session_required`)
  and re-checks the person: their second factor when they enrolled two-step sign-in — the app's one-time code or one
  of their recovery codes (used up, audited with the step `sign` and told to them; the action's `method` reads
  `recovery_code`) — else their password (failures count toward the account's lockout). **Bulk** complete (one outcome the selected steps share), forward (one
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
  may read the case, and never a person the step is about (`bpm.tasks.subjects`: the manager above them is told
  instead). A task waiting in a queue is told to whoever takes it, if it is still at high risk then.
- **Incidents across cases («خطاها»):** `GET /api/incidents` lists the incidents of the cases a person monitors
  (`MonitorInstances` on the process with its row filters, or on a case with unique permissions), filtered by process,
  step (of the chosen process), kind, age (`olderThanHours`), status (open, resolved, all) and a search over the case's
  number and title and the error; the filters offer the processes of the incidents the person monitors and the steps and
  kinds of the chosen process, each with its count. `POST /api/incidents/retry` and
  `/api/incidents/cancel` (a reason required; each case cancelled once, and only for an incident still unresolved, checked
  in the cancel's transaction: a stale selection never cancels a case that went on) take up to 100 selected incidents, each through
  the engine call of the case page (`ManageInstances` on its case), with a result per incident; `process.incidents_bulk`
  audits the whole. `incidents=true` on `/api/instances` keeps the cases with an unresolved incident. A case that ends
  (completed, failed or cancelled) keeps none: nothing of it runs again, so its incidents are resolved with its end; one a
  closed case kept from before is only marked resolved by a retry (a cancel of a closed case is refused). A raised incident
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
  initiator / of the previous performer / of a person a variable names (`personManager` {variable}: a picker's
  value, an id or a username, whatever the person's status), manager chain up N levels. **Not to the person the
  step is about:** a manager rule (`unitManager`, `initiatorManager`, `personManager`, `previousAssigneeManager`,
  `managerChain`) with `skipSubject` (designer: «اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد») that finds the
  person the step is about — whom the person variable `subjectVariable` names (a picker lists the person fields of
  the process's forms), else the initiator — goes on to the manager above them: for a unit's head the head of the
  nearest unit above that is someone else (units without a head passed), for a person's manager that person's
  manager, climbing while it is still the same person, with the note «مدیرِ یافته‌شده خودِ شخصی بود …» on the task;
  nobody left is an assignment incident naming the person, an empty variable names nobody (the rule's own manager).
  Neither the maker-checker's move nor an out-of-office delegation hands such a step to that person (the move
  climbs past them, the delegation is not followed — nor a chain of them through that person: the last person before
  them keeps it). The task keeps whom it is about (`bpm.tasks.subjects`, also when the case goes back to the step:
  the person who did it there gets it unless it is now about them, then the rule finds whom), and nothing later
  reaches them: they do not see it in their kartable, queue counts or notices, claim it or act on it — not as the
  holder's out-of-office deputy, nor through a queue it is sent to — and nobody acts on it for them; a forward, a
  delegation of the task or a reassignment to them is refused (`step_subject`), an escalation is neither handed to
  them nor told to them and follows no delegation to, through or from them: the default level (the manager of the
  holder, or while the step waits in a queue of the initiator or, with `queueManager`, of the queue) passes that
  person over for the manager above them,
  climbing while it is still one of them (as `skipSubject` does), and the case history says so («این مرحله دربارهٔ «…»
  است؛ تشدید به مدیر بالاتر از او رسید.»); with nobody above them it reaches nobody, says why, and the case gets an
  `assignment` incident at the step (one while it is unresolved; a retry marks it resolved, and it is over once the step
  is — done, returned or cancelled — and goes with the step when the case moves to another version) that the process's monitors
  hear of; a level whose own rule names that person reaches nobody either, never their deputy (it records why). Nor do they manage a case while a step about them is open in it (or in a case of its call
  tree): holding ManageInstances on it (a team's full control) they forward, copy or reassign none of its steps, nor
  cancel, suspend, resume, retry, migrate it or change its variables, nor deliver it a message (refused when their case
  was all that waited for it, and nothing starts in its place) or a signal (it passes their case over; refused when their
  case was all it would reach); holding ManagePermissions or «share» they change no permissions of the case or of its
  record — no grant or share, none taken back, inheritance neither broken nor restored, no classification (Core's
  `IAclChangeRule`, which the process module's `CaseAclRule` fills: an access request they approve too); holding
  ManageLists they change the case's record outside its steps no more — no edit, board move or bulk change, new
  owner, delete or restore, no one else's comment taken off it, no link added or taken away — from neither of its ends:
  a link sent through another record they edit is refused alike (the forms module asks
  `ICaseSteps.AboutThem`, answered — as every such question — from the person's own open steps through the index of the
  open steps' subjects, `tasks_subjects_idx`, never from every open step), and no
  rule of theirs does it for them (its field, status and owner changes fail, run as them or as the system). Each is
  refused with `step_subject`
  («مرحلهٔ بازی از این پرونده دربارهٔ خودِ شماست…», `StepSubject` in Core); the task, case and record pages and the
  permissions panel offer none of it and say why (`managedByOthers`, `rights.subject`), and «خطاها» marks the case's
  incidents `subject` and does not offer them. Its other managers do all of it, and once the step is done they manage
  the case again. A CC to them is not refused: it shows the step, never acts on it. The linter refuses the option on
  other rules and a variable name that is none. Expression or variable naming **people,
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
  it closes it, and so does the case's end) — a timer's cycle goes on and the message is not lost. The linter and saving the process settings
  check the sources. **Escalation levels** (`escalations[]`; the older single `escalation` is
  still read): {label, on goal | deadline | pastDeadline (`after` past the deadline, then every `repeat`, `times`
  in all, 1–100) | start (`after` from the task's start; a row without `on` is start when it has `after`, else
  deadline), action notify | reassign, to = an assignment rule (empty = the holder's manager, honouring their
  delegation; of a task still in its queue the initiator's, or with `queueManager: true` the manager more than half
  of the queue's active people share — the whole queue: its candidate users and every member of its groups, units and
  roles, without the people maker-checker keeps from it or the step is about, each person's manager found as
  `AssignmentResolver.ManagerOf` finds it (their active direct manager, else the active head of their unit or of the
  nearest unit above it who is someone else), in one statement whatever the queue's size or the order its people are
  read in —, and the initiator's when no manager has more than half)}; a role, group or unit target notifies every
  holder and reassign hands the task to that queue (only the first round reassigns). The default target passes over a
  manager the step is about (see the step's subject above) or whom maker-checker keeps from an approval step (the
  initiator, whoever did an earlier exclusive step) for the manager above them, climbing while it is still one of them,
  and the history says so («طبق اصل چهار چشم «…» نمی‌تواند این مرحله را انجام دهد؛ تشدید به مدیر بالاتر از او
  رسید.»): an approval waiting in the queue of people the initiator manages reaches the initiator's manager. With
  nobody above who may take it, the first of them maker-checker keeps from the step is only told, never their deputy
  in their place (a reassign notifies them, «… فقط اعلان شد.»), and no delegation is followed to a deputy it keeps from
  the step; a level whose own rule names such a person only notifies them too. Whom a level only
  notifies becomes a participant of the case (role `escalation`),
  so the notice's link opens the task (read-only) and its case. Passing the goal and the deadline is recorded once each as task action
  `sla_goal`/`sla_deadline` (task id null for the case's own) with audits `process.task_goal_passed`,
  `process.task_deadline_passed`, `process.instance_goal_passed`, `process.instance_deadline_passed`; each reminder
  once as action `remind` {index, left}; each level once a round as action `escalate` {level, label, on, round,
  action, targetName, reached} with audit `process.task_escalated`, shown with its label in the case's history;
  `escalation_level` keeps the highest level reached. «در انتظار اطلاعات» parks the task's jobs and the answer moves the
  goal, the deadline, the reminders and the levels by the paused time; a suspended case's jobs are parked too and what
  came due fires when it is resumed. An interrupting **boundary timer** that closes a step (on its activity, a
  sub-process around it or the activity that called its case — as «if nobody answers by the deadline, the request is
  rejected» is made) first lets what the step's SLA planned up to the timer's moment happen
  (`ProcessEngine.SlaBeforeClose`): the goal, the deadline, reminders and levels due at or before that moment, in the
  order they were due, each once, whichever of the timer's job and the step's own a worker takes first or whether they
  run at once — the one that comes second finds it done, or the step closed. A reassign level due before the timer
  hands the step over before it closes; one due at the timer's very moment only notifies its target, as a later round
  does (a step being closed is handed to nobody: «این مرحله در همین لحظه با «…» بسته شد؛ به «…» سپرده نشد و فقط
  اعلان شد.»). What is due after the timer's moment never happens: the step is gone and its jobs stay cancelled — a
  level past the deadline of a step whose timer closes it at the deadline can never fire, and a job of it a worker took
  anyway does nothing. A moment is when a job was due (`run_at`: a job run late is still of its moment; what came due
  while the case was suspended is due at the resume), so a level «at the deadline» takes effect before a timer «at the
  deadline» closes the step only when both moments are computed alike (the same duration or date, the same working time).
- **Numbering:** case numbers with Jalali year (`core.counters`). The case's record takes its case's number when the
  case creates it (its start form, or the first save of its case form at a step), so one number names both wherever
  the record is listed, shown, searched or printed; a case being started whose number a record of the form already has
  (two processes on one form, or numbering in the form's own pattern — a form used on its own for a while may be
  thousands ahead) moves its counter past the highest number the form has in its pattern and takes the next, which no
  record has, its record with it; one already started leaves its record the form's own number. Records saved outside a
  process keep the form's own sequence, past the numbers its cases took. That highest number is read, under the form's
  lock, from an index of the numbers' heads and trailing sequences (`forms.number_head`/`forms.number_seq`, one entry),
  not from every record of the form — except after a head that ends in a digit (a prefix such as «R2» without yearly
  numbering), which the index does not hold as a head: those numbers are read from the form's records, as before.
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
  sets or removes only variables they read. The files in the fields of a case's records (grid cells too) are served
  (`Api/CaseFileAccess.cs`) to whom a page of the case shows them in their field, as that page's own code reads it:
  any task page of it to whoever may see the case (`ProcessQueries.InstanceRights`; `ProcessEngine.ReadTask` without
  their draft: the step's hidden fields left out, the form's hidden fields too, sensitive values masked without
  `ViewSensitive`) — so whoever did a step keeps the files it showed them —, the start form's states to its initiator
  (`ProcessEngine.ReadStart`), the variables to its monitors (`ProcessEngine.ReadCase`); none of a record in the
  recycle bin, or of a form there, nor through a page of another form than the record's. It never widens the form's own
  rule (`FormBlobAccess`: readers of the record). A step reads and saves the case record («رکورد پرونده») only when its
  form is the case record's (`ProcessEngine.RecordOf`, also for the case data's rules, `CaseData.RulesOf`): a step of
  another form — made before the case had a record (parallel steps of different forms: the first to save one fixes the
  case's form) or given «رکورد پرونده» by the designer — keeps a record of its own, as in mode «رکورد جدا».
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
  logs to `<data>\logs\llama-*.log`. Separate processes for chat, embeddings and reranker. A model's own args and the
  settings' `extraArgs` (allow-listed, `LlamaServerArgs`) go after the planner's: an option they name, however spelt
  (short or long name, a switch or its «no-» form), replaces the planner's, and each option goes once — the last given,
  the settings' after the model's (`LlamaServerArgs.Once`); tensor overrides (`-ot`) and `--chat-template-kwargs`, which
  llama-server adds up, go once with all of their values. The allow-list is the bundled build's (`packaging/deps.json`,
  checked against its `--help`): an option it no longer knows would stop every role at start, so it is refused on save
  and dropped at launch with a warning (`--mlock`, `--no-mmap` — its `-lm`/`--load-mode` now —, `--defrag-thold`,
  `--attention`); flash attention (`-fa`) is saved only with its value (on, off, auto), and one stored without goes as
  `-fa on`. The load mode (`-lm`) is one of the build's — auto, none, mmap, mlock, mmap+mlock or dio, one in capitals
  passed in lower case — and an option that takes a value never goes without one (llama-server would take the next
  argument as its value, or stop): either is refused on save with what it may be and dropped at launch with a warning.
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
  (draft → pending → published, `ApproveItems`), metadata columns per library (typed, using the form field types;
  help text and a default value that fills new documents; a **required** column holds whenever readers could see
  the document — an upload published at once, a new major version, a submit or an approval is refused (422 per
  column) without it, only a draft never published may lack it), metadata entered on upload (the `metadata` field,
  applied to every new document of that upload), bulk edit of columns and tags (`PATCH /api/documents/bulk`, each
  document checked and saved on its own, the refused ones reported with status and reason),
  tags, recycle bin in two stages (SharePoint style): a deleted document or folder waits in its library's bin, where
  its people restore it; emptying it there moves it to the **workspace's bin**, which only the holders of «مدیریت
  فضای کاری» (`ManageWorkspace`) see, restore (back to the library's bin) or delete for good. A folder's entry takes
  what was deleted with it (restored, emptied and deleted for good with it, never by its own id). A library is deleted
  only by them, who type its name (`DELETE /api/libraries/{id}?confirm=<name>`, compared like search text), and
  waits in the workspace's bin (`GET /api/libraries/recycle-bin?workspaceId=`, `POST …/recycle-bin/restore|purge`);
  a library restored after its key was reused comes back under a free one. Deleting for good removes the rows,
  securables, chunks and the files on disk nothing else uses (`BlobStore.Collect`: a blob another row still points
  at stays, the file goes with the last blob of its content); a library is deleted for good in batches by the
  `docs.library_purge` job, and the daily `docs.purge` job empties both stages after the retention period. Old
  versions removed by the library's version limit or by hand take their files too.
  Upload (single/multi/zip), preview (PDF in browser, text, images),
  download (audited; `ExportData`). Document files are served only by the documents endpoints (`/preview`,
  `/download`, which apply the document's own access and audit), never through `/api/files`.
  Every access is audited: a download each time; a read — the file shown (`/preview`, `documents.previewed`, each
  request whatever range it asks for), the
  extracted text (`/content`, `documents.viewed`), a model given its passages for an answer (`documents.ai_used`) —
  once per person, version and ten minutes (`DocumentActivity`); changes and permission changes with the change. The
  document's **activity** («فعالیت», `GET /api/documents/{id}/activity`, newest first, paged) lists them for holders of
  «مشاهدهٔ ممیزی مورد» (`ViewAudit`) on the document and of «مشاهدهٔ رویدادنگار» who see it: who, when, what, which
  version, the comment given and the names of the columns a change touched — never their values, addresses or browsers.
- **Ingestion (lane `ingest`, job per document version):** text extraction — PDF (PdfPig; Persian RTL word order
  fixed per line), DOCX/XLSX/PPTX (OpenXml), TXT/MD/CSV/HTML, images (OCR is a later step, mark `skipped`);
  Persian normalisation for indexing only (display keeps the original; `DocText.IndexNormalize` ↔ `docs.index_text`:
  the core search form, in which a word written with or without its hamza carrier — «رئیس/رییس», «مسئول/مسؤول/مسوول»,
  «مسائل/مسایل» — is the same word, without zero-width joiners and direction marks); structure-aware chunking (headings,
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
  summaries of documents (Background), "ask this document".
  Without embeddings (no model): full-text + trigram only, still with citations.
- **Summaries (`SummaryJob`, `docs.summarize`):** of the whole version readers see, kept with it
  (`summary_version_id`); automatic per library («خلاصهٔ خودکار»: switched on, the documents already there are
  summarised as bulk work, fed by one `docs.summarize-library` job within the AI lane's bulk caps) or asked for
  («ساخت خلاصه»). A document longer
  than one call (`SummaryJob.BatchChars`, 6,000 characters ≈ 2,400 tokens: within the smallest context the gateway
  uses by default, 3,000 tokens under memory pressure and a laptop's 4,096 per slot, so the gateway never cuts it) is
  summarised by map-reduce with one model call per run of the job: batches of consecutive chunks that end where a
  chapter begins (a chunk too long for a call is cut into parts at spaces; every character is read once), their
  partial summaries merged a few at a time as they pile up (`SummaryJob.Fanout`), then the summary of the whole from
  the partial summaries of all its parts — never from its beginning only. The state lives in the job's payload: a
  restart or a busy model resumes where it stopped, a new version or a re-index starts again. A model that wrote nothing
  is asked once more before a short document is left without a summary. The document's `summarizing` (`{status, done,
  total}` of a queued or running summary) lets the summary tab say how far it has got.
- **AI governance (`AiGovernance`):** a library's AI switch (`settings.aiEnabled`) is **off for a new library**;
  its documents reach a model only while it is on — answers («پرسش از اسناد», "ask this document"), summaries
  (automatic or asked for), embeddings and the reranker: while it is off they are not embedded (turned on, the
  `docs.embed-sweep` job embeds what is there; turned off, the vectors made meanwhile are kept but not used) and plain
  search finds them by full text and trigrams only. Its **classification** (`settings.sensitivity`: public | internal | confidential | secret, also
  written to `iam.securables.sensitivity` of the library and of its folders and documents with their own
  permissions, which the access reports show): confidential and secret libraries never reach a model — no answers,
  summaries, embeddings or reranking — and their AI cannot be turned on; plain search still finds their documents
  for their readers (full-text and trigram). `settings.aiExcluded` names users, groups, units (with their sub-units)
  and roles for whom the AI of the library is off (their searches of it use neither vectors nor the reranker). Changing the switch, the classification or the exclusions needs
  «مدیریت دسترسی» (`ManagePermissions`) on the library (on the workspace for a library created with them) and is
  audited (`documents.library_ai_enabled` with the review's findings, `documents.library_ai_disabled`,
  `documents.library_classified`); only those holders get the exclusions in the library's settings, and a change
  that leaves the three keys out keeps them. Before the switch is turned on the settings show the **access review**
  (`GET /api/libraries/{id}/ai-review`): the read grants on the library's ACL with the people behind each, grants to
  everyone or to large groups (≥ 100 people or half of the active users) and the number of folders and documents with
  their own permissions. Libraries and documents carry `aiOff`, the Persian reason the AI is not open to the person.
- **API** `/api/libraries`, `/api/documents`, `/api/rag` (search, ask SSE, conversations).
- **Web:** workspace tab «اسناد» (with the workspace's recycle bin for its administrators), library page (folders,
  list, upload, metadata, versions, check-out, permissions, the library's recycle bin), document page (preview, versions, metadata, summary, ask), nav «پرسش از اسناد» (insights) chat
  page with citations that open the document.

## 5. Reports, dashboards & analytics — owner: reports
Server `Modules/Reports/**` and `Modules/Analytics/**`, web `web/src/modules/reports/**` and
`web/src/modules/analytics/**`, tests `tests/Raval.Tests/Reports/`. Migrations `04xx`.

- **Semantic layer:** datasets with Persian labels — system datasets (process instances, tasks, activity log,
  documents, users, audit (admins only), AI usage (admins only)) and one dataset per published form (fields from
  the form schema via `IFormRecords.Fields` or by reading `forms.form_versions` directly: types → dimension/
  measure, select options → labels; a form with a workflow also has `resolvedAt` «تاریخ انجام» (`$resolvedAt`) and
  `statusCategory` «دستهٔ وضعیت» todo/doing/done of its status, read like the status field — `docs/spec/WORK.md` §G).
  Every dataset defines its **row security** (forms: `AccessService.Rows` +
  row filters + item ACLs; processes: monitor permission or participation) and masks sensitive fields.
- **A form's case columns:** each form dataset reads the case its record was saved in (`left join bpm.instances i on
  i.id = r.process_instance_id`, left out of a query that reads none of them): «شمارهٔ پرونده», «وضعیت پرونده»,
  «مرحلهٔ جاری پرونده» (its open or waiting tasks, a list field), «شروع/پایان پرونده», «مدت پرونده» (hours), «تأخیر
  پرونده», «وضعیت موعد پرونده», «پایان به‌موقع پرونده» (0/1, averaged as a share) — keys `caseNumber` … `caseSlaMet`
  (`_case…` when a schema field has the name). They follow the process module's rule, not the record's: on a record whose
  case the viewer may not see (`ProcessScope`: monitoring, the case's own ACL, taking part) they read as empty in
  filters, measures, time ranges and sorts and show «••••••» in groupings, lists and exports (`Scope.Withheld`;
  result columns say `withheld`, only their real values drill, and a filter's value list leaves the mask out). Their
  words never choose the form in a question (`FieldDef.Related`): «درخواست‌های در جریان» stays about cases,
  «درخواست‌های وام در جریان» is the form's records whose case is active.
- **Query spec** (JSON): `{dataset, dimensions:[{field, bucket?: day|week|jalali_month|jalali_quarter|jalali_year|hour}],
  measures:[{field?, agg: count|count_distinct|sum|avg|min|max|median|p90|formula, filter?, window?, formula?,
  format?}], filters: Condition, having?: Condition on m0…,
  timeRange?: {field, last?: n days | jalaliYear | thisMonth…}, sort, limit, compare?: previous_period}` compiled
  to parameterised SQL (never string-concatenated values; identifiers only from the catalogue), with statement
  timeout and row cap; results cached briefly per (spec, ACL set).
- **Lists («فهرست»):** a spec without measures reads the rows themselves (`QuerySpec.IsList`): its dimensions are
  the columns (up to 20, any field the viewer sees; a list field's values one cell, its labels joined «، »; dates as
  Jalali labels, with the time when the field has one), ordered by its `sort` (else newest first by its first date
  column) and then by every column (a stable order: pages neither repeat nor skip a row), `limit` up to the row cap.
  It is compiled with the same scope, filters, RQL, period and masks as figures, so it lists what the records list
  shows its reader: a masked field may be a column (shown masked) but no filter, and a sort on it — or its org unit
  opened (`under`: the rows of the unit's tree) — leaves out the rows whose value the viewer may not read. On screen a
  list is read a page at a time: `POST /query` and `POST
  /{id}/run` take `offset` and `pageSize` (50 by default, at most 500) and answer `total` (all pages' rows, no more
  than the limit), `offset` and `pageSize`; a dashboard widget shows its first 10 rows and links to the report; the
  Excel export and scheduled deliveries carry every row (a number as a number where its value is shown, everything
  else as text). The catalogue gives each dataset its `listFields`, the columns a list starts with. NL:
  «فهرست/لیست/ریز/جزئیات/اسامی» ask for a list unless the question asks for figures («تعداد/مجموع/…», «به تفکیک …»,
  «۵ شعبه برتر» is a ranking); «۱۰ وام …» keeps ten rows.
- **Calculated measures:** a measure may count or aggregate only the rows its own `filter` keeps (a condition in the
  shared language: `agg(…) filter (where …)`, under the report's rules — no masked or unfilterable field, the row scope
  as always), be shown as its group's share of every group's total (`window: percent_of_total`) or as a running total
  along the report's continuous time grouping, apart for each value of the other groupings (`window: cumulative`),
  both of a count or a sum; or be a **formula** (`agg: formula`, `formula: "m1 / m0"`, `format: integer|decimal|
  percent|currency`) over the report's other measures — `m0`, `m1` …, numbers, + - * / (× ÷), parentheses —, parsed
  into a tree (`Formula.cs`, mirrored by web `formula.ts`) and never spliced as SQL text: each measure is its own
  aggregate expression, each number a parameter, a division by zero no value. A formula reads no share or running
  total and no date, and no measure reaches itself; a masked field is still only counted. `having` is a condition on
  the measures' values (fields `m0` …, comparisons, «بین» and empty only): it chooses the groups listed as a limit
  does — totals, subtotals, shares and running totals stay those of every group the spec reads. Filled-in gaps,
  «سایر», comparisons and subtotals keep to them (a running total carries over an empty month, a formula is
  worked out over the filled row, «سایر» only for measures whose groups add up). A value too long for a decimal (a
  formula's) answers 422. NL: «نرخ/درصد X» (X a condition the question names: the rate of approvals, of overdue
  cases) is a percent formula of two counts, the first counting what X keeps (a yes/no field: its average);
  «سهم/درصد هر …» with nothing to rate is each group's share of the total; «تجمعی» a running total along time (by
  month unless a bucket is named); «انباشته» (not «تجمعی») is a stacked chart. Builder: each measure's key, «شرط»
  (its own condition), «نمایش» (مقدار/سهم از کل/تجمعی), «فرمول» with its format, «شرط روی سنجه‌ها» (a percentage
  entered in percent); a measure a formula reads cannot be removed, one before it renumbers the formula, sort and
  conditions. A saved report's goals and series follow its measures (`Visuals.Moves`): a measure by what it
  aggregates, its condition and display; a formula by what it works out.
- **Drill («جزئیات»):** a click on a group — a chart's mark, a table's row, a pivot's line, cell or total, a tile, a
  gauge — opens its details (web `drill.ts`, `ReportView`): the viewer's own report with the group's values as
  conditions (a list field's value as «شامل», no value as «خالی»), its time bucket as the period (the bucket's Jalali
  year, quarter or month, a week's or day's days; at the edges of the report's period only the part inside it; a bucket
  of another date field as a condition on its days), grouped by the next level: the finer bucket (سال ← فصل ← ماه ←
  روز، هفته ← روز), the units under an org unit (`DimensionSpec.Under`: grouped by the unit directly under it, each a
  subtree total, rows outside its tree left out; the unit's own rows — at it, not under it — are a group of their own, a
  value equal to the unit with no units under it to open, whose rows a module's list reads), the field after it on the
  report's drill path (`QuerySpec.Drill`,
  «مسیر جزئیات», up to 8 groupable fields the viewer sees unmasked), else the report's next grouping; a group without one
  offers the fields to group by. «سایر», a masked grouping, an hour/weekday bucket and a list's row open nothing. Each
  level sits under a breadcrumb back to «همه», offers its other groupings and its rows («ردیف‌ها»: the rows its measures
  count — the condition of their own they share ANDed to the filters; where they count different rows, the rows any of
  them counts, «ردیف‌های همهٔ سنجه‌ها»; server `DrillService.MeasureRows` ↔ web `measureRows`): `POST
  /reports/drill-through {spec}` answers `{target, path, rql}` — `records` (`/forms/{id}/records?rql=`, the form's
  records list) or `cases` (`/cases?rql=`, every case the viewer may see of any status; `GET /api/instances?rql=` reads
  RQL on the cases report's fields, ANDed to the list's own visibility) with the same rows said in that list's RQL, so
  that list's own row security applies; `list` (another dataset, a field that list does not know, an org unit opened:
  no condition says a tree) and the report lists the rows itself (`under` in a list only keeps to the tree). A drilled
  level is an ad-hoc query of the viewer (exported only where the report it came from may be). A dashboard's widget opens
  its group in a drawer. Process analysis names the cases behind its figures: a path's latest cases and a step's
  slowest (ten each), an open task's case, as links to the case page (which checks access itself).
- **NL → report:** Persian question → spec via LLM constrained by a JSON schema built from the catalogue
  (dataset/field enums), validated, executed; **rule-based Persian fallback** without AI (dataset/field
  names, «تعداد/مجموع/میانگین/بیشترین/کمترین», «ماهانه/فصلی/سالانه/روزانه», «امسال/ماه گذشته/۳۰ روز اخیر»,
  «به تفکیک …», chart words «دایره‌ای/میله‌ای/خطی/…»; it recognises the names of units, people, processes and of
  the libraries the person's own library list shows — another library's name is not recognised, so a question cannot
  tell whether it exists). Chart recommendation heuristics; narrative insights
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
  there) and are dropped otherwise. Never polished when the report uses a
  sensitive field, nor when its rows hold documents a model may not be given (a library whose AI is not open to the
  person: the facts of the rows a model may read must be the same).
- **Visuals (ECharts):** KPI card, table, pivot, bar/column (grouped/stacked), line/area, pie/donut, scatter, bubble,
  heatmap (calendar too), funnel, gauge, treemap, sankey, radar, the map of Iran; Persian digits and labels,
  RTL legends. The **map of Iran** («نقشهٔ ایران», chart `map`) colours one measure by a single grouping whose groups
  name provinces — by their Persian or English names or ISO 3166-2:IR codes, however written (Arabic yeh and kaf, alef,
  «استان», spaces and half-spaces: `Provinces.Match` ↔ web `lib/provinces`, both reading
  `tests/Reports/province-cases.json`) —, at least three of them and 80% of the groups («سایر» and empty ones aside);
  the advisor picks it for one numeric measure by provinces and names the groups that match none in its reason, and the
  web says under the map which groups it does not draw (those, and a second group of a province for a measure that does
  not add up; a count or a sum adds them). The map is bundled (`web/public/maps/iran-provinces.json`: Natural Earth
  admin-1, public domain, simplified by `web/scripts/iran-map.py`, which adds to Hormozgan Greater and Lesser Tunb —
  Natural Earth leaves them out — traced from NASA's SRTM 1″ elevations, public domain too; in the third-party notices;
  the Gulf's islands in `province-cases.json` — the Tunbs, Abu Musa, Kish, Qeshm, Kharg … — each lie in their province
  and no other: the script checks it before it writes the map, the server and web tests on the map), fetched from the server
  and registered (`echarts.registerMap('iran')`) the first time a map is drawn, on a sequential scale whose legend
  reads in Persian digits. Iran's 31 provinces are an option set (`Provinces.Options`: the code as the value, the
  Persian name as the label): «استان‌های ایران» fills a choice field's options with it in the form designer, and an org
  unit's «استان» (`attributes.province`, set on the organisation chart) groups a form's records by «استان واحد ثبت»
  (`orgUnitProvince`). The question words «نقشه», «روی نقشه», «نقشه ایران» ask for it («نقشه حرارتی/درختی» keep
  theirs). A **bubble** chart («حبابی») takes at most one grouping and three numeric measures — the first two on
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
  one, and the tooltip gives every value in its own format. Other charts show one unit at a time. **Colours**
  (`visual.colors` per measure column, `visual.categoryColors` per value of a grouping; set in «رنگ سری‌ها» by whoever
  may change the report — a row for each series, bar, part, stage, block, polygon, bubble or node the chart draws now,
  with the palette's tokens and «پیش‌فرض») are tokens, never a typed colour: the chart palette's eight hues in their
  order (`blue`, `orange`, `teal`, `yellow`, `pink`, `green`, `violet`, `red`: the slots of series without one) and
  `success`, `warning`, `error` (the goals' status colours), `info` (a calm blue) and `neutral` (a grey darker than
  «سایر»'s), each with a step for a light surface and one for a dark one (`ChartPalette` ↔ web `charts/colors.ts`, both
  reading `tests/Reports/chart-colors.json`, which names the text that reads inside each too). A value is named by its
  raw value, never its label: text as it is, a number as JavaScript writes it, yes or no as `true`/`false`, none as the
  empty text (`ChartColors.Key` ↔ `valueKey`). A measure's colour paints its series (bars, line, legend); a value's paints
  a second grouping's series, a pie's or donut's part, a funnel's stage (its text white or the ink, whichever reads on
  it), a treemap's block, a radar's polygon, a bubble and a sankey node, and the bars of a result of one measure drawn
  alone (no previous period beside them) each take their category's. «سایر» and the previous period stay grey;
  heatmaps, calendars, the map, gauges, tiles, tables and infographics keep their scales. The server refuses a word that
  is no token, more than 100 values or a value longer than 200 characters (422 «رنگ سری‌های گزارش درست نیست.», each
  error at `visual.colors.m0`, `visual.categoryColors.<value>`). A value's colour names the value, so it goes only with
  a run, and only for the values that run's result shows its viewer (`Visuals.ForResult`: none of rows a filter keeps
  from them, of a masked field or of data they cannot read); a report's or a dashboard's description has none (and a
  dashboard's leaves out the reports whose data its viewer cannot read). An editor saves the colours they were shown —
  one taken back to its default as `null` — and the server keeps those of the values they were not
  (`Visuals.KeepUnseenValueColors`). A **funnel** draws a single grouping's stages in their order, never by size — the result's `stages`:
  a select's options, process steps (`FieldDef.StageSql`) by where in their cases they come — with the conversion
  from the first and the previous stage; it takes 2–10 stages of an uncut result. **Goals** (a saved report's
  `visual.goals`, per measure column `m0`…, set in «هدف» by whoever may change the report): a target (green when
  met), a red line (amber between the two, red beyond; without one red as soon as the target is missed), `better:
  lower` to mirror it, the gauge's `min`/`max`, and up to 10 table cell rules (`gt|gte|lt|lte` a value → good,
  warning or critical; the first that holds wins, else the target decides). KPI tiles take the status colour and
  show «نسبت به هدف», gauges draw the red/amber/green track and a mark at the target, table cells their colours.
  The server keeps only what it knows of a visual (`Visuals.Clean`) and refuses a goal that contradicts itself
  (422; the same checks in `charts/goals.ts`). A visual is of its spec's measures: when they change, its goals,
  series, colours and chosen measure follow their measure (its aggregation of its field, the n-th of equal ones the n-th) to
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
  **Infographic** mode: KPI tiles + charts + narrative blocks, and numbers of its own — `stat` «عدد با نماد» (a big
  number with one of 34 bundled icons, and its change against the compared period), `pictogram` «نمادنگار» (10, 20, 50
  or 100 icons, a group's share of a count's or sum's total — or a percentage's own — coloured), `compare` «مقایسهٔ
  دوتایی» (two groups, or this period and the compared one, with how the first stands to the second) and `callout`
  «متن با عدد» (a sentence whose numbers are placeholders: `{value}`, `{total}`, `{share}`, `{prev}`, `{change}`,
  `{period}`, `{prevPeriod}`, `{count}`, `{top}`/`{bottom}` and their `.value`; `{value:تهران}` and share, prev, change
  of another group). Each reads one measure (`measure`, else the report's first) of its saved report at one group
  (`row`, by its label however typed; else the total) from the result as the one who sees it gets it — the dashboard's
  run for its viewer (`chart: kpi`), each recipient's own run for a scheduled delivery — so their scope and masks: a
  group their result has not is «—», never a number. No number is typed: the server refuses a callout's text with digits
  outside its placeholders, or a placeholder it does not know (422, with the reason the editor shows too); and so that
  the foot «اعداد از داده‌های سامانه» holds for everything on the page, every other text typed on it types no number but
  a year (`Infographic.TypedProblem`: four digits from 1300 to 1499 or 1900 to 2099 standing alone; a fraction, a
  percentage, a grouped number, a date or a time is refused) — a number widget's title (a stat's label, which its
  sentence repeats) on any page, and on an infographic every widget's title, a text widget and its own title, subtitle
  and description (`Infographic.CheckTyped` on create and update, also when a dashboard becomes an infographic with its
  widgets kept; 422 on `layout`, `title`, `settings` or `description`, the editor refusing the same as it is typed). The rules
  are `Infographic` (`Modules/Reports`) ↔ web `modules/reports/figures.ts`, both reading
  `tests/Reports/infographic-cases.json`; the dashboard's Excel file and the email of a scheduled delivery say each
  number widget's sentence (`Infographic.Sentence`) with the numbers of the one who gets it. The editor picks the
  measure and groups from the report's own result as the editor sees it and shows the widget before it is added. An
  infographic may lie on a fixed **canvas** (`settings.canvas`: `a4-portrait`, `a4-landscape`, `wide` 16:9; none: as
  wide as the screen): the page is drawn at that size (96 CSS pixels an inch, what does not fit is cut and the editor
  warns), printed on a page of that size without margins (`@page`, so «چاپ / PDF» saves a PDF of the page) and its image
  is that page at three times its size. A server-drawn PDF takes the page from `Infographic.CanvasOf` (millimetres) and
  the numbers from `Infographic.StatOf`/`PictogramOf`/`CompareOf`/`Fill`. Export PNG/PDF (client) and
  Excel (server, ClosedXML). Dashboards (grid layout, global filters), saved reports (securables),
  scheduled reports (Jalali schedule, email Excel through `notify` lane).
- **Scheduled delivery by email** (`ScheduleRunJob` → `report.scheduled` notification → `notify.deliver`): each
  recipient's email carries the totals of each measure they may see (with its change against the comparison period)
  and the deterministic narrative of **their own** result (`Narrative.Summary` → `data.summary`, laid out by
  `TemplateText.Summary`, escaped), and a link to their file. A schedule may choose «پیوست فایل به ایمیل»
  (`rpt.schedules.attach`, migration 0421, off by default): the file then goes with the email when the administrator's
  policy allows (`notify_delivery`: `emailAttachments`, default on; `emailAttachmentMaxMb`, 1–50, default 10 — files
  over it together stay behind the link), else the email says why. Only a file stored for that recipient and readable
  by them (`IBlobAccess`, as its download) is attached (`data.attachments`, at most 5), audited as theirs
  (`file.emailed`). Whatever file a delivery stores for the recipient goes the same way: `data.attachments`.
- **Data alerts** (`rpt.alerts`, `Alerts.cs`, «هشدار» on the report page): a measure column of a saved report
  (`condition.measure` m0…) crossing a value (`op` gt|gte|lt|lte, in the measure's own unit, a percentage as its
  ratio) or changing by at least a share against the previous period (`rise`|`fall`, the change as a ratio; the
  report needs a time range, and is compared with the previous period unless it compares with the previous year) —
  on its total, or on each row (`on: any`, the groups of a report by categories, «سایر» left out; of a report compared
  with another period, also the groups that period had and this one has not — `QueryResult.Gone`, not sent with a
  result — so a branch that stops recording is a fall of 100%; without a comparison a group with no records in the
  period is no row and is not checked). A count or a sum of no records is 0 for an alert (the database's sum of
  nothing is no number), so it falls by 100% and is below any positive line; an average, minimum or maximum of
  nothing is no number: nothing holds, and the alert's status says that the measure had no value. Checked every 15
  minutes, hour, 4 hours or day (`reports.alert.check` jobs, chained, re-queued by the reports tick) **as each
  recipient**: someone who may not open the report is not checked, and each is told only their own number (their
  row security and masks) by a `report.alert` notification (email/SMS as their preferences say) — the numbers only to
  whoever may take the report's data off the screen («خروجی و چاپ» on the report and its data, as below); the others
  are told that the condition holds, without numbers or rows, in the body and the data alike (`AlertRule.Plain`,
  `data.numbers: false`), and the alert's status names how many — at most once per
  cooldown (`rpt.alert_states`, one upsert per recipient, so concurrent checks tell once; a changed condition starts
  again). A check tells a recipient only while the alert is the one it read (on, and its `updated_at` the same, read
  `for share` with the claim): one edited, changed with its report, turned off or deleted while it ran stops and keeps
  nothing — its next check tells. Whoever opens a report may set one for themself; recipients other than oneself (users, groups, units)
  need «مدیریت گزارش», as schedules do; an alert is changed by its creator or the report's managers, and the others
  do not see it. A change that names no recipients (`recipients` left out; an empty list is oneself) keeps whom the
  alert goes to, so a reader's edit keeps the people a manager added to their alert: whoever may not name others
  keeps those (as they were named) or leaves them out, and adds nobody; the page shows them whom it goes to and
  sends recipients only from whoever manages the report. Nobody's alerts take another's room: a person keeps at most 20 alerts on a report, on or off
  (`AlertRule.MaxPerPerson`), and what is checked is bounded — 100 alerts on of one person on every report together
  (`MaxOnPerPerson`, counted as the creator's whoever turns one on) and 1000 of one report, everyone's
  (`MaxOnPerReport`); an alert that is off takes no room in those, and turning one on is counted as setting it. Each
  refusal (409 `too_many_alerts` | `too_many_enabled_alerts` | `report_alerts_full`) names the limit it hit; advisory
  locks on the report and the creator keep two saves at once from both taking the last place. Changes are audited
  (`report.alert_created|updated|deleted|checked`), each alert sent as the recipient's `report.alert_sent`; an
  archived workspace refuses changes (409) and its alerts are not checked. When the report's measures change, an alert
  follows its measure (`Visuals.Moves`) or stops with the reason; a deleted report's alerts stop. The page says a
  condition as the alert does (`describeAlert` with the report's `compare`, values by `figureText`, as `Fmt.Value` writes them: a
  change against «سال قبل» on a report compared with the previous year, an amount of a million or more in millions or
  billions), both sides checked against `tests/Reports/alert-cases.json`.
- **Exports, prints and images:** one rule for every way a report's data leaves the screen — Excel, scheduled
  delivery, a data alert's numbers, the server's PDF, the browser's print and PNG: «خروجی و چاپ» (`ExportData`) on the saved report or dashboard and on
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
  A **PDF** («PDF» beside «چاپ» and «اکسل») is drawn by the server (`ReportPdf` on `Core/Pdf`: no browser, Office or
  library of others draws it; HarfBuzz shapes the Persian text, the bundled Vazirmatn is embedded, and the text reads
  back — copied, searched, PdfPig — in its logical order): `POST /api/reports/pdf` (`{spec, title?, visual?}`, drawn
  as `spec.chart`), `GET /api/reports/{id}/pdf?chart=` (the chart on screen, else the saved one), `POST
  /api/reports/{id}/pdf` (`{chart?, visual?}`: in the colours of the visual on screen, saved or not) and
  `GET|POST /api/dashboards/{id}/pdf` (POST with the run's body: the period and unit the viewer chose; GET the saved
  ones), each by its Excel file's rule (403 «خروجی و چاپ», 404 for a report one may not open) and audited as it is
  (`report.exported` / `dashboard.exported` with `format: pdf`). It is what the reader may see — their rows, masks and
  totals, never anyone else's. Every page is headed with the organisation's name and logo («عمومی» settings), the
  title, «دوره:» and «تهیه‌شده در» with the Tehran time in Jalali, and ends with «تهیه‌شده برای» the reader and «صفحهٔ n
  از N»; numbers read as on screen (the web's formats, Persian digits). A report is its chart as the web draws it —
  bar/column (grouped or stacked), horizontal bar, line, area, pie and donut (eight slices, the rest «سایر»), funnel,
  KPI tiles, gauge (its share as a bar); any other chart (treemap, map, …) as its table alone —, in the colours its
  visual gives (the saved one's, else those the browser sends, checked as a saved one's are; light steps on paper), its rows with «جمع کل»
  (the database's totals; at most 1,000 rows, with a note that the Excel file has all; a page turned sideways for more
  than seven columns — a chart then takes at most what that page holds under its heading, a horizontal bar chart of many
  groups with thinner bars) and its summary; a dashboard is its description, its widgets in order (a KPI widget as its
  tiles) and its text blocks. A widget that does not run for its viewer is in its place under its own title, as the
  dashboard's page shows it: when they may not read its report or its data (the run answers 403/404 for it, security
  trimming) a quiet «دادهٔ این ابزارک برای شما در دسترس نیست» — in the muted colour on the page and in the PDF, no
  error colour —, any other failure its error: a widget broken for everyone among them (410 `widget_broken`,
  `ReportStore.WidgetData`), a warning on the page and in its PDFs — its report deleted, to whoever views the dashboard,
  or its form deleted, unpublished or not built, to whoever may change the dashboard (to a reader that data stays as
  quiet as data they may not read). A **scheduled delivery** sends an Excel file or a PDF of each recipient's own result
  (`format` xlsx|pdf on the schedule, xlsx by default; «فایل ارسالی»): the very file that recipient takes from the
  report or dashboard themselves (`ReportStore.DashboardSheets` makes both for a dashboard: its saved filters, its text
  blocks and KPI tiles; a dashboard of text blocks alone is delivered too, one with nothing its recipient may read is
  not), and its audit names the format.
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
- **API** `/api/reports` (catalogue, query, drill-through, nl, CRUD, export, printed), `/api/dashboards`, `/api/analytics/*`.
- **Web:** nav «گزارش‌ساز هوشمند» (insights): question box + generated chart + editable spec (manual builder:
  dataset, figures or a list of rows — «فهرست ردیف‌ها»: columns, their order, sorts and how many rows —, dimensions,
  the drill path «مسیر جزئیات», measures with their own conditions, shares, running totals and formulas, a condition
  on measures, filters, chart type), save; a click on a group drills into it; dashboards (a widget's group in a
  drawer) and infographic pages; «تحلیل فرایند» page (DFG/sankey, variants and bottlenecks with their cases,
  forecast, SLA risk with the case, the holder and a link to the task, workload, insights).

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
  see ACCESS.md), access reviews (snapshot of a securable's assignments, keep/remove decisions applied), API tokens
  (scopes by URL prefix; the live hub `/hubs/live` only with «live», and a live connection ends with its token or session),
  active sessions (list/revoke), "permissions of a user" report (all securables where a user/group has access)
  and an **oversharing report** (securables open to everyone/large groups, unique-ACL counts); these reports, the
  separation-of-duties violations and access review decisions export to Excel for auditors (see ACCESS.md).
- **Directory (LDAP/Active Directory):** settings section (server and fallback domain controllers asked in order by `LdapConnector`, port, LDAPS by default or StartTLS with the certificate checked — plain LDAP or an unchecked certificate only with the acknowledged test-lab opt-out `allowInsecureConnection`, bind DN/password secret,
  base DN, user/group filters, attribute map, default unit), test connection, `IDirectoryAuthenticator`
  implementation (bind as the user, create/refresh the user row, map groups), scheduled sync (users, groups,
  memberships, manager, department → org unit mapping), Windows SSO resolution (`DOMAIN\user`).
- **Emergency access (break-glass, `Core/Auth/EmergencyAccess.cs`):** local accounts a system administrator designates,
  seals (a server-made password shown once) and releases (`/api/admin/emergency`, tab «دسترسی اضطراری»); they sign in
  past the network policy and closed local sign-in, for short sessions without API tokens, and every sign-in is
  audited and alerted (`ISecurityAlerts`, implemented here by `SecurityAlerts`). `raval reset-admin` and
  `raval reset-security` are announced the same way (`BreakGlassAnnouncer`).
- **Two-step sign-in (`Core/Auth/AuthModule.cs`, `MfaPolicy`, `RecoveryCodes`):** TOTP enrolment, verification and
  switch-off; the «admins» policy covers everyone `Administrators.Is` counts. Ten one-time recovery codes are shown at
  enrolment and on request (`/api/auth/mfa/recovery-codes`, with a code) and kept only hashed; with one and the
  password a person replaces a lost authenticator app (`/api/auth/mfa/replace/start`, `/api/auth/mfa/replace`) on the
  account page, without a help-desk reset.
- Notifications delivery: the `notify.deliver` job (email via MailKit from `NotificationSettings`, SMS via the
  HTTP template), per-user preferences (in-app / email / SMS per kind), templates with variables. A notification's
  `data.summary` is laid out under the email's text and the files it asks to send (`data.attachToEmail`,
  `data.attachments`) are attached as the `notify_delivery` policy allows (see «Scheduled delivery by email», §5).
- Operations: nightly backup job (`pg_dump -Fc` via the bundled `pg_dump` path from `raval.json` db.pgBinDir +
  blobs mirror, retention from `BackupSettings`; its manifest and `core.backups.key_id` name the master key the dump's
  stored secrets need, never the key; a backup that would leave under 2 GB free on its folder's disk — the dump taken as
  large as the newest one written, scaled by how much the tables' data has grown since (`core.dump_sizes`, migration
  0510: every backup, export, `raval backup` and `raval export` records its dump beside the tables' data as it began;
  before any — an install upgraded from a version without the measures — the newest good nightly or manual backup of the
  last week as its row says, and without one a third of the tables' data and the tables of embeddings whole:
  `BackupService.DumpEstimate`, whose sizes
  lock each table as the dump does and so are read without the jobs' lock timeout, waiting as the dump would for a table a
  VACUUM FULL or an ALTER TABLE holds) and the files the mirror lacks — writes nothing and fails with the reason, told as
  `backup.failed`, naming a folder an earlier version kept in the settings as no longer used; so does a full export —
  the dump twice, in the package and beside it while it is written, and every attachment the database names — told to
  whoever asked for it; the room before a run being an estimate, the run also watches the disk while it writes
  (`RoomWatch`: rounds as often as a gigabyte a second, or twice the speed the disk was seen to fill, could take the room
  left; before each attachment the mirror copies and each entry of a package, which the page cache writes faster than
  any round, the room it takes is asked of the disk — `Reserve` — and one that would not leave 2 GB is not begun; and a
  check at each write's end) and
  is stopped — pg_dump killed, the copy ended — failing with the reason and taking away what it wrote, before the room
  falls under 2 GB (`raval export` and `raval backup` too, whose `--force` passes over the estimate and never over the
  watch); the disk is the volume the folder is on (`Volumes`: a mounted folder, a junction, a link or a
  share is measured as itself, never as its path's root; on Linux named by its mount, whose name the system lists with
  a space, a tab, a new line or a backslash escaped — read back), for the health page, the metrics and the alerts too; a run that
  fails takes away what it wrote — its dump and manifest, a mirror file's partial copy, an export's package —; once a
  run's file is made and its row says so, what follows never fails it (`BackupService.Housekeep`: retention, which keeps
  the last earlier good dump beside a backup's own however old, and of exports the newest only — the one before goes
  with a new export once past its days: a package holds the whole database and every attachment, and two of them would
  leave the next export no room —, and the sweep, which removes the partial files
  the server writes — in the folder itself by the names it writes them under (`BackupService.Stray`: a dump's and an
  export's `.partial` and an export's dump beside its package, never another program's or an administrator's `*.partial`
  there), and in `blobs/**` — that a crash left a day ago or more, follows no link or
  junction, passes over a folder it may not list and never enters another folder there, such as a `raval backup` or
  upgrade folder; what goes wrong is logged)), the master key's escrow (`KeyEscrowService`, migration `0601`: the key
  encrypted with a passphrase — PBKDF2-HMAC-SHA512 600 000, AES-256-GCM, `MasterKeyEscrow` — taken and tested by a
  system administrator in the browser, never by an API token, the file downloaded and never stored, audited
  `system.key_exported` / `system.key_escrow_verified` / `system.key_escrow_refused`, security officers told
  `system.key_exported`; health check `key_escrow` warns until the key in use has one), retention cleanup job
  (`RetentionSettings`), audit verify weekly, health checks endpoint for the admin page (db, disk, queue, AI, backup
  age, key escrow, certificate expiry, email and SMS whose deliveries fail),
  health alerts (`HealthAlertService`: every server every minute, disk / stuck queue / jobs out of attempts / lasting
  memory pressure / AI down / certificate expiry / email or SMS failing for 15 minutes with none going — a delivery
  that fails for good, such as a host `OutboundGuard` refuses, ends its job without a retry, so `DeliveryHealth` tells
  it with the newest error and the outbound.allowLocal entries a refused host needs, counted up to a cap; resolved by a
  delivery that goes, «ارسال اعلان آزمایشی» (`TestKind`: every channel that is on, whatever the templates and
  preferences say, past the quiet hours; the answer says which channel cannot reach the presser) or a direct test send
  that goes, and started again by a save that changes one of the channel's own settings in either notification
  settings section (`DeliveryHealth.SettingsOf`, read from `core.settings_history`: a save that changes nothing, only
  the other channel, the email footer or the quiet hours resolves nothing) —, throttled per key in
  `core.health_alerts`, notification kind `system.alert`; `raval setup` warns of the hosts the settings name that the
  guard refuses, with those entries, `OutboundHosts`), the queue's dead-letter view (`DeadLetterService`: failed and dead jobs grouped by kind and error
  signature, audited bulk retry and discard, job data with secrets masked), metrics
  in Prometheus text (`/api/admin/metrics`), anonymous probes `/api/health` (database round trip on the probe's kept
  connection, and every 30 seconds a new connection as the pool opens one: refused — a changed password, connections
  switched off, the connection limit — the database is down, by its SQLSTATE; only slow, it is not) and
  `/api/health/ready` (its own new connection refused: the database check critical, never an error of the probe; what
  else it cannot read: a warning, logged once), backpressure (`Backlog`: work a person asks for is refused with 429 `queue_full` past the
  person's or the lane's backlog cap, automation runs wait in line; `HeavyWork`: server-wide lines for file
  imports/exports, report runs and drafts made from a description — the last, `DraftLine`, taken by the agents for
  their reading and compiling only, a model waited for outside it, two drafts in hand per person —, 429 `busy`).
- **Web (admin, group «مدیریت»):** users, groups, org chart, roles, skills and capacity («مهارت‌ها و ظرفیت»), permission levels editor (catalogue),
  system root permissions (global levels) via PermissionsPanel on the system securable
  (`00000000-0000-0000-0000-000000000001`), security policy, directory, notifications, calendar & holidays,
  storage, backup, the master key's escrow («کلید اصلی»), the hardware tier («سخت‌افزار»: the laptop decision and why, what each tier sizes, a system administrator's change of raval.json's resources.profile with a restart of the service), retention, database statement limits by path, queue console (lanes, pause/resume, jobs, retry/cancel, failed and dead jobs by group, a job's data, time limits per lane and kind, backlog caps per person and per lane with the hardware's defaults), resource monitor (live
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
  + extensions (`vector`, `pg_trgm`, `citext`, `pgcrypto`), migrations (an upgrade's after a safety dump into the
  backups folder's `pre-upgrade-<time>`, under the backups' room rule — refused before it is written when a measured
  size (`BackupService.NextDump`: a dump recorded, or a good backup of the last week) leaves under 2 GB or the disk is
  under 2 GB already (a database never measured is not refused on the guess from its tables' data, two or three times
  the dump, which held upgrades on disks the dump fitted), watched while written, its folder taken away when it fails,
  its size recorded once migrated; `--no-backup` skips it; until the run has migrated, the data folder holds
  `setup-pending.txt` — written as setup starts on an existing installation, the installer having replaced the program
  — and while it does neither the server's start nor `raval migrate` applies pending migrations (`SetupPending`: the
  start fails and says why, `raval migrate` exits 2), so a server started after a failed setup never migrates without
  the safety backup; setup-error.txt and `raval status` say so),
  TLS (bank PFX or a generated
  self-signed certificate for the host name), app service `Raval` (`sc.exe`, virtual account, delayed auto
  start, recovery restart, depends on RavalDB), firewall rule, `setup-url.txt` with the first-run link, model
  files found next to the installer copied to `<data>\models`. `raval uninstall [--purge]`, `raval status`,
  `raval backup [--out] [--no-blobs] [--force]` (raval.json copied without its secrets: no backup holds the master key;
  like `raval export`, it writes nothing the estimate says would leave under 2 GB free on its folder's disk unless
  `--force`, and forced or not it watches the disk while it writes — pg_dump killed, a file not copied — and takes its
  folder away once stopped; `--force --no-blobs`, the dump alone, records the dump's size when the estimate refused the
  nightly backup; it names its folder once the estimate is done and claims it — `unfinished.txt` made in it as a new
  file, until the folder is whole, and the folder holding nothing else — so a run of the same second with the same
  `--out` and label, as `raval export` of the same `--out` whose file it claims the same way, leaves the other's work as
  it is and writes nothing, exit code 2), `raval restore
  <file>` (stops the service; a backup or a package restored as a package uploaded on the Operations page is, into
  `<db>__restore` as the application's account and swapped, `docs/spec/DEMO.md` §2.3; keeps the server's key for a
  backup of it, adopts the escrowed key of `--key-file` on other hardware, refuses before replacing anything otherwise
  unless `--keep-key`), `raval key status|export|verify`
  (the master key's escrow), `raval models list|import`.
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
