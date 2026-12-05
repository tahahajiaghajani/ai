# Raval modules — ownership, contracts and acceptance

The platform core (`server/src/Raval.Server/Core`, `App`, `Modules/Workspaces`, `web/src/app`, `web/src/lib`,
`web/src/components`) is shared. Each feature module below owns its folders; it may **use** core and the
contracts of other modules but must not edit files it does not own. Migration numbers follow the ranges in
`CLAUDE.md`. Every module ships server tests (`server/tests/Raval.Tests/<Module>/`) that use `TestApp`
(in-memory server on a fresh database, `FakeAiGateway`) or `TestDb`.

Base tables of every module already exist (`Migrations/0003_content.sql`); a module adds columns/tables in its
own migration files. Persian UI text everywhere; English code and comments.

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
  masking, audited) and Excel/CSV import with a column-mapping step and per-row errors, print view.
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
- **Decision tables (DMN):** editor + evaluator, hit policies UNIQUE, FIRST, PRIORITY, ANY, COLLECT (+ sum/min/
  max/count), RULE ORDER; input expressions and FEEL-like unary tests mapped to the condition language
  (`< 1000`, `[1..5]`, `"a","b"`, `-`); amount-based authority matrix example.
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
  (`summary_version_id`); automatic per library («خلاصهٔ خودکار») or asked for («ساخت خلاصه»). A document longer
  than one call (`SummaryJob.BatchChars`, 6,000 characters ≈ 2,400 tokens: within the smallest context the gateway
  uses by default, 3,000 tokens under memory pressure and a laptop's 4,096 per slot, so the gateway never cuts it) is
  summarised by map-reduce with one model call per run of the job: batches of consecutive chunks that end where a
  chapter begins (a chunk too long for a call is cut into parts at spaces; every character is read once), their
  partial summaries merged a few at a time as they pile up (`SummaryJob.Fanout`), then the summary of the whole from
  the partial summaries of all its parts — never from its beginning only. The state lives in the job's payload: a
  restart or a busy model resumes where it stopped, a new version or a re-index starts again. The document's
  `summarizing` (`{status, done, total}` of a queued or running summary) lets the summary tab say how far it has got.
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
  numbers (verified: every number in the text must appear in the result set). Never polished when the report uses a
  sensitive field, nor when its rows hold documents a model may not be given (a library whose AI is not open to the
  person: the facts of the rows a model may read must be the same).
- **Visuals (ECharts):** KPI card, table, pivot, bar/column (grouped/stacked), line/area, pie/donut, scatter,
  heatmap (calendar too), funnel, gauge, treemap, sankey, radar, map-less geo none; Persian digits and labels,
  RTL legends. **Infographic** mode: KPI tiles + charts + narrative blocks; export PNG/PDF (client) and
  Excel (server, ClosedXML). Dashboards (grid layout, global filters), saved reports (securables),
  scheduled reports (Jalali schedule, email Excel through `notify` lane).
- **Analytics (real data, no LLM needed):** process mining from `bpm.activity_log` (directly-follows graph with
  frequency/performance, variants, rework/loops, handovers between people/units, bottlenecks, conformance against
  the model's flows); forecasting (Holt-Winters/ETS with intervals) of case and task volumes; **SLA-breach risk**
  per open task (empirical remaining-time distribution per process+node, by business time) shown in the kartable
  via an API the process module can call; workload per person/unit and assignment suggestion (least loaded,
  fastest historical handler); anomaly detection (robust z-score/MAD) on daily metrics; an `insights` job
  (lane `reports`, daily) writing `rpt.insights` with Persian titles; LLM recommendations from those numbers
  (Background priority).
- **API** `/api/reports` (catalogue, query, nl, CRUD, export), `/api/dashboards`, `/api/analytics/*`.
- **Web:** nav «گزارش‌ساز هوشمند» (insights): question box + generated chart + editable spec (manual builder:
  dataset, dimensions, measures, filters, chart type), save; dashboards and infographic pages; «تحلیل فرایند»
  page (DFG/sankey, variants, bottlenecks, forecast, SLA risk, workload, insights).

## 6. Identity, administration & notifications — owner: admin
Server `Modules/Identity/**`, `Modules/Admin/**`, `Modules/Notifications/**`, web `web/src/modules/admin/**`,
tests `tests/Raval.Tests/Admin/`. Migrations `05xx`.

- Users (CRUD, enable/disable, unlock, reset password, force change, attributes for ABAC, manager, org unit,
  import from Excel/CSV, export), groups (local, dynamic rule with ConditionBuilder over user fields, nested,
  owners, members with expiry), org chart (tree editor, unit kinds, managers, codes, move), business roles and
  holders per unit, delegations (out-of-office), access requests (request → approve by managers of the
  securable), access reviews (snapshot of a securable's assignments, keep/remove decisions applied), API tokens,
  active sessions (list/revoke), "permissions of a user" report (all securables where a user/group has access)
  and an **oversharing report** (securables open to everyone/large groups, unique-ACL counts).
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
  access requests/reviews, reports of access, and a «راهنما» help page.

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
