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
  restore, owner, Excel/CSV import and its preview), record comments, links (from either end), form design (its print
  templates too) and publishing, process design, publishing and archiving, decision tables, case comments and files, case starts by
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
  history, comments, export, import, ai/generate, ai/extract; prints `POST …/records/{rid}/print` (`{templateId?}` →
  the PDF) and `GET …/records/{rid}/prints`, templates `/api/forms/{id}/print-templates` (CRUD, `POST …/preview`), and
  `GET /api/verify/{token}` without sign-in.
- **Web:** workspace tab «فرم‌ها و فهرست‌ها», designer page (tab «قالب‌های چاپ»), form fill page (`/forms/:key/new`),
  records list page with views, record page (data, history, comments, permissions, «چاپ» with the templates and
  «چاپ‌های پیشین»), nav item «فرم‌های من» (work), and `/verify/:token` outside the sign-in and the shell (a module's
  `publicRoutes`).

## 2. Process engine & Kartable — owner: process
Server `Modules/Process/**`, web `web/src/modules/process/**`, tests `tests/Raval.Tests/Process/`.
Migrations `02xx`. Uses `IFormRecords` for task forms (mock it in tests until merged) and `FormRenderer`.

- **Modeling:** bpmn-js modeler (keep the bpmn.io watermark — its licence requires it) with a moddle
  extension `raval` (namespace `http://raval.ir/bpmn`) and an own RTL properties panel (AntD) for: user task
  (form key + version binding, per-step **field-state matrix** hidden/readonly/editable/required, assignment
  rule, candidate users/groups/units/roles, due duration in business time, reminders, escalation, allowed
  actions), service tasks (connectors below), script task (Jint), business-rule task (decision table key),
  gateways conditions (expression or ConditionBuilder), timers (ISO 8601 durations/dates, Jalali cron),
  messages/signals, call activity (process key + version binding latest/fixed), multi-instance
  (collection, element variable, completion condition, parallel/sequential). A **simple designer** too:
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
  (node mapping, audited, needs `ManageInstances`).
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
  (informational copy), **return** to previous step or initiator with reason, «در انتظار اطلاعات» that pauses
  the SLA, add comment/attachments, delegate. Delegation (`iam.delegations`) honoured in candidate resolution;
  audit "done by X on behalf of Y". **Maker-checker:** the initiator (and anyone who did an earlier step marked
  exclusive) cannot complete an approval step when `SecuritySettings.MakerChecker` is on.
- **Assignment rules:** user, candidate group/unit/role, role in the initiator's unit / branch («رئیس شعبهٔ
  آغازگر»), direct manager of initiator / of previous assignee, manager chain up N levels, expression, lane
  default, round-robin, least-loaded, same as step X.
- **Business calendar & SLA:** working days/hours (`CalendarSettings`) and holidays (`core.holidays`) for due
  dates in working time; SLA status on tasks/instances (on_track / at_risk / breached), reminders and
  escalations through jobs, notifications.
- **Numbering:** case numbers with Jalali year (`core.counters`).
- **AI:** generate a process from a Persian description (LLM → simplified JSON model → validated → BPMN XML
  with DI auto-layout, never auto-published), suggest the next assignee, summarise a case's history for the
  task page (only the case data the requester may read, never a sensitive field). A case's data is read through the
  forms of every case of its call tree (a call activity hands the variables both ways): their sensitive and hidden
  fields hold in each case, also after such a form is deleted, for summaries and AI service tasks alike.
- **API** (`/api/processes`, `/api/tasks`, `/api/instances`, `/api/decisions`): definitions CRUD, draft XML save,
  lint, publish, versions, start (with start form), instances list/detail (diagram highlight data, variables,
  history, tasks, incidents), cancel/suspend/resume/migrate/retry, kartable folders, task detail (form schema +
  field states + data), task actions, decisions CRUD + test. The case page gives monitors the variables as the
  case's forms let them read them (hidden fields left out, sensitive ones masked: `maskedVariables`), and a manager
  sets or removes only variables they read.
