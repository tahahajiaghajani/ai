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
  (`decisionKey`; its `decisionOutput` column, else `deadline`/`due`, else a one-output table's value), else an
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
- **API** (`/api/processes`, `/api/tasks`, `/api/instances`, `/api/decisions`): definitions CRUD, draft XML save,
  lint, publish, versions, start (with start form), instances list/detail (diagram highlight data, variables,
  history, tasks, incidents, committee minutes; `GET /api/instances/{id}/minutes/{minutesId}` for those who may see
  the case), cancel/suspend/resume/migrate/retry, kartable folders, task detail (form schema +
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
  numbers (verified: every number in the text must appear in the result set).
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
  holders per unit, **skills and work profiles** (`/api/admin/skills`: a catalogue of skills, each person's skills
  at levels 1–5, own working days/hours and capacity — kept by `ManageOrgChart`, people's entries also by
  `ManageUsers`, never one's own unless a system administrator; audited `org.skill_*`, `org.user_work_changed`),
  delegations (out-of-office), access requests (request → approve by managers of the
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
- **Web (admin, group «مدیریت»):** users, groups, org chart, roles, skills and capacity («مهارت‌ها و ظرفیت»), permission levels editor (catalogue),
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