- **Web:** workspace tab «فرایندها», designer (bpmn-js + properties), simple designer, start page, kartable
  (nav «کارتابل», group work, with counts), task page, instance page (BPMN viewer with active/completed node
  highlight, timeline), monitoring list, decision table editor, a home widget «کارهای من».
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
  delivery, the server's PDF, the browser's print and PNG: «خروجی و چاپ» (`ExportData`) on the saved report or dashboard and on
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
  back — copied, searched, PdfPig — in its logical order): `POST /api/reports/pdf` (`{spec, title?}`, drawn as
  `spec.chart`), `GET /api/reports/{id}/pdf?chart=` (the chart on screen, else the saved one) and
  `GET|POST /api/dashboards/{id}/pdf` (POST with the run's body: the period and unit the viewer chose; GET the saved
  ones), each by its Excel file's rule (403 «خروجی و چاپ», 404 for a report one may not open) and audited as it is
  (`report.exported` / `dashboard.exported` with `format: pdf`). It is what the reader may see — their rows, masks and
  totals, never anyone else's. Every page is headed with the organisation's name and logo («عمومی» settings), the
  title, «دوره:» and «تهیه‌شده در» with the Tehran time in Jalali, and ends with «تهیه‌شده برای» the reader and «صفحهٔ n
  از N»; numbers read as on screen (the web's formats, Persian digits). A report is its chart as the web draws it —
  bar/column (grouped or stacked), horizontal bar, line, area, pie and donut (eight slices, the rest «سایر»), funnel,
  KPI tiles, gauge (its share as a bar); any other chart (treemap, map, …) as its table alone —, its rows with «جمع کل»
  (the database's totals; at most 1,000 rows, with a note that the Excel file has all; a page turned sideways for more
  than seven columns — a chart then takes at most what that page holds under its heading, a horizontal bar chart of many
  groups with thinner bars) and its summary; a dashboard is its description, its widgets in order (a KPI widget as its
  tiles) and its text blocks. A **scheduled delivery** sends an Excel file or a PDF of each recipient's own result
  (`format` xlsx|pdf on the schedule, xlsx by default; «فایل ارسالی»): the very file that recipient takes from the
  report or dashboard themselves (`ReportStore.DashboardSheets` makes both for a dashboard: its saved filters, its text
  blocks and KPI tiles; a dashboard of text blocks alone is delivered too), and its audit names the format.
- **Analytics (real data, no LLM needed):** process mining from `bpm.activity_log` (directly-follows graph with
  frequency/performance, variants, rework/loops, handovers between people/units, bottlenecks, conformance against
  the model's flows); forecasting (Holt-Winters/ETS with intervals) of case and task volumes; **SLA-breach risk**
  per open task (empirical remaining-time distribution per process+node, by business time) shown in the kartable
  via an API the process module can call; workload per person/unit and assignment suggestion (least loaded,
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
  page (DFG/sankey, variants, bottlenecks, forecast, SLA risk, workload, insights).

## 6. Identity, administration & notifications — owner: admin
Server `Modules/Identity/**`, `Modules/Admin/**`, `Modules/Notifications/**`, web `web/src/modules/admin/**`,
tests `tests/Raval.Tests/Admin/`. Migrations `05xx`.

- Users (CRUD, enable/disable, unlock, reset password, force change, attributes for ABAC, manager, org unit,
  import from Excel/CSV, export), groups (local, dynamic rule with ConditionBuilder over user fields, nested,
  owners, members with expiry), org chart (tree editor, unit kinds, managers, codes, move), business roles and
  holders per unit, delegations (out-of-office), access requests (from every refusal page and item menu, optionally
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
- **Web (admin, group «مدیریت»):** users, groups, org chart, roles, permission levels editor (catalogue),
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
