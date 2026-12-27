# Composer — a whole process from a Persian description («ساخت کامل با هوش مصنوعی»)

A designer describes a process in Persian. Example: «درخواست وام: متقاضی فرم را پر می‌کند، کارشناس اعتبارات شعبه بررسی
می‌کند، اگر مبلغ بیش از ۵۰۰ میلیون ریال بود رئیس شعبه تأیید می‌کند…».

The composer turns that into the whole process, ready to open in the designers:
- the **forms**, reusing what exists;
- the **BPMN** model;
- **who does each step**;
- **field states per step**, deadlines and conditions.

The designer sees a Persian preview, answers the questions the composer could not settle alone, and creates everything
with one click:
- the process is saved as a **draft**, which a person publishes;
- new forms are published as version 1, because a process can only refer to published forms.

Nothing is guessed silently. Every name, key, duration and condition the model proposes is checked by code, and:
- ambiguity becomes a question;
- what cannot be built becomes a Persian issue in the preview.

The design goal is "no errors". That comes from deterministic resolution, compilation, the linters and the questions,
not from the model.

The model ships with the installer and is small (Qwen3-4B Q4, CPU). Measured on descriptions like the ones below, it
invents deadlines, people and fields and leaves out stages, and it takes minutes. So the description is read **by rules
first** (§2.1), as a person's words with their grammar, and a model is asked only for what the rules leave open — in
small, schema-constrained calls with code in between, never one free-form agent with tools. What a model answers is held
to the text again. With a larger on-prem model, routed through an OpenAI-compatible provider, the same pipeline simply
gives better plans for the texts the rules are not sure of.

## 1. Parts and owners

Everything is in `server/src/Raval.Server/Modules/Composer` (namespace `Raval.Modules.Composer`). The shared contracts
are written before the build and are not changed by the workstreams:

| File | Owner | What |
|---|---|---|
| `Model/Plan.cs` | shared | `ComposerPlan` and its parts: what the agents produce, what the compiler consumes |
| `Model/Composition.cs` | shared | `Composition` (the compiled result = the preview), `ComposedForm`, `ComposedStep`, `ComposerIssue`, `ComposerQuestion`, `ComposerAnswer` |
| `Contracts.cs` | shared | `IComposerCatalog`, `IComposerDirectory`, `IPlanCompiler`, `CatalogSnapshot` and its records |
| `ComposerModule.cs` | shared | registers the three services above and calls `ComposerPipelineServices.Add/Map` |
| `Catalog/*` | **K** (knowledge) | `ComposerCatalog` (forms, fields, lists, processes, decisions, connections, skills the person may see), `ComposerDirectory` (people, groups, roles, units, skills by Persian name → the engine's assignment rule), `CatalogHints` (compact, relevant hints for prompts) |
| `Compile/*` | **C** (compiler) | `PlanCompiler` and helpers: field canonicalisation, form schemas, field states, conditions → expressions, amounts, block-structured steps → `SimpleModel` → BPMN, the linters, questions, the preview |
| `Reading/*` | **O** | the description read by rules (§2.1): `ComposerReader` (the entry), the texts put in order (`PlainText`, `SpokenText`, `NotesText`, `LadderText`), `ProcessText` (words, sentences, clauses, durations), `ProcessReading` (what happens, who, when; later instructions), `ActorReader`, `ConditionReader`, `LabelReader`, `ReadingPlanner` (the plan), `ReadingForms`, `KnownForms` (forms of the organisation the text names), `TextEvidence` (does the text say it?), `Lexicon` (the word lists several readers share; a reader's own lists sit in its file, made with `Lexicon.Set`/`Phrases` too) |
| `Pipeline/*`, `Store/*`, migration, settings, endpoints, job, commit | **O** (orchestration) | prompts and JSON schemas of the agents, the stage machine (a job in the `ai` lane), the no-AI path, repair and review loops, `bpm.compositions`, the API, commit (create forms + process), audit |
| `web/src/modules/process/composer/*` | **W** (web) | the composer page: description → progress → questions → preview (diagram, steps, forms, issues) → create |

## 2. The pipeline (orchestration, O)

A composition is a row of `bpm.compositions`. Its work is the job kind `process.compose`:
- lane `ai`, `OwnerId` = the person;
- the first enqueue and every requeue a person causes use `EnqueueOptions(Admit: true)`;
- `ShownFields`: `compositionId`, `stage`.

Each run of the job does **one stage**, saves the state and returns `Continue`, or `Done` after the last stage. A restart
or a time limit loses at most one stage. The stages:

1. **gather** (code). Load the person's `CatalogSnapshot` (`IComposerCatalog.Load`) and directory hints
   (`IComposerDirectory.Hints`: the roles, skills, unit kinds, groups and units the text names or comes near, up to five thousand units and two
   thousand groups; the text is read once for all of them, a name costing one pass over its trigrams at most). Store only what later stages need:
   the hints text and the snapshot's version stamp.
   The snapshot itself is loaded fresh by every stage that needs it, because it is cheap.
2. **structure** (rules; LLM, the process agent, when they are not sure). The description and the later instructions are read
   by rules (§2.1). A reading that is **sure** is the plan: no model is asked, there is no repair by a model and no critic,
   and the forms come from the reading too. Otherwise the process agent answers; its plan is held to the text (what the
   text does not say is taken out), both plans are weighed by how much of the text they hold, and the better one stays,
   once per description. A later instruction the rules follow changes the plan in place (steps keep their ids); one they do
   not follow goes to the model with the plan as it is, and is named in a note when nothing changed. The agent's input: the description, the person's later instructions and the relevant
   catalog hints (roles, groups, units, skills, unit kinds, existing processes). Output: the process structure, as the
   JSON schema in §4.1. Code parses it into `ComposerPlan.Steps`: ids made unique, unknown kinds mapped, lists clamped,
   branches only one level deep.
3. **forms** (code for a plan that was read; one small call for the process's name or what is entered at the start, when the
   text says neither; LLM, the form agent, for a model's plan). The agent's input: the description, the step list (id, name, kind, what each step enters) and
   the relevant catalog hints (known fields with their types, existing forms with their field labels, lists). Output:
   the forms of §4.2. Code parses them into `ComposerPlan.Forms`.
4. **compile** (code). `IPlanCompiler.Compile(who, plan, snapshot, answers, options)` → `Composition`. Compile resolves:
   - actors;
   - fields, canonicalised;
   - reuse of forms;
   - conditions;
   - BPMN, run through both linters.

   Its output also holds the questions and the issues.
5. **repair** (LLM, at most two rounds). Runs when the composition has errors whose `Code` is in
   `ComposerIssue.RepairableCodes`. The relevant agent gets its earlier JSON and the Persian issues, and answers the
   whole JSON again:
   - structure codes go to the process agent;
   - field codes go to the form agent.

   Then compile runs again.
6. **review** (LLM, once, the orchestrator's critic). Input: the description and a compact Persian summary of the
   composition (steps, people, information per step, conditions). Output: §4.3 issues.
   - A `high` issue sends one more round to the relevant agent, with the issue as its instruction.
   - The other issues become `info` notes in the preview.
7. **done**. Status `questions` when a required question is unanswered, otherwise `ready`.

**No model, or the setting is off.** The reading is used as it is, also when it is not sure: the notes say which words it is
not certain of. Only a text the rules cannot read at all goes to the heuristic planner, which builds the steps from the
sentences (approval words → approval steps, «اطلاع/پیامک» → notify) and the fields from the description's lists, as
`FormAi.FromRules` does. Compile is the same. The preview then says
«هوش مصنوعی در دسترس نبود؛ پیش‌نویس ساده‌ای از جمله‌های شرح ساخته شد.»

How AI errors are handled:

| Error | What the stage does |
|---|---|
| `AiBusyException` | `JobOutcome.Retry` after a short wait; the status line says «صف هوش مصنوعی پر است؛ کمی بعد ادامه می‌دهد». |
| `AiUnavailableException` | The heuristic for the remaining AI stages. |
| `ai_bad_output` | The heuristic for that stage only. |

**AI calls.** Every call goes through `IAiGateway.ChatJson`:
- `AiCaller(ownerId, "process.compose.<stage>", AiPriority.Interactive)`;
- `maxTokens` at most 3000;
- prompts fit the brownout context (`AiSettings.BrownoutContextTokens`, 3000), because hints are dropped first.

What reaches the model:
- **Allowed:** the description, the person's instructions and answers, and names from the catalog: roles, groups, units,
  skills, form titles, field labels and types, process names.
- **Never:** record values, people other than those the description names, or anything the person may not browse.

**Answers.** `POST …/{id}/answers` takes answers to questions and optionally a free-text instruction («مرحلهٔ حقوقی را
هم اضافه کن»):
- answers alone restart at **compile**, with no AI;
- an instruction is appended to `state.instructions` and restarts at **structure**. Every reading reads each instruction with the
  description (which `WaysText.Later` reads once for all of them), so a composition keeps at most 20 (`MaxInstructions`) of at most 8000
  characters in all (`MaxInstructionsLength`); past them the person is asked to write the description again with the changes (422).

**Running as the person.** The job builds the owner's `UserContext`, as bulk operations do for the person who started
them. Every catalog and directory read is trimmed as that person: if they lose a right mid-way, the next stage sees it.
Commit runs in the person's own request.

### 2.1 Reading by rules

`ComposerReader.Read` turns the description and the later instructions into a `ReadPlan`. It has no AI and asks nobody.
The names of the directory are made ready once for the whole reading (`DirectoryNames`: how each is said, and which begin with a word); no reader and no item of a list goes over all of them.

1. **The text is put in order**, each step leaving a text it does not concern as it is:
   - `TodayText`: **how it goes today, told before what is wanted** («الان خودپرداز که خراب می‌شود من زنگ می‌زنم … چیزی که می‌خواهیم این است که متصدی …»، «هر بار به من زنگ می‌زنند. از این به بعد رئیس واحد …»،
     «مشکل ما این است که …، پس …»، «فرض کنید …»), is no step: a note gives it back, so that nothing is lost in silence. What only opens the telling («روال اسقاط وسایل را به ترتیب می‌نویسم:») is the title. Who writes
     («من کارشناس رفاهم و …»، «تا من که رئیس حراستم قبول کنم») is kept for what they say of themselves later.
   - `MemoText`: **how official letters tell it**: «تصویب تا سقف … در صلاحیت کمیته منطقه بوده و مبالغ مازاد بر آن، پس از کمیته منطقه، به تصویب کمیسیون عالی نیز برسد» is one approval and a second above the limit («نیز» and «پس
     از» say that it comes on top); «مراتب به شعبه و از طریق پیامک به نماینده شرکت اعلام می‌گردد» is two notices; «پیش از طرح موضوع در کمیته، …» is the order the text has already; «کمیته منطقه» after «کمیته اعتباری منطقه» is the same.
   - `TalkText`: **what people say in another order than it is done**: «می‌ره کمیته، نه صبر کن، قبلش رئیس اداره باید بگه لازمه، بعد کمیته …»، «کلید رو توی هر دو حالت سرایدار تحویل می‌ده»، «هر کی که بهش ندادیم خبرش کنید و بگید
     چرا» (of every refusal), «یک ماه یا کمتره دیگه شلوغش نکن», «بیشتر از یک ماه که شد …».
   - `AskedText`: **information told as a question or a clause** («بنویسد مشکل چه بود و دستگاه چه ساعتی راه افتاد»، «می‌گوید چند نفرند و شهر محل خدمتش کجاست»، «معلوم می‌کند بینشان رایانه هست یا نه»، «… کم آورده یا
     زیاد»، «کاری که دارند») is the name of what is written down («مشکل، ساعت راه افتادن دستگاه»، «تعداد نفرات»، «وجود رایانه (بله/خیر)»، «وضعیت (کم، زیاد)»، «شرح کار»). What somebody may not have («نام تحویلدار (اگر
     بداند)»، «عکس را هم اگر داشت بگذارد») may be left empty. What the first form holds, told at the end («فرم اول این‌ها را لازم دارد: …»), is of the first form. What one case alone asks
     for is said of the information itself («گواهی پزشک فقط برای مرخصی استعلاجی»، «شماره گذرنامه (در صورت خارجی بودن)») and becomes its `When`.
   - `IfText`: **conditions and times said without their word**, as people type and speak: «ناقص باشه برمی‌گردونه، کامل باشه می‌ره برای مدیر مالی»، «قبول شد، به نگهبانی پیام برود، رد شد، فقط به رئیس واحد»، «هر کدام مخالفت
     کرد …»، «هر جا رد شد …»، «نامه‌ای که ایراد داشته باشد …»، «تیم توسعه که ساخت، …». What is wanted of a process is told in the present, so a verb of the past, or «باشد», in the middle of a sentence with what is done
     after it is a condition. What looks like one and is none says that something is done either way: «نتیجه هر چه بود …»، «چه تأیید شود چه رد …»، «…، حتی اگر رئیس شعبه مخالفت کرده باشد» are «در هر صورت …», after which a
     refusal goes on. **Whoever goes on where something is so and refuses where it is not decides there** («مسئول رفاه واحد خالی داشت شماره‌اش را می‌زند، نداشت ردش می‌کند»): that is their approval, with what they write in it, and no
     question to whoever asked, who cannot know it; a note says so. «مرخصی‌هایی که بیش از ده روز است نیاز به تأیید معاون هم دارد» is a condition too: only those, and besides whoever approved before.
   - `CasesText`: **what is wrong, told case by case with who sees to each** («اگر شبکه قطع باشد واحد ارتباطات رسیدگی می‌کند. اگر قطعه خراب شده باشد پیمانکار تعمیر می‌کند. اگر پول تمام شده باشد …»). Alone each would be a
     question of its own; together they are one choice, «نوع خرابی (قطع بودن شبکه، خراب شدن قطعه، تمام شدن پول)», made by whoever looked at it right before, or where the case begins. So with two kinds of one thing («اگر
     درخواست فوری بود …، اگر عادی بود …»). Only states nobody enters, told in one breath or of something that is wrong: «اگر سفر خارجی باشد …. اگر ویزا لازم باشد …» may both be so, and each is asked where every case
     comes by, never in a step that only some of them see.
   - `WorkedOut`: what is said to be worked out («مبلغ کل از ضرب تعداد در قیمت واحد به دست می‌آید»، «مبلغ کل (تعداد × قیمت واحد)»، «مالیات ۹ درصد مبلغ
     است»، «تعداد روز خودکار حساب شود») is taken out of the text first — it is nobody's work — and becomes a formula over the labels when all of them
     are read.
   - `TimeText`: everyday ways of saying when, in the few the rest knows: «فردای جلسه» is «یک روز بعد از تاریخ جلسه» where that day is entered, «هفته‌ای یک بار» and «دو روز یک بار» are «هر هفته»،
     «هر دو روز»، «۶۰، ۳۰ و ۷ روز قبل از تاریخ انقضا … یادآوری شود» is three sentences, «از تاریخ شروع سه ماه می‌گذرد» is «سه ماه بعد از تاریخ شروع», and a verb said once for two people told at
     two times is said for each («به کارمند و سه روز بعد به مدیرش یادآوری شود»). «در روز مراسم» and «وقتی تاریخ مراسم رسید» are «در تاریخ مراسم» where that is entered: the case waits for it. What no deadline can hold is
     told in a note and never stays among the words of what is entered: an hour of the day («تا ساعت ۱۴» is the end of that day, «تا ظهر روز بعد» a working day), a day of the calendar («تا آخر هفته»، «تا پنجم هر ماه»:
     none), a time before the case begins («حداکثر تا ظهر روز کاری قبل»).
   - `StartText`: the start told after what follows it («مدیر مستقیم تأیید می‌کند … درخواست را خود کارمند ثبت می‌کند»، «ثبت درخواست با کارشناس هر واحد است»، «شروع‌کننده کارمند است») goes before the first
     sentence that says what is done; read where it stands it would be the last step, and somebody else would begin the case. Whoever asks begins it even where a review is told before, after somebody else has registered what was approved, and
     with what they enter between who and the verb («درخواست را کارمند با مقصد و تاریخ ثبت می‌کند»، «این فرایند با ثبت درخواست توسط کارمند … شروع می‌شود»، «ابتدا کارمند …»). What is only decided before («اگر مبلغ … مدیر مالی تأیید می‌کند
     وگرنه رئیس شعبه»، a list of amounts and who approves each) begins nothing: whoever enters what is compared does. A report the employee writes at the end, where nobody says how it began, stays the end. «ثبت … توسط کارمند با مبلغ و شرح است» gives
     the first form its fields. Registered in an office («نامه دادگاه در دبیرخانه ثبت می‌شود با شماره و تاریخ نامه») is begun by that office, and so a fault somebody reports
     («سرایدار خرابی ساختمان را گزارش می‌دهد»).
   - `KindsText`: **the kinds of a thing, however they are told**. They are choices of a piece of information — «نوع مرخصی (استحقاقی، استعلاجی، بدون حقوق)» —, and what becomes of each is read after them (`ChoiceText`).
     Three things say what they are, in this order:
     - a sentence of their own («مرخصی سه نوع است: …»، «دو نوع وام داریم: …»، «خرابی‌ها بر اساس شدت به سه سطح تقسیم می‌شوند: …»، «نوع شکایت: کارت، تسهیلات، سایر»، «سفر داخلی است یا خارجی»، «… فوری است یا نه» where
       something is told of the ones that are not), or one that says them beside the information («نوع مرخصی را از بین … انتخاب می‌کند»، «شدت آن را می‌نویسد: کم، متوسط یا زیاد»، «شکایت را بررسی و دسته‌بندی می‌کند: …»);
     - **what is told of them later**: words listed in any sentence at all of which something is said afterwards, each alone, are the kinds («کارمند برای پارکینگ درخواست می‌دهد: روزانه، ماهانه یا سالانه. درخواست روزانه را
       نگهبانی …»). At least two are told of, or one and «بقیه را …». This is the way that needs no form of words, and it is why a list of fields or of papers is no list of kinds;
     - nothing but that («کارمند درخواست خرید می‌دهد. خرید جزئی را رئیس واحد و خرید عمده را کمیسیون معاملات تأیید می‌کند»): two cases of the thing that is asked for. What a thing is found to be («موجود بود … ناموجود بود»،
       «مدارک کامل باشد») and when it came are no kinds.
     Told one to a line after a colon («وام ضروری: رئیس شعبه تأیید می‌کند.»، «۱- عادی: …»، «برای وام مسکن: …»; `KindsText.Lines`), under a heading («انواع وام:»، «سطوح دسترسی:»), after the information they are of or for the thing that is asked
     for, they are the ways of one decision and no steps in a row; the name of a kind is nobody («مدیر سیستم: مدیر فناوری اطلاعات …»). Offices, stages and remarks before a colon stay what they are. A way that parts again in itself
     («… مدیر مالی، وگرنه رئیس شعبه») is doubted.
     The choices stand beside the information they are of where it is entered already, by whatever name («نوع وام»، «طبقه‌بندی»، «شدت»، «کاربری ملک»; «سطحش» and «نوع آن» are of what was just spoken of); else whoever starts
     enters them, in a sentence before anything is told of one kind. How much one of them says of itself in the list («وام ضروری تا سقف ۵۰ میلیون») is no part of its name, and a note says where to put it.
     Kinds told one by one («یکی تازه می‌خواهد اجاره کند، یکی کلیدش را گم کرده، یکی هم وارث صاحب صندوق است») are named by what each is («اجاره»، «گم کردن کلید»، …), and «اولی»، «دومی»، «نوع سوم» are said by those names. People are kinds
     of people («نوع متقاضی») only where what is told later goes by them. **What one kind alone must bring** («از دومی تعهدنامه می‌گیریم، رئیس شعبه …»، «استعلاجی گواهی پزشک می‌خواهد»، «و برای شرکت‌ها تصویر آگهی تغییرات») is asked of
     whoever begins, in that case; two kinds that need the same thing share its condition («[نوع مشتری] = گم کردن کلید یا وارث»), and what somebody else enters by the same name in another case is a field of its own.
   - `Bands`: kinds that are only amounts («خریدها سه دسته‌اند: کوچک (زیر ۵۰۰ میلیون)، متوسط (…) و بزرگ (…)»، «تا ۲۰۰ میلیون خرد است و بالاتر از آن کلان») are asked of nobody: what is told of «خرید کوچک» is said of its amount.
     So with the thing between the amount and the kind («تا ۵۰ میلیون خرید جزئی است و بالاتر از آن عمده»), the kind first («خرید جزئی یعنی تا …»), each in a sentence of its own, or with «اگر». «وام ضروری تا ۵۰ میلیون است و وام مسکن تا ۵۰۰ میلیون»
     says how much each may be, and those are chosen. What is compared is the information entered whose unit fits («تا ۳ روز»: «مدت سفر»، not «تعداد همراهان»), of several the one of that thing or the whole («مبلغ کل»); where none or more than
     one is left the sentence stays as it is and the reading is not sure. An amount of money nobody enters is «مبلغ», asked at the start with a note.
     «اگر مبلغ ۲۰۰ تا ۵۰۰ میلیون باشد» is «بین ۲۰۰ تا ۵۰۰».
   - `Moments`: **a time that is a day the case knows** — «تا تاریخ بازگشت»، «سه روز قبل از تاریخ سفر»، «در تاریخ شروع دسترسی را باز می‌کند»، «تا آن تاریخ»، «باید همان روز بررسی کند» — where that
     day stands among what somebody enters. Every pass of the reading knows how long somebody has, so such a time is written over as a length nobody says («۸۷۰۱ روز»), read as any other, and stands in
     the plan as the day it is (`PlanMoment`: «[تاریخ سفر] - P3D»، «[امروز]»: the day the step is given); every word the person sees has what they wrote. A sentence that only says how early
     something is asked for («مرخصی باید حداقل سه روز قبل از تاریخ شروع درخواست شود»، «… ۴۸ ساعت قبل از …») is no step but a rule of that day on the form (`PlanField.Check`: `>= [امروز] + P3D`).
     The day may be called by what it is the day of, said whole («تا شروع مرخصی» of «تاریخ شروع مرخصی»، «تا پایان مأموریت»), and may be entered earlier in the same sentence. «مهلتش تا دو روز قبل از
     تاریخ شروع است» is the deadline of the step it is said of.
   - `WhoseText`: **whose each step is**, told apart from what is done there: «مسئول تأیید، مدیر مالی است»، «تأیید را به مدیر مالی بسپار و خرید را به کارپردازان»، «مرحله دوم به عهدهٔ … است
     که …»، «برای مرحله تأیید … را بگذار»، «کاری برای … ساخته شود تا …»، «به کارتابل … برود و او …»; the blocks and lines of a stage («انجام‌دهنده: …»، «عملیات: …»، «ثبت درخواست، مسئول: کارمند،
     فرم: …»، «مرحله «ثبت سفارش»: نقش فروشنده، …»)، arrows («تأیید → مدیر مالی»)، notes of somebody and what they do and enter («کارشناس امنیت: ارزیابی ریسک (کم، متوسط، زیاد)، نظر»)، stages
     counted first and given to people by their number after it («چهار مرحله دارد: … . مسئول مرحله اول کارمند، …»)، and roles told of before anything is done («سه نقش داریم: …»). Each becomes
     what that somebody does («مدیر مالی تأیید می‌کند»), said where the step is told: at the stage of the list, at the sentence that tells the work without a doer, else where it stood.
     Works given to several people one after another are each their own, though it is said once that they are («مسئول مرحله اول کارمند، مرحله دوم مسئول تدارکات و … است»، «بررسی مدارک با کارشناس حقوقی است، صدور قرارداد با مسئول قراردادها و پرداخت با صندوق»).
     Somebody found for a work («یک نفر را برای بازدید تعیین کند. آن شخص …») is «مسئول بازدید», a person who is picked there and does what is said of «آن شخص». A condition said without «اگر» gets
     one («بودجه بالای ۲۰۰ میلیون تومان باید مدیر مالی هم تأیید کند»، «اختلاف نظر اگر بود …»، «هر شعبه‌ای خرابی داشت …»).
     Stages may be counted from the second or the third on, the request standing for the first («رئیس شعبه در فرم اول … . فرم دوم مخصوص اداره پشتیبانی است: …»، «مرحله چهارم هم مال واحد … است که …»),
     and «به مرحله دوم برگردد» is said by whoever does it. A note may say when it is theirs and what a refusal does («مدیر مالی فقط وقتی مبلغ کل از ۵۰ میلیون تومان بیشتر است: تأیید»، «تأیید (اگر رد
     شد برگردد به کارشناس آموزش)»): each becomes a sentence of its own. What only says why or whose the whole of it is («هر واحدی که بخواهد … باید مجوز بگیرد»، «تمدید بیمه‌نامه با اداره پشتیبانی
     است») is nobody's work; the second names the process. A verb said once for two times is said at each («نگهبانی موقع خروج ساعت خروج را ثبت می‌کند و موقع برگشت ساعت ورود را» is two steps), and
     «تصمیم به فروش یا نگهداری می‌گیرد» is a choice of the two that is entered.
   - `FormsText`: **which form is filled in at which step**, however it is told. Every form becomes one plain sentence where it is filled in — whoever does it, the form's name in
     quotes, and after a colon what it holds («کارشناس خرید فرم «استعلام» را پر می‌کند: نام فروشنده، قیمت») — so that no word of a name is taken for a work or a person. Read are:
     what it holds after the verb («… که شامل … است»، «که در آن … هست»، «که … در آن است»، «و توش … هست»)، before it («را که شامل … است پر می‌کند»، «را با … پر می‌کند»، «فرم گزارش شامل …
     را ثبت می‌کند»)، in brackets or after «فرم:» beside any work («مصاحبه می‌کند (فرم مصاحبه: امتیاز فنی، نتیجه)»، «- ثبت شکایت توسط اپراتور، فرم: …»)؛ information entered «در فرم تحویل»،
     «با فرم رسید»، «در فرم جداگانه»؛ a form told whole in any order («فرم دوم «ارزیابی» مال کارشناس است و شامل … است»)، a list of the forms before or after how it goes («فرم‌ها: ۱- …»)،
     forms by their stage, by who fills them in or by what is done there («فرم مرحله ۲: …»، «فرم کارشناس: …»، «فرم پرداخت: …»)، and what happens between them («بین فرم دوم و سوم مدیر مالی
     تأیید کند»، «بعد از فرم بررسی …»). «در همان فرم»، «در فرم مربوطه» and the form of the request are the case's own: nothing of them is information. «برای هر مرحله فرم جدا» makes each a
     form of its own. A text that tells of no form that way stays as it is.
   - `StagesText`: a process told as a list of works without verbs («۱- ثبت درخواست ۲- تأیید مدیر ۳- صدور کارت»، «مراحل: ثبت درخواست توسط کارمند، تأیید مدیر مستقیم، …»،
     «ثبت درخواست (کارمند) ← تأیید (مدیر) ← …»، «تأیید: مدیر مستقیم»، stages counted in one paragraph). Each stage goes on a line of its own and is said of whoever it names
     («توسط»، in brackets, after the work, «ثبت در دبیرخانه»); one that names nobody is said as something done («کارت صادر می‌شود»), so that it is a step somebody is asked
     for and never lost — called, and quoted in a doubt, by the list's own words («تحویل کارت به مشتری»), not by that sentence. Only a whole list of works is one: lines with details under them, of
     several kinds of mark or under somebody's name are read as they stand. A list on one line begins after its title («فرایند پرداخت خسارت: ۱- …») and **ends with the last stage's own sentence**: what is
     said after it is said of the whole, never of that stage. Semicolons part it as commas do. What is said of somebody after the list is of the stage that is theirs: what whoever asks enters is entered
     with the request («… ← پرداخت (اداره مالی). کارمند مبلغ و علت را وارد می‌کند.»), «مدیر مستقیم ظرف دو روز تأیید می‌کند» is how long that approval may take; what comes «در پایان» stays last.
     Three stages or more told one after another without a verb («کارمند درخواست را ثبت می‌کند؛ تأیید مدیر مستقیم؛ استعلام قیمت؛ خرید.») are a list too, and so is a sentence that only says what
     the whole consists of («فرایند خرید شامل ثبت درخواست توسط کارمند، تأیید مدیر مستقیم و … است»). One thing alone in brackets after a work is what is written there («پرداخت: اداره مالی (شماره سند)»). Where a text
     gives only the hands a case goes through («کارمند → مدیر مستقیم → کارگزینی»), whoever heads others approves, the rest see to it, and a note says that this was assumed.
     So with the hands told in one breath («متصدی باجه شروع می‌کند، بعد کارشناس اعتبارات و بعد رئیس شعبه»).
   - `PlainText`: letters written the same way; a title over the text becomes the process's name; what a writer takes back («نه ببخشید»), asks
     themselves («چه کسی تأیید می‌کند؟ رئیس شعبه.») or explains («یعنی …»); a list numbered inside one line gets its lines, and so do stages counted
     in one paragraph («در مرحله اول … در مرحله دوم …»); choices said in words («ارز گواهی که یکی از یورو، دلار یا پوند است») and what is said of
     information after its name («توضیحات که اختیاری است»، «فوریت با گزینه‌های عادی و فوری»، «درصد پیشرفت را از ۰ تا ۱۰۰ ثبت می‌کند») stand in brackets
     beside it. A unit that is chosen in the case has one name wherever it is spoken of («واحد مسئول و اولویت را مشخص می‌کند و به واحد مربوطه ارجاع می‌دهد. آن واحد …»: `OneUnit`).
   - `TableText`: the ways a table is said («جدولی شامل نام کالا، تعداد و قیمت»، «برای هر قلم نام، تعداد و قیمت را وارد می‌کند»، «فهرست کالاها را با نام، تعداد و قیمت هر
     کدام ثبت می‌کند»، «فهرست وسایل را وارد می‌کند، برای هر قلم شماره اموال، نام و سال خرید») become its name with what each row holds in brackets («اقلام (نام کالا، تعداد، قیمت)»). What somebody writes later beside each
     of what was listed («جلوی هر قلم ارزش کارشناسی می‌نویسد»، «ساعت ورود و خروج هر نفر را ثبت می‌کند») is a table of their own form («جدول ارزش کارشناسی اقلام (شرح، ارزش کارشناسی)»), whose sum can decide.
   - `WriterText`: what a writer says of themselves («من رئیس شعبه هستم»، «خودم تأیید می‌کنم»، «مدیرم») is said of whoever they are — the role the text
     gives them, whoever starts when they do the first thing, else «من»: a person the directory knows by whose description it is, their name in no
     plan and no prompt. Texts in speech are `SpokenText`'s.
   - `WaysText`: common ways of saying a thing, rewritten to the plain one the rules read right («تا وقتی که رئیس شعبه تأیید نکرده، اداره مالی نباید پول
     را پرداخت کند» → «رئیس شعبه تأیید می‌کند. سپس …»). A table of `WayPattern`s, one for descriptions and one for later instructions; what a plain
     form cannot hold (a stand-in, a rule of the form) becomes a note.
     Its everyday ones, as people type a process in a few lines («بعد می‌رود پیش مدیرم»، «از خزانه استعلام می‌شود»، «بعد از انبار، مدیر مالی تأیید می‌کند»), are in `WaysText.Typed`; how long somebody
     has and what comes of it when that is over («باید تا دو روز جواب بدهد، اگر نداد …»، «کارمند ۱۰ روز فرصت اعتراض دارد»، «پرونده را از او بگیرید و به … بدهید») in `WaysText.Times`.
     Two people and two works after one object are each their own («درخواست را مدیر مالی بررسی و مدیرعامل تأیید می‌کند»). A text no way changed is read once for all of them.
   - `ChoiceText`: what becomes of each choice of something entered, case by case («برای رتبه A و B رئیس شعبه تأیید می‌کند. رتبه C به کمیته برود. رتبه D رد
     می‌شود.»), becomes a sentence with its condition for each — also where the verb, or what they do then, is said once for all of them («درخواست‌های فنی به مدیر
     فناوری اطلاعات، مالی به مدیر مالی و اداری به مدیر منابع انسانی ارجاع می‌شود تا نظر بدهند»، «بسته به نوع خرابی: سخت‌افزاری به تکنسین، شبکه به کارشناس شبکه»).
     The one who does it may be said first («مدیر مالی وام ضروری را تأیید می‌کند»), the work first («صدور کارت نقدی با متصدی است»، «ارزش ملک مسکونی را … اعلام می‌کند»), what is needed instead of what is done («خرید عمده تأیید
     مدیرعامل هم لازم دارد»، «وام مسکن باید سه استعلام قیمت داشته باشد»، «سفر خارجی فقط با تأیید مدیرعامل ممکن است»), and the others by how many they are («بقیه»، «دو نوع دیگر»). Whoever is named by a choice does it in that case
     («بسته به نوع پیشنهاد، کارشناس فنی یا کارشناس مالی آن را ارزیابی می‌کند»). «هم» in a case is besides whoever approved before it. It is read before `WaysText` and once more after it, since what a way writes over may be a case.
   - `LadderText`: whose approval how much needs («تا ۵۰ میلیون … رئیس شعبه، تا ۲۰۰ میلیون … مدیر مالی و بالاتر از آن …»), in one
     sentence or as a list, becomes one whole sentence per rung. Lengths of time are compared in days. «خرید کمتر از ۱۰ میلیون نیازی به تأیید رئیس واحد ندارد» is no rung: it takes that approval away below the amount, and without a name
     every approval told before it; where nobody of that name approves, it is doubted.
   - `SpokenText`: a wish in speech («می‌خوام خودم بنویسم …، بعد مدیرم تأیید کنه»).
   - `NotesText`: tables, arrows, «کارمند: …» lines, headings with keys.
2. **Words, sentences, clauses** (`ProcessText`): Persian ends a clause with its verb. Each clause is a statement, a condition
   (the clauses it decides stand under it), a time, or «otherwise». Durations are deadlines, waits or compared values. A sentence
   has four hundred words at most: one that goes on without an end is parted there, since what is read of a sentence is held against its other words.
3. **What happens** (`ProcessReading`): passages in order, each with who does it (`ActorReader`: names of the directory the person
   may see, managers, «همان …», people by name), what is entered (`LabelReader`), under what condition, by when, what a refusal
   does; work said twice is one step; «قبل از …» puts a step where it belongs. The later instructions are read the same way
   and change passages: removed, moved, given to someone else, renamed, limited, told.
   - How things are before anything is wanted («مشتری می‌خواهد کارتش عوض شود. متصدی …»، «گاهی پیش می‌آید که …») is in no step.
   - **Who does it** is read from any title a sentence may name, whole or by its head («مدیر خرید»، «رئیس اداره بازرسی»، «متصدی امور بانکی»، «پزشک معتمد»، «دبیر کمیته»), in every place
     a sentence has for it: before what is done, after «توسط / به / نزد / از», alone for an office («انبار تحویل می‌دهد»), several together («مدیر مالی، انبار و حراست … را تأیید
     می‌کنند»). A title is never cut («مدیر خرید» is not the requester's manager), and what a sentence only speaks of is nobody who does it: whom a paper is about, who is told,
     what is done to whoever asked («مشتری اعتبارسنجی می‌شود» is somebody's work, and the person is asked whose). «مدیر واحدش»، «رئیس اداره‌اش» heads the requester's own unit. A unit called by its work
     («صدور کارت») does not do it where somebody else is said to («صدور کارت نقدی را متصدی انجام می‌دهد»); a company or an office outside that a case is sent to («به شرکت پشتیبان می‌رود») is a step, and asked about.
   - **Who starts it** is told with a note, a role, an office or a person: the right to start is given to them on the process's permissions page. Somebody outside who only asks («مشتری درخواست
     گشایش اعتبار را در شعبه می‌دهد. کارشناس ارزی پرونده را تشکیل می‌دهد: …») starts nothing here: whoever takes it down or opens the case does, and what was asked for names the process.
   - A person chosen in the start form or by a step («رئیس شعبه کارشناس مسئول را تعیین می‌کند») gets a field that picks a person (type `user`), and does the
     step meant for them; «رئیس شعبه مقصد» is of the unit the case names (§3.3).
   - What is said of information beside its name is its **settings** (`FieldRule`): how it is entered, whether it must be, from where to where (money in
     rials), how long a text, its choices or its list, what it is counted in, what stands there at first — in brackets («تعداد (عدد، حداقل ۱)»)، after the
     name, or in a sentence of its own that is no work of anybody («همهٔ فیلدها به جز توضیحات اجباری‌اند»، «مدت نباید بیشتر از ۱۲ باشد»). It may be held to other
     information («تعداد تحویل‌شده نباید از تعداد درخواستی بیشتر باشد»، «تاریخ پایان نباید قبل از تاریخ شروع باشد»: `PlanField.Check`), to a total that is worked out
     («نباید از جمع هزینه‌ها بیشتر باشد»), and a date to the day it is entered («از امروز به بعد»، «نباید در گذشته باشد»: `>= [امروز]`; «حداقل سه روز بعد از امروز»: `>= [امروز] + P3D`، «حداکثر پنج روز قبل از امروز»:
     `>= [امروز] - P5D`); what the form does not have is told. What somebody only minds while they work («کنترل می‌کند که از ۸۰ ساعت بیشتر نباشد») is no rule of the form, and a note says so.
     «… را ثبت می‌کند، حداکثر تا ۲ روز» is a deadline, «مدت (حداکثر ۱۲ ماه)» in brackets beside a name is how much may be written.
   - Information asked **only in one case** («اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند»، «برای سفر خارجی شماره پاسپورت هم لازم است»، «گواهی پزشک (فقط برای
     مرخصی استعلاجی)») is a field with a condition over what the same form holds (`PlanField.When`, «[نوع مرخصی] = استعلاجی»), not a step nor a way of a decision; where the condition
     is of something nobody enters there, the field may be left empty and the person is told (`ProcessReading.Dependent`).
   - **When it is not done in time** (`WaysText.Timed`): where it is the work just given to somebody («تکنسین خرابی را رفع می‌کند. اگر تا ۴ ساعت رفع نشد …») that step is late, and what comes of it is its
     escalation: somebody is told, it is handed over («به مدیر بالاتر می‌رود»), the case ends («درخواست خودکار رد شود») or goes on without them («تأیید شده تلقی می‌شود»). What nobody of the
     organisation does — a customer is to pay, goods are to arrive — is waited for: a wait, then a yes or no asked of whoever worked last, then what comes of «no». «اگر ۱۰ روز بعد هم …» is waited for and
     asked a second time only where the first answer was no (`ReadingPlanner.Again`).
   - **Messages while a step waits** (`ProcessReading.Reminders`) are no steps: before its deadline («یک روز قبل از پایان مهلت»)، so long after it was given («بعد از ۲ روز»)، again and again («تا وقتی
     تأیید نکرده هر روز»). Of several things that come of one step's being late the last is its escalation, and what somebody is only told besides is a reminder; a second one that takes the step away
     or ends the case is a doubt. «هر مرحله» and «همهٔ مراحل» say it of every step with a deadline, «هر کدام» of those whose deadlines were told right before, a name («فقط در مورد اداره حقوقی») of theirs.
     «یک روز بعد از پایان مهلت» and «اگر دو روز دیگر هم تأیید نکرد» count from the end of the deadline; «واحد مربوط»، «کارشناس مربوطه» is whoever has the step, unless the case names such a unit.
   - «مدیرش»، «مدیر مستقیم او»، «مافوقش» told of a step that is late are the manager of **whoever has the step**; «مدیر مستقیم» with nothing beside it stays the requester's, as everywhere.
   - The first thing whoever starts does («قرارداد را ثبت می‌کند»، «شکایت می‌کند»، «کالا را سفارش می‌دهد») is the start itself, and what it is done on is asked on its form. So is what they enter in the
     sentence right after it («کارمند درخواست را ثبت می‌کند. کارمند مبلغ را وارد می‌کند.»).
   - **One more approval in some cases, told last of all** («… ۳- پرداخت توسط اداره مالی. اگر مبلغ بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند»), stands with the approvals before it and not after the
     money has gone (`OneMore`); a note says so. What says when itself («بعد از پرداخت»، «سپس») stays where it is told.
   - An exemption («خرید زیر ۱۰۰ میلیون تومان نیاز به تأیید مدیر مالی ندارد») frees the approval it names, told before it or after.
   - «معاون شعب» looks after the branches and «معاون شعبه» after one: a letter apart and somebody else. A title's first word alone («دبیر») is the one the text named in full before.
   - People among what is entered are people («نام همکار جایگزین را مشخص می‌کند» picks one, who then does what is said of «همکار جایگزین»). «تیک بزند که انجام شد» is a yes/no of that work, «امتیاز
     از ۱۰۰» a mark of 0 to 100, «شیفت (صبح، عصر، شب)» a choice, «فایلش را بارگذاری می‌کند» the file of what was just drawn up.
   - An amount in tomans or rials is money; in another currency («مبلغ به دلار»، «قیمت (یورو)») it is a number that says of what. «حداقل سه پیش‌فاکتور» is how many files.
   - A limit said in another currency («بیش از پانصد هزار یورو») is held against the amount that is entered in it («معادل یورویی»), in a condition and in a ladder; where none is entered, a note says that the number was taken as it stands.
   - «نام و کد ملی مشتری» in a list is «نام مشتری» and «کد ملی مشتری»; «نام و نام خانوادگی»، «تاریخ و ساعت جلسه» and «نام و کد ملی هر همراه» (of many, in one place) are one. Several papers entered at once are each a file.
   - «هر دو نظر خود را می‌نویسند»، «هر کدام شماره مصوبه را ثبت می‌کند» after two who were told of one by one is entered by each (a field of each: `ReadingForms.Distinguish`); «درصد تخفیف هم توسط مدیر مالی تعیین می‌شود» after he
     approved is written in his approval, not in a step after the others. «به شعبه اعلام می‌شود» where a branch began it is whoever began it.
   - The same marks given by one after another («مدیر هم به همان موارد امتیاز می‌دهد») are information of their own for each («امتیاز نظم از نظر مدیر»), and an average is of all of them.
   - Whatever a form is said to hold is information of it, also by a word no list has («بابت»، «گیرنده»); the form's name is kept with it (`PlanSection.Form`, §3.1). So is one word somebody writes
     down or enters («دفاعیه خود را ثبت می‌کند»، «ولتاژ را وارد می‌کند»), unless it is the case itself, a deed or what is kept elsewhere («جلسه را ثبت می‌کند»). «شماره کارت» of a pass or of a
     parking card is a text, not the number of a bank card.
   - A condition may compare two things entered («اگر مبلغ درخواستی از سقف مجاز بیشتر بود»، «اگر مبلغ فاکتور با مبلغ سفارش برابر نبود»، «تاریخ تحویل بعد از تاریخ قرارداد»): its value is the
     other's name in brackets (§3.5), and the step that needs it stands after both are entered. «اگر تعداد چک برگشتی صفر بود» is equal to nought, «برابر ۵ نبود» is not equal.
   - What ends the case by something an earlier step found out is asked right after that step, also where the text tells it last («… اگر رئیس شعبه مخالف بود درخواست رد می‌شود»), and a note says so.
   - Goods sent back («کالا مرجوع می‌شود»، «وجه عودت داده می‌شود») are somebody's work, a case sent back is a refusal.
   - Several things with what is told of each («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»، «ضامن‌ها (نام، کد ملی، شغل)») are a **table** (`SaidLabel.Columns`, type `grid`): most of
     what the brackets hold is information, not kinds of the thing («کالاها (خوراکی، پوشاک)» are choices). Its columns have settings as fields do.
   - What is **worked out** (`WorkedOut.Apply`) is read by nobody's hand: said to be, a total named beside its parts («هزینه بلیت، هزینه هتل و جمع کل»), or one
     only a condition names («اگر مجموع امتیاز بالای ۷۰ باشد»). It stands where the last of its parts is entered (`PlanField.Formula`); a total whoever comes
     later enters is theirs. Without a name for its parts it is guessed from its own («تعداد روز» of two dates, «مبلغ کل» of how many and the price of one,
     a total or an average of what shares its words); what cannot be is told and entered. An amount somebody speaks of without a name is not such a share.
     Days only a condition compares («اگر بیشتر از ده روز بود») are counted from the first and the last day where both are entered, and nobody is asked for
     them (`WorkedOut.OfDates`), and so are the hours between two times of the day, over midnight too («اگر بیشتر از ۴ ساعت بود» of «ساعت شروع» and «ساعت پایان»: `OfTimes`, a formula
     that subtracts one time from the other); so too by how much something rises («اگر افزایش اجاره بیش از ۲۵ درصد باشد») from what it is and what is asked for (`OfChange`).
     A total of what a table holds («جمع کل هزینه‌ها»، «اگر جمع قیمت قطعات از … بیشتر شد») adds up its column of money; where a row holds how many and the price of one,
     what each row comes to is a column of its own that is worked out («مبلغ ردیف»), and the total adds up those.
   - Two things joined in one condition are read each by its own words («اگر نوع مرخصی بدون حقوق باشد یا مدت آن بیشتر از ده روز باشد»: `ConditionReader.Halves`);
     what one of them says that nobody enters («… یا موضوع محرمانه باشد») is asked.
   - What whoever starts chooses («کارمند محصول را انتخاب می‌کند») is information of the form, unless it is written down by its name beside it.
   - «هر کدام که بررسی کرد نتیجه را می‌نویسد»، «هر کدام باید ظرف ۴ ساعت مشکل را برطرف کنند و …» after the ways of a decision: it is of every one of them — the work, its
     deadline and what is written down.
   - An opinion that decides («رئیس شعبه نظر می‌دهد. اگر مخالف بود پرونده بسته می‌شود»، «نگاه می‌کند و اگر موافق بود تأیید می‌کند وگرنه دلیلش را می‌نویسد») is an approval.
   - A deadline said in a line of a list («۳. رئیس شعبه تأیید کند، مهلتش یک روز کاری») is that line's.
   - «برگردد به همان نفر» goes back to whoever did the work before the approval; «این کار نباید بیشتر از یک روز طول بکشد وگرنه به … اطلاع بده» is a deadline and what comes past it.
   - A form that is told by itself («فرم شروع این فیلدها را داشته باشد: …») is what whoever starts enters, or the step before it, or the stage it names.
   - A case about another employee: «مدیر مستقیم کارمند» is the manager of whoever is chosen in the case, not of whoever started it (`PlanActor.Of`, §3.3);
     «رئیس همان شعبه» heads the unit chosen there.
   - What something is decided by («با توجه به سابقه»، «طبق ضوابط»، «بر اساس امتیاز») is no information to enter.
   - Whoever completes or corrects something they entered («مشتری مدارک را کامل می‌کند») has it on that step's form again.
   - Words that only press («حتماً»، «شخصاً») are no words of the plan: they stand between what is done and who does it.
   - What is uploaded, attached or scanned is a paper, whatever it is called; «تاریخ شروع و پایان» are two days, «امتیاز ۱ تا ۱۰» one mark with limits.
   - «… به واحد مربوطه ارجاع می‌دهد»: which unit is chosen there, and that unit does what the text says of it, else sees to the case (§3.3).
   - A refusal said in one verb with something else («درخواست رد و دلیل آن پیامک می‌شود») ends the case as one with a verb of its own does.
   - What is made only under a condition is approved only under it («اگر میانگین کمتر از ۳ شد … برنامه اصلاحی می‌فرستد. مدیر بازرسی برنامه را تأیید می‌کند»).
   - What somebody outside the system answers («کارشناس با مشتری تماس می‌گیرد. اگر مشتری تأیید کرد …») is a yes/no of whoever asked them.
   - «مطالب مربوط به نرخ سود را باید اداره حقوقی هم تأیید کند» is of some cases only: whether this is one is asked.
   - What a refusal leads to ends the case, also after several approvals in a row: each has it, and what «در صورت تأیید …» says is simply what comes next. A review beside them («کارشناس سوابق را بررسی
     می‌کند») is work and refuses nothing, unless the refusal is told right after it.
   - Whoever something is sent to and does nothing later is told. A refused case sent to somebody who had it before goes back to their step
     (`RejectTo`), also by the work alone («برگردد به همان بررسی فنی»).
   - What stands between «اگر … بود» and the «اگر … نبود» said after it is of the first; the person is told so.
4. **The plan** (`ReadingPlanner`, `ReadingForms`, `KnownForms`): steps, decisions and parallel work, names, forms and fields.
   - The process's name is what the text calls it: a title, how the person asks for it («ورکفلوی خرید تجهیزات می‌خواهم که …»، «ارزیابی تأمین‌کنندگان را می‌خواهیم مکانیزه
     کنیم»), or what stands before its list («مراحل درخواست وام: …»), without the words for a list or a flow (`ProcessName`).
   - A text of works nobody is named for gives its steps when it is a list of stages, or each is a clear sentence; whoever does them is asked, one question for each stage of a list (in prose, for works
     told one after another once).
   - Whoever tells a need first («مدیر واحد نیاز به نیرو را اعلام می‌کند») starts the process.
   - A decision goes one way only. Conditions that can hold together («بیشتر از ۱۰ روز … هم»، «بیشتر از ۲۰ روز … هم») are steps
     with conditions of their own; `ConditionRanges` tells which. A model's decision asks the narrower limit first. Two amounts that only meet («تا ۲۰۰ میلیون» and «بین ۲۰۰ تا ۵۰۰ میلیون») are two ways of
     one decision, and the amount they share goes the way told first.
   - A refusal or a deadline said after a choice is of whichever case it was.
   - A condition that refuses («اگر امتیاز کمتر از ۶ بود رد شود») is asked right after what it compares is entered, before others are asked to approve;
     the person is told (`Sooner`).
   - What only a condition after a decision asks («اگر رفع نشد …») is asked at the end of every way of it; asked in a step only some cases come to, it
     holds only in those. A way that only sends the case to whoever does the step after the decision anyway has nothing of its own.
   - «هر رئیس شعبه باید … اعلام کند» is one task that any of them does; that the text wants it of each is told.
   - A form the text names is the organisation's own form when the person may see it.
   - Somebody neither the directory nor the word lists know, who must do the work of a person («پزشک بانک باید … را تأیید کند»), is a step of their own
     and asked about — never the one before. Work nobody is named for is asked about too; whoever approves is not taken for whoever then does the work.
   - A condition inside a condition («اگر قطعه لازم داشت … و اگر در انبار نبود …») holds with it.
   - Two people who enter the same thing («هر کدام نظر خود را می‌نویسند») have a field each, named with who gives it, unless a condition reads it.
   - What no engine rule can say yet is told in a note, never dropped: work «هر ماه», a calendar day, «دو داور».
   - A text of more steps than a plan holds (`PlanParser.MaxSteps`, 40, as a model's answer) gives its first 40 in the plan's order; the
     passages of the rest are unread, and a note says so. Every step costs the compiler lookups in the directory (§3.3).
5. **A second look** (`SecondLook`): words that always say something and changed nothing in the plan — an amount, a length of time that stands nowhere in it (no deadline, wait, reminder, condition, choice or
   note has it), «هم‌زمان», «در غیر این صورت», «لازم
   نیست/معاف», «قبل از …» something the text does not say, a refusal that leads nowhere, information that is given, estimated or added and stands in no form,
   a message to nobody, a deadline of somebody in no step, a
   condition about nothing that is entered, somebody named who does nothing, a work given to somebody without a verb («… و هماهنگی ارسال با راننده شعبه»), «بقیه را …» that is no other way of a decision — and steps that make no sense together (whoever asks approves it, the
   same person twice, a range that holds nothing) are doubts.

**What it does not know, it says.** The plan comes with:
- `Unread`: sentences in no step, and names, amounts or durations of the text the plan lacks;
- `Doubts`: words it is not certain it understood (nobody named for a work, a condition nobody enters, a text in speech);
- `UnreadInstructions`: later instructions the rules could not follow;
- `Notes`: decisions for the person to check (which of two amounts was meant, sentences that had no effect, information the text
  does not say who enters, what happens on a refusal nobody spoke of).

`Sure` is a reading without the first three. A text the rules stumble over is one they do not read: the kind of the
exception is logged, never the text.

**What a reading costs** is bounded by the length of the text, whatever it is made of. Before any rule reads it, what carries no meaning is
folded (`PlainText.Fold`: three or more blanks, half-spaces or invisible marks in a row are one, more than two line breaks are two) — in
the reading's copy only: the person's own words beside each step are taken from the text as they wrote it. Later instructions are bounded
the same way, by their length: in a clause of one, a run of more than three words that only join («و»، «یا»، «که»، «هم»، «سپس»، «نیز»،
«اول») or of one, two or three words again and again («و تا و تا …») is read as its first three (`ProcessReading.Fold`; the clause is
still quoted whole), and their reading looks at the reading's limit before each instruction, sentence and clause (`WaysText.Later`,
`Instruct`, `Edit`). Every pattern has a limit of time per match (`ReadingTime.PatternMs`) and a reading one of its own
(`ReadingTime.Whole`); a step past either is not taken, the reading goes on without it, and the person is told that a part of the text was
not read and how to write it (`ReadingTime.Note`; the reading is then not `Sure`, so a model reads it too where there is one). The steps
left are logged, never the text; nothing is thrown at the person. The limit holds for everything a reading is used for: gathering who the
text names (`TextEvidence`, once a reading) stops at the clause it is at, and holding a model's plan to the text (`ComposerReader.Hold`)
is a reading of its own limit — one cut short takes nothing out of the plan, and the person is told. Later instructions a reading cut
short did not come to are named as not followed (`SaidChange.Unread`): the person is told and a model is asked for them. A reading past
its limit before it gives a plan comes back as one of nothing (`ReadPlan.OutOfTime`), and the draft made instead — the model's or the
sentences' — carries `ReadingTime.Note`.

Where nothing is read for the start, its form asks for «شرح درخواست» and a note says why. That the text does not say what is entered is said only where it does not: what whoever starts enters
at a later step of theirs is named with that step, and so is a start that names something («… با …») no field was read from.

**Holding a model to the text** (`ComposerReader.Hold`, `TextEvidence`): from a model's plan everything the text does not say is taken
out — a deadline, an amount, a notice, a person nobody named — and the plan is scored by the share of the text it holds.

Names of people in the directory are read only as far as the text says them (a first and last name, or a surname after
«آقای/خانم»), are used on the server only and never reach a prompt.

**Changing the rules.** Every wording has a small case in `readings/rules.txt` (a text, instructions, the plan in lines); add one
for a new wording, and run the grammar tests (§8): most mistakes are a rule that is right in one company of words and wrong
in another.

## 3. Compile (C) — the rules

`PlanCompiler` is deterministic and has no AI. It reads only:
- the plan;
- the snapshot;
- the answers;
- `IComposerDirectory`, for actors.

### 3.1 Forms
- **Case form.** There is one case form (role `case`) holding all the information of the case. It is the start event's
  form, and every user task without a step form uses it in mode `case` (`form: {key}`, the engine's default when the
  key equals the case form's).
- **Step forms.** These are only for data that belongs to one step, such as a committee's minutes (`form: {key, mode: "task"}`). The pages after it do not show such a form.
- **Forms the text names.** «کارشناس خرید فرم استعلام قیمت را پر می‌کند» makes a section of the case form titled so (`PlanSection.Form`): it is filled in at its step alone, and the steps after
  it, which decide by it, see it. An optional question (`forms`) asks whether they stay sections (`sections`, what is made without an answer) or each becomes a form of its own (`apart`); the plan is
  the same either way. «در فرم جداگانه» and «برای هر مرحله فرم جدا» are said already and not asked.
- **Fields.** Each field goes through canonicalisation:
  - The plan's label, or its `Existing` label, is looked up in the snapshot's known fields by `PersianText.Normalize`d
    label, exact first, then a near match with the same type family.
  - When found, the field takes that field's key, type, options, validators, `sensitive` and `mask`. The preview marks
    it «از فرم X».
  - Otherwise it is built as `FormAi` builds fields: `FormAi.Suggest` for type and sensitivity, `FormAi.KeyFrom` for the
    key, keys unique within the composition, never `ExprRunner.Reserved`.
  - Options keep their order. An option's value is `FormAi`'s.
  - The settings of the plan's field (they are the person's words, so also on a field taken from the organisation's): `Min`/`Max` and
    `MinLength`/`MaxLength` are its validation limits (an amount in tomans is kept in rials; what has a check of its own, like «کد ملی», keeps to that);
    `Default` is its `default` — an option by its label, a number, «بله» — or its `defaultExpr` («امروز» → `today()`, «خودش» → `currentUser()`).
    Of a field that takes several (`files`, `users`, `multiselect` …) `Min`/`Max` are how many it holds.
  - `When` («[نوع مرخصی] = استعلاجی»، «[مبلغ] > ۵۰ میلیون تومان»; several values with «یا», several comparisons with «و») becomes the field's `visibleIf`: it is shown, and
    required if it is, only then. It compares as the conditions of §3.5 do, over what the same form holds and is known when the field is entered; one that is not (no such field,
    no such choice, entered later) is a warning that says so, and the field is always shown and may be left empty. A field may be compared with another («[مبلغ نهایی] > [مبلغ]»).
    A form that is reused cannot take it (below).
  - `Formula` («[تعداد] * [قیمت واحد]», labels in brackets with `+ - * /`; from one date to another «[تاریخ پایان] - [تاریخ شروع] + 1» counts days,
    from one time of the day to another «[ساعت پایان] - [ساعت شروع]» hours, over midnight too)
    becomes the field's `calc`, read-only wherever it is shown: nobody enters it, it is known where the last of its parts is entered (§3.2) and
    conditions read it like any number. A percentage counts as a hundredth, nothing is divided by nothing, a quotient is rounded, and what is worked out
    from a sensitive number is sensitive. A formula that names what the form does not have, or itself, is a warning, and the field is entered.
  - `Check` («<= [تعداد درخواستی]») becomes `validation.expr` with its Persian message; «>= [امروز]» compares a date with `today()` (whoever enters it is asked: a later
    step shows it read-only, and what is read-only is not checked again). Of two dates that begin and end one thing («تاریخ شروع مرخصی»، «تاریخ پایان مرخصی») the end may
    not be before the beginning, said or not.
  - A field with `Columns` is the form builder's repeating table (`grid`). Each column is made as a field is: the organisation's own where it has one by that name, else by its
    label, with its settings; its key is none of the form's, so a row's formula reads its own row. A column's `Formula` is over the others of the row («[تعداد] * [قیمت واحد]»); the
    form's formulas name all of a column together, «[اقلام › مبلغ ردیف]», which is their sum (`sumOf`). A required table has a row at least, its columns of money are added up
    under it (not the price of one), and it is as sensitive as any of its columns. No condition compares a table: its total is a number of the form.
  - A model that writes the forms anew keeps the settings the text says (`PlanParser.KeepSettings`), over the labels it used, and the text's tables: what it wrote as a line is a
    table again, one it left out is put back, and the columns it asked for one by one beside it go. A `When` of its own hides the field from everybody else, so it stands only where
    the text said none and a sentence that names the field says that case («اگر …»، «برای …» with the same choice or amount); otherwise the text's own is taken, or none, with a note.
  - A field of money is in rials, beside its box and in words. An amount in another money («مبلغ ارزی»، «قیمت به دلار»، a help that says «به یورو») is a number that says of what, also
    where a model calls it `currency`, and is never taken for the organisation's «مبلغ» in rials: neither its known field nor that of a form to reuse.
- **Lookups.** A `lookup` field is made only when the plan names a list (`Lookup`) that matches exactly one published
  list in the snapshot. Otherwise the field is a `select` with the plan's options, and the preview gets an info note. A field the text gives the choices of, or goes by («وام ضروری … وام مسکن …»), is never
  taken from the organisation's fields of type `lookup`: a condition knows of such a field only whether it was filled in.
- **Required.** `required: true` at the form level only for fields the initiator enters at the start. Fields entered
  later are required through that step's field state `required`.
- **Reusing an existing form.** A form whose `Existing` names a published form the person may browse is reused
  **as is**; existing forms are never changed. The plan's fields are mapped onto its keys by canonical label. When some
  plan fields are missing from it, a required question `form:<ref>` offers:
  - `reuse:<key>`: use it without them, and those fields' steps lose them;
  - `new`: a new form, which copies the existing form's fields and adds the missing ones.

  A field asked only in one case (`When`) that the form asks of everybody is optional there, with a warning, and the same question, not required, offers a new form with that condition; where
  the form requires it of everybody, the new form is made. A form with a condition of its own for the field keeps to it, and that is told.
- **Lint.** Every new form's schema passes `FormLinter.Lint` without errors. Lint warnings become warnings.

### 3.2 Field states per step
For each user task and for the start event:
- the fields it enters (`Fills`, and fields whose `Step` is this step) are `editable`, or `required` when the field is
  required;
- fields entered earlier are `readonly`, and so is what a formula works out, from the step that enters the last of its parts on;
- fields entered later are `hidden`;
- `Hides` → `hidden`.

`defaultFieldState: "readonly"` is set on every user task. The start event shows the start fields and hides every later
field.

### 3.3 Actors → assignment rules
`IComposerDirectory.Resolve` returns the engine's assignment JSON (see `Bpm/Engine/Assignment.cs`), a Persian `Display`
and, when it cannot decide, a question `actor:<stepId>`.

| Plan actor | Rule |
|---|---|
| person «احمدی» | one match → `{rule: "user", principals: [{type: "user", id, name}]}`; several → question with the matches; none → question with near names + free text |
| group | `{rule: "candidates", principals: [{type: "group", id, name}]}` (`pick` roundRobin/leastLoaded → that rule over the group) |
| role «رئیس شعبه» | the role's holders sit in **several units** → `{rule: "initiatorRole", roleId, roleName}` (the nearest holder above the initiator); `Unit` names a kind → `{rule: "roleInUnit", unitFrom: "initiator", unitKind, roleId}`; `Unit` names a unit → `{rule: "roleInUnit", unitFrom: "fixed", unitId, unitName, roleId}`; holders in **one unit** only → `{rule: "candidates", principals: [{type: "role", id, unitId}]}`; no holder → the initiatorRole rule and a warning «کسی این سمت را ندارد» |
| unit «واحد حقوقی» | `{rule: "candidates", principals: [{type: "org_unit", id, name}]}` |
| unitManager | named unit → `{rule: "unitManager", unitFrom: "fixed", unitId, unitName}`; a kind → `{rule: "unitManager", unitFrom: "initiator", unitKind}`; else the initiator's unit. Of the last two, units with people whose head is nobody are named in a warning (below) |
| initiatorManager with `Of` («مدیر مستقیم کارمند» of a case about somebody else) | `{rule: "personManager", variable: <field key>, skipSubject: true, subjectVariable: <field key>}`: the manager of whoever was chosen in the case, never that person |
| role or unitManager with `Of` («رئیس همان شعبه») | as a unit that is the label of a unit field (below) |
| initiator / initiatorManager / managerChain(levels 1–5) / previousManager | `initiator` / `initiatorManager` / `managerChain` + levels / `previousAssigneeManager` |
| one of several (`or`: «رئیس شعبه یا معاون شعبه») | people, groups, units and roles of one unit → one `candidates` rule of all of them: whoever takes the task first. Rules the engine cannot join (`initiatorRole`, somebody's manager), or one of them nobody was found for → the first that was found, a warning, and the question `actor:<stepId>`. A notice goes to each of them. Each of them is looked up once (the same name said twice is one) and eight at most — a step's, a notice's and a late step's alike; the rest are left out with a warning: each costs lookups, and the cap of steps does not bound how many one sentence names |
| the writer («من») | `{rule: "user"}` of the person whose composition it is, also when they may not see the directory |
| sameAs step | `{rule: "sameAs", nodeId}` of that step's node (an earlier user task, else an issue) |
| a role that is no role of the organisation but the label of a field of type `user` entered before («کارشناس مسئول») | `{rule: "variable", variable: <field key>}`: whoever was chosen there |
| a unit that is the label of a unit field entered before («واحد مربوطه»؛ «واحد مربوط»، «واحد مذکور» are the same) | `{rule: "variable", variable: <field key>}`: the people of the unit chosen there. A notice cannot be sent so: it goes to whoever did that unit's step, and says so |
| role or unitManager whose `Unit` is the label of a unit field («رئیس شعبه» of «شعبه مقصد») | `{rule: "roleInUnit" (or "unitManager"), unitFrom: "variable", unitVariable: <field key>}`, also as whom a delay is told («به مدیر آن واحد هشدار داده شود») |
| skill | `{rule: "skill", skills: [{skillId, name, minLevel}]}` |

Names are matched with `core.fa_normalize`:
1. an exact name;
2. a name containing the phrase, or the phrase containing the name;
3. trigram similarity, with a threshold.

Courtesy words («آقای», «خانم», «جناب», «سرکار») and suffixes («ِ شعبه», «ی») are dropped before matching. A near name of the branches («معاون شعب») is never taken for one of a branch («معاون شعبه»), nor
the other way: it is asked. A title nobody holds that a group is named by in the plural («کارپرداز» — «کارپردازان») is that group, with a note.

A surname after a role («مدیر منابع انسانی خانم رضایی») is found by what the directory shows everyone who may browse it: the one
person of that surname whose title is the role's name. Who *holds* a role is the organisation chart's to show (manage_org_chart,
manage_users), so a name that only holds it is not confirmed; the step goes to the role.

A whole name said in a role's words or after them («مدیر مالی حسین موسوی»), a surname after a role, and the people a description names in
full (`Names`, what the rules read by) are looked up by the runs of the text's words (up to eight), each through an index on the names
(migration 0261: the whole name and the part after its first word, in the search form); the person a step names («آقای محمدی») through the
trigram index of the names (those holding a word of it of three letters at least, or near it; PostgreSQL takes it from some twenty thousand
people on as the installer configures it, and reads fewer whole), the nearest two hundred kept. A step costs a few lookups however many people
the organisation has: no lookup is a pattern that every person must be read for — a word of two letters (the «به» of «به‌روزی») gives the
trigram index nothing to look up, and is a part of many names.

An answer `user:<id>`, `group:<id>`, `role:<id>`, `unit:<id>`, `unitManager[:<unit id or kind>]` or `initiator` (and the like) to `actor:<stepId>` wins.
Its id is checked to exist and to be visible.

A name the directory does not settle is asked about **once**: «واحد آموزش» of three steps is one question (`actor:<the first of them>`), and its answer is for
every step that names the same («همان …»، somebody's manager and what depends on the step are not such names).

«مدیر بخش»، «سرپرست واحد» where no job of the organisation is called so is whoever heads the requester's own unit, and a note says that it was taken so. «رئیس اداره»، whose word names a kind
of unit, is the head of the nearest unit of that kind only where everybody works in one; where some do not (a branch is in no «اداره») it is asked, with the head of their own unit and the
head of that kind among the options, and says who is left out. Without the directory it is always asked.

The head of the requester's own unit may be nobody: the units with people in them that have no head (or none of that kind at or above them) are named in one warning (`no_head`), a few by name
and the rest by their number, at the first step that is theirs — their people's requests stop there. The units are gone through once for each such head of a compile (its own unit's, or a kind's), however many steps name it, and only for whoever may
browse the directory.

A task (not an approval, which the four-eyes rule already gives to somebody else) of the head of the requester's own unit gets `skipSubject: true`: when whoever asks is that head, it is the
head's above them. The engine then takes the step to be about whoever asks and tells them nothing of its being late, so where the text says they are told, it is left out.

`Display` is Persian, for example «سمت رئیس شعبه (نزدیک‌ترین واحد بالای متقاضی)», «گروه کارشناسان حقوقی»,
«احمد احمدی (کارشناس اعتبارات)».

### 3.4 Steps → BPMN
The plan is block-structured. It is compiled to a `SimpleModel` and written with `BpmnWriter.Write`, so ids are unique
and the layout is automatic.

| Step kind | BPMN |
|---|---|
| task | `userTask`; config `assignment`, `form`, `fieldStates`, `defaultFieldState`, `due` |
| approval | `userTask` with `approval: true`, then gateway «نتیجه؟»: `tasks.<node>.outcome == "approve"` goes on; reject follows `OnReject` |
| notify | `serviceTask` with the engine's notification connector (`EngineRun.Services.cs`, `type: "notification"`); recipients the connector cannot express → the closest supported + a warning |
| wait | timer intermediate event: an ISO duration by the clock (by the organisation's working time where the text counts in it, «۱۰ روز کاری صبر می‌کنیم»: `WaitWorking` → `businessTime`), or the day itself where it is one the case knows (an expression over the field; «اگر تا تاریخ بازگشت برنگشت» waits till that day is over) |
| decision | exclusive split with each branch's compiled condition, the branches, an exclusive merge. The `Otherwise` branch is `default`. Without one, the last is only when the conditions leave no case out (`ConditionRanges.Gaps`); else a case none of them holds for goes past the decision, and the person is told which («بین ۵۰ و ۱۰۰ میلیون»، a kind nobody is named for: «ساختمانی») |
| parallel | parallel split, the branches, parallel join |
| operation | `record` → `serviceTask` `formRecord` into the named form (by key, fields mapped by key); `decision` → `businessRuleTask` with the named decision table's key; `inquiry` → a user task «انجام دستی: …» assigned to the step's actor + a warning (connections need a URL and a mapping the designer sets) |
| end | an end event on its branch |

An approval of whoever started the case («درخواست‌دهنده تأیید می‌کند که مشکل حل شده») is a task with the outcomes approve/reject but without `approval: true`: the engine's
four-eyes rule gives an approval to somebody else than who asks, and here it is their own word that is wanted.

What a rejection does (`OnReject`):

| Value | Compiles to |
|---|---|
| `end` (default) | an end event «رد شد» |
| `initiator` | a rework task «اصلاح درخواست» for the initiator, with outcomes resubmit/withdraw, as `BpmnWriter.ApprovalChain` does |
| `previous` | back to the previous step, or to the earlier step the plan names (`RejectTo`: «اگر مدیر مالی رد کرد به رئیس شعبه برگردد») when every path passes it and it is in no other parallel branch. A step this case had no need of (`OnlyIf`, a way of a decision) is passed by: a gateway «برگشت به کدام مرحله؟» finds the one before it that the case came to, else whoever began corrects it |
| `continue` | on to the next step |

`OnlyIf` adds a gateway «نیاز به این مرحله؟». Yes goes to the step; the default skips it. `Outcomes` become the task's
`outcomes`, with Latin keys.

Deadlines, reminders and escalation:
- `Due` → `due: {duration, businessTime: true}`; twenty-four hours or more are working days («۴۸ ساعت» is two of them, not six days of eight hours), and a note says so. A day the case knows
  (`PlanMoment`) → `due: {expression}` over its field: the end of that day, `[امروز]` the end of the day the step is given. Where the field may be left empty there is no deadline while it is (and a wait
  is over at once); a field that is no date, or that nobody enters before the step, gives none, and a warning says so (`CompileRun.Moments`). «تاریخ و ساعت حرکت» of a form that asks «تاریخ حرکت» and
  «ساعت حرکت» apart is that hour of that day (the whole day where no hour was entered); more than ten years before or after a day is `bad_duration`;
- escalation → the engine's escalations (see `sla.tsx` and the SLA job): `notify` and `reassign` with whom (nobody named: the manager of whoever is late). `end` and `continue` are the diagram's: a
  boundary timer «پایان مهلت» on the step, to an end «مهلت گذشت» or on past the step. It comes when the deadline does, also one that is as many days as were entered. An approval that goes on so is a yes
  («تأیید شده تلقی شود»): where a condition of the plan asks how it came out, the timer passes a script task first that writes what a given approval leaves in `tasks`. So does one that ends so
  («خودکار رد شود») where the plan says what a refusal leads to (`OnReject` `continue`): silence is a no and goes that way;
- a length of time of more than a million days (`IsoDuration.MaxDays`) is no duration but a slip (`bad_duration`), and so is a reminder's of more than ten years;
- `Reminders` → what the engine has for each (`CompileRun.Reminders`): so long before the deadline to whoever has the step is its own warning (`warnBefore`); anything else to them, once or again and
  again until it is done (a hundred times at most), is `reminders`; to somebody else, an escalation level that only tells (where it names nobody, the manager of whoever has the step: a level without `to` and
  with `queueManager`, so that of a step nobody has taken yet it is the manager its people share, and the requester's only where they share none, as `Late` says). One that would come before the step is
  given comes as it is given, with a warning, and a second one before the same deadline is counted from the step's beginning. One that would come after its step is closed by itself (`end`, `continue`)
  could never go, for the task is taken back by then: it is left out, with a warning;
- `CaseDue` → the process config's `due`, a day of the start form too.

`ComposedStep.Late` holds what comes of a step's deadline in words («۱ روز پیش از پایان مهلت: یادآوری به انجام‌دهنده»), for the page and the review.

Node ids are `Activity_<stepId>`, `Gateway_…` and so on. Approval outcome conditions name these ids.

### 3.5 Conditions
`PlanCondition` → a JavaScript expression over the case variables, which are field keys at the top level, plus
`tasks.<node>.outcome`.

| Field type | Operators |
|---|---|
| number, currency, percent | `> >= < <= == !=` with the value parsed from Persian (digits, «هزار/میلیون/میلیارد», «تومان» → ×10 on currency, with a note) |
| select, radio | `==`/`!=` with the option's **value** (matched by label) |
| multi | `in` |
| checkbox, switch | `== true/false` |
| empty / not empty | the blank checks the expression helpers offer |

A value in brackets is another field («مبلغ درخواستی بیشتر از سقف مجاز»: `"value": "[سقف مجاز]"`; a model may name it without them). Only things of one kind are compared — money with money, a date
with a date, a number with a number —, by `> >= < <= == !=`; the two are both known where the condition is asked, or the expression says what holds when one is not.

What is asked about must be known by then. A field that neither the start nor any step before enters («بیش از ۱۰ میلیون با مدیر مالی …» told before who writes the amount down) would send every
case one way without a word, so the required question `entered:<label>` asks who enters it before — whoever starts (`start`) or a step before it (`step:<stepId>`) — and they do; whoever enters it later
may still change it. What a formula works out, or a step's own form holds, cannot be asked for sooner by itself: a warning says so.

`All` and `Any` give `&&` and `||`. Every expression passes `ExpressionEngine.SyntaxError`.

Each of these becomes an error with a repairable code, never a dropped condition:
- an unknown field;
- an unknown option;
- an unknown step;
- an unparsable value;
- another field that is unknown, of another kind or the same field.

### 3.6 Lint and the preview
The XML runs through `Linter.Run` with a reference checker. That checker:
- answers form fields for the composition's own forms from their schemas;
- answers everything else from the workspace's references (`ProcessDefinitions.ReferencesIn`).

Linter errors become `error` issues (code `lint:<code>`), and warnings stay warnings. Steps nobody gave a deadline for (`no_due`) are one note that names them, not a warning each; the correction a
refusal sends back to whoever asked is none of them. What is only a note is told once, however many steps it is about.

The `Composition` is the preview: name, summary, suggested key, the XML, steps, forms, issues, questions, similar
processes and reuse counts. It holds everything commit needs.

Each step carries `said`: the person's own words it comes from, as they wrote them (`Reading/SaidIn`). What the rules read a step from is in plain words of
their own, so it is looked for in the description and the later instructions by the words they share; a step of a model's plan is looked for by its name,
who does it and what is entered. Of a long sentence only the part that says it is shown, and nothing where too few words are shared. Nothing else reads it: it
is there so that whoever checks the draft compares each step with what they said.

## 4. The agents' JSON (O)

The schemas are kept small and flat enough for a 4B model. Every free string is Persian except ids. The parsers accept
partial answers. These are the minimum shapes; O may add optional properties.

### 4.1 structure
```json
{ "name": "…", "summary": "…", "caseDue": "P10D",
  "steps": [ { "id": "s1", "name": "بررسی کارشناس اعتبارات", "kind": "task|approval|notify|wait|decision|parallel|operation|end",
      "actor": { "text": "…", "kind": "person|group|role|unit|unitManager|initiator|initiatorManager|managerChain|previousManager|sameAs|skill|system",
                 "name": "…", "unit": "…", "levels": 2, "pick": "claim|roundRobin|leastLoaded", "step": "s1" },
      "fills": ["…labels…"], "due": "P2D", "onReject": "end|initiator|previous|continue",
      "onlyIf": COND, "outcomes": ["…"], "notice": { "to": ACTOR, "message": "…", "channel": "inbox|email|sms" },
      "wait": "P1D", "operation": { "type": "record|decision|inquiry", "name": "…" },
      "escalation": { "after": "P1D", "action": "remind|reassign|notify", "to": ACTOR },
      "branches": [ { "name": "…", "when": COND, "otherwise": false, "steps": [ STEP without branches ] } ] } ] }
```
`COND = { "text": "…", "field": "…label…", "op": "gt|gte|lt|lte|eq|neq|in|empty|notEmpty|isTrue|isFalse|contains",
"value": "…", "values": ["…"], "step": "s2", "outcome": "approve|reject|…", "all": [COND], "any": [COND] }`

The reading may also say `"or": [ACTOR]` in an actor (others who may do it instead) and `"rejectTo": "s1"` beside `"onReject": "previous"`; the agents
are not asked for them, and a plan a model revises keeps them for the steps it leaves as they were (`PlanParser.Keep`).

A `due`, a `wait`, an escalation's `after` and `caseDue` may be a day the case knows instead of a length of time: «[تاریخ سفر]»، «[تاریخ سفر] - P3D»، «[امروز]» (`PlanParser.When` takes «[تاریخ سفر] – ۳ روز»
too). `waitWorking` beside a `wait` is the reading's, taken from the text whoever wrote the plan. An escalation's `action` may also be `end` or `continue`. The reading's `reminders` (`{at, every, to, manager}`, `at` since the step was given or «[مهلت] - P1D») are not asked of the agents, who
see them only in words, and `Keep` keeps them.

Conditions are one level deep (`all`/`any` hold plain conditions). A `value` in brackets («[سقف مجاز]») names other information of the case.

### 4.2 forms
```json
{ "forms": [ { "ref": "case", "title": "…", "role": "case|step", "step": "s4", "existing": "<form key or empty>",
    "sections": [ { "title": "…", "fields": [ { "label": "…", "type": "<FormAi.GenTypes or lookup>", "required": true,
        "options": ["…"], "help": "…", "step": "start|s2", "existing": "<known field label>", "lookup": "<list title>",
        "min": 0, "max": 0 } ] } ] } ] }
```
A field may also carry `minLength`, `maxLength`, `default`, `formula`, `check`, `when` and `columns` (a table's, §3.1; a column has no `when`): they are read when they are there, and shown to a model that
revises or repairs the forms.

### 4.3 review
```json
{ "issues": [ { "severity": "high|low", "about": "step|actor|form|field|condition|general", "message": "…", "fix": "…" } ] }
```

## 5. Storage (O)

`bpm.compositions` is a new migration in the 02xx range with an unused number. Its columns:

| Column | Type and notes |
|---|---|
| `id` | uuid primary key (`Uuid7.New()`) |
| `owner_id` | uuid not null → `iam.users` |
| `workspace_id` | uuid not null → `core.workspaces` |
| `status` | text not null default `'queued'`, checked in queued/running/questions/ready/failed/committed/cancelled |
| `stage` | text |
| `description` | text not null |
| `name` | text |
| `answers` | jsonb not null default `'[]'` |
| `state` | jsonb not null default `'{}'`: plan, agent JSON per stage, instructions, repair rounds, notes |
| `preview` | jsonb: the `Composition` |
| `error` | text |
| `ai_used` | bool not null default false |
| `process_id` | uuid |
| `form_ids` | uuid[] |
| `created_at`, `updated_at` | timestamptz |
| `committed_at` | timestamptz |

Index `(owner_id, created_at desc, id desc)`.

Only the owner reads or acts on a composition. Everyone else gets 404, administrators included: it holds their
description.

A daily job deletes rows older than 30 days that are not queued or running.

Every change of status tells the owner the live event `composer.updated` `{id, status, stage}`.

## 6. API (O ↔ W)

Under `/api/processes/composer`, so it is in the «processes» scope of API tokens. Every endpoint refuses API tokens
(403 `session_required`, Persian): composing is a person's work at a screen, and it creates forms too.

`POST /api/processes/composer` `{workspaceId, description, name?}` → `{id}`
- The description is 20–8000 characters.
- The workspace must exist and not be archived (`WorkspaceGuard`).
- The person needs `DesignProcess` **and** `ManageLists` on the workspace.
- Refused when `ProcessSettings.AiComposer` is off.
- Audited `composer.started` (length, workspace).

`GET /api/processes/composer` → the person's last 20 compositions `[{id, name, status, stage, createdAt, updatedAt, processId}]`.

`GET /api/processes/composer/{id}` →
```json
{ "id": "…", "status": "…", "stage": "…", "stageLabel": "…",
  "stages": [ { "key": "…", "label": "…", "state": "done|running|pending|skipped" } ],
  "workspaceId": "…", "name": "…", "description": "…", "aiUsed": true, "notes": [ "…" ], "error": null,
  "preview": "Composition | null", "processId": null, "formIds": [], "createdAt": "…", "updatedAt": "…" }
```

`POST …/{id}/answers` `{answers: [{questionId, value}], instruction?}` → `{ok}`. Allowed when the status is
questions, ready or failed.

`POST …/{id}/retry` → `{ok}`. Allowed when failed: it resumes at the failed stage.

`POST …/{id}/cancel` → `{ok}`. Allowed when queued or running: the job is cancelled.

`POST …/{id}/commit` `{name?, key?, target?: {mode: "new"} | {mode: "existing", processId}}` → `{processId, formIds, warnings}`.

Commit requires:
- status `ready`;
- no `error` issue;
- no unanswered required question;
- the same rights as at the start;
- a writable workspace.

Commit does this:
1. Recompile against a fresh snapshot, with the requested name and key.
2. Make keys unique against the database: forms and processes by key, suffixed `-2`, `-3`… Pass the taken keys to the
   compiler.
3. Create each new form: `FormStore.Create`, then `FormStore.Publish` with the note «ساخته‌شده با هوش مصنوعی».
4. Create the process: `ProcessDefinitions.Create`, then `SaveDraft`. For `existing`, `SaveDraft` on that process: it
   needs `DesignProcess`, and its draft must have no unpublished changes (409 otherwise).
5. Audit `composer.committed` `{compositionId, processId, formIds, reusedForms, newFields, reusedFields}`.
6. Set the status to `committed`.

When a later step fails, forms created by this commit are deleted again (soft delete, audited), and the error is
returned.

`ProcessSettings` gets `AiComposer` (bool, default true), shown next to «ساخت پیش‌نویس با هوش مصنوعی» on the process
settings page.

## 7. Web (W)

**Entry.** The create-process dialog on «فرایندها» gets a fourth way to start: «ساخت کامل با هوش مصنوعی (فرم‌ها، مراحل
و مسئولان)». It opens `/processes/compose?workspaceId=…&name=…` without creating a process.

**`/processes/compose`.** `PageHeader` «ساخت فرایند با هوش مصنوعی». The page has:
- a workspace picker, when none is given;
- the name, optional;
- the description (a large text area);
- «ساختن», which posts and goes to `/processes/compose/:id`;
- below, the person's recent compositions, linked.

**`/processes/compose/:id`.** What the page shows depends on the status:

| Status | Page |
|---|---|
| queued, running | AntD `Steps` of the stages and a cancel button; updates come from `useLiveEvent("composer.updated")` plus polling every 3 s |
| questions | one card per question: radio options with detail, plus text when `allowText`; «ادامه» |
| ready | the preview (below) |
| failed | the error and «تلاش دوباره» |
| committed | links to the process designer and the forms |

The preview has four tabs and a footer:
- **«نمودار»**: the XML in bpmn-js's read-only viewer, as the module already loads it.
- **«مراحل»**: a table of name (under it «از شرح: «…»»: `said`, §3.6), kind, who (`Display`, a warning tag when unresolved), form and fields
  (editable / required / read-only), deadline and condition.
- **«فرم‌ها»**: one card per form, tagged new or existing, with a table of label, type label, required, sensitive and
  «از فرم X».
- **«بررسی»**: errors, warnings and notes; similar processes, with the choice of a new process or a new draft of the
  existing one.
- **Footer**: «اصلاح با توضیح بیشتر» (an instruction), and the main action «ساخت فرایند و فرم‌ها». After it, go to
  `/processes/:processId/design` with «فرایند به‌صورت پیش‌نویس ساخته شد؛ فرم‌های جدید منتشر شدند.»

Vitest covers each state with a mocked API. Roots are unmounted.

## 8. Evaluation

Everything below is in `server/tests/Raval.Tests/Composer/Evaluation` and runs offline with the suite, except the live run.

**Scenarios.** `scenarios/*.json` holds 20 banking scenarios (loan, leave, purchase, account opening, guarantee, returned check, expense claim,
card issue, complaint, contract review, mission, training, asset transfer, credit limit, a committee decision, …), each with the description, a
directory, existing forms, the agents' answers as a good model gives them and what is expected (steps, rules, fields, conditions, no lint errors).
`ScenarioTests` runs them through the real pipeline with `FakeAiGateway`.

**Texts and their plans.** `readings/<set>.json` holds nine sets of descriptions in many voices — managers and clerks, letters, procedures, tables,
notes, speech, later instructions —, each with the plan a careful person made of it. Whoever wrote a set did not know the rules, and it was measured
**once before the rules were changed for it**: that first number is the honest one. `ReadingEvaluationTests` holds the floors the rules reach now.
`PlanDifference` counts a step as right only when its kind, who, what is entered, deadline, refusal, condition and recipient all are.

| Set (texts) | First reading, steps right | Now |
|---|---|---|
| final (24) | 38 % | 108 of 119 |
| last (24) | 59 % | 100 of 102 |
| next (24) | 52 % | 107 of 108 |
| after (24) | 70 % (80 of 114) | 113 of 114 |
| later (24) | 63 % (71 of 113) | 112 of 113 |
| newest (24) | 75 % (92 of 123); 6 texts whole, 2 wrong without a doubt | 121 of 123 |

(The three older sets — heldout, unseen, fresh — were written while the rules were young.) So a text nobody has seen is read right in about three steps
of four by the rules alone; most of the rest is doubted, which is when a model is asked and the person is told.

Between the sets, rounds of ten ordinary descriptions (a few sentences, as a clerk or a manager would type them) were read by eye as they came; every mistake became
a rule with a case in `rules.txt`. How a round is read **before** its rules are made is what a new description may expect. The last five rounds (60 texts, by the rules
alone): two thirds of the steps right (between 59 and 70 of a hundred), 14 texts whole, 39 texts with a doubt — there a model is asked and the person is told —, and 13
wrong without one: a name cut short, a condition that reached too far or not far enough, work given to whoever was named before. This is why the preview shows the
person's own words beside every step (§3.6): the draft saves the work of making the forms and the diagram, and it is to be looked at.

Six later rounds (62 texts) are of people who dictate a whole process at once — stages counted in one paragraph, forms with what is said of each field, who does
what and by when, totals —, which is how the composer is meant to be used: 58, 71, 75, 56, 70 and 70 of a hundred steps were right before their rules were made. In the
last two of them fourteen of twenty texts had a mistake; in nine of those the reading itself said what it was not sure of, in five it did not (a condition of two parts
of which one was lost, an end that was not seen, a way of a decision without its condition).

A seventh round, of eight dictated texts, was read 67 of a hundred steps right at first. What it found was general more than new: a case sent to somebody by its kind in one
sentence was read as steps one after another, brackets with a length of time beside a field lost the fields before it, and the columns of a table became the choices of a list.

Then twenty-seven short texts, each one decision told in a way made to be hard — what is there and what is not, a fault that sends the case back and the case without one,
both at once, a vote and how many it takes, a deadline of each priority, whom an approval is not needed of —, were read only to find what is sure and wrong: eleven were right
at first. All of them are cases of `rules.txt` now.

Two rounds of twenty texts each, typed the way people type a process in a chat window — a few lines, no commas, «می‌ره پیش مدیرم», the settings of a field in brackets, a list of
works without a verb —, were read about two thirds of the steps right at first (82 of 122 in the second), as every round of texts nobody had seen before them. What they found was of three
kinds, and each was then looked for wider than the texts themselves: a name of somebody taken for somebody else's (**People**, below), stages of a list that were lost without a word
(`StagesText`), and information asked only in one case that became a step or a way of a decision (`PlanField.When`).

Then six rounds (70 texts, 284 steps) told, as the composer's users will, **which form is filled in at which step, with what, by whom** — a kind of text no round had before. They were read 66, 59, 62, 58,
59 and 59 of a hundred steps right at first, and a mistake there was often a silent one: the fields of a form that was told in a sentence of its own were lost, a form's name became a field or a work, whoever fills
it in was somebody else, the one responsible for a stage was told in another sentence than the stage. `FormsText` and `WhoseText` are what they made; a form's name stands beside its step in every plan now, and
the person sees which form is made of what.

Then four rounds of texts dense with **time** — deadlines by a day of the form, what is not done in time, reminders, second levels, waits — in which a mistake was mostly a silent one: a reminder that became
a step, «مدیرش» of a late step taken for the requester's manager, «تا تاریخ بازگشت» read as a comparison, the second of two deadlines lost. Of the first thirty texts seven or eight were read whole, of fourteen
short ones about reminders one, of thirty more, written after the rules for those, five (and ten with a doubt), of twenty short ones after them thirteen. What they made is `Moments`, `TimeText`,
`WaysText.Times` and `ProcessReading.Reminders`, and one check that is worth more than any of them: a length of time of the text that stands nowhere in the plan is a doubt (`SecondLook`). All but a few
are cases of `rules.txt`, and `MadeProcessTests` plays such deadlines, waits, reminders and hand-overs in the engine itself.

Then four rounds (54 texts) in which **a request is of one kind or another and each goes its own way** — how the kinds are told, who does what for each, what each needs —, the shape most descriptions of a bank
take sooner or later. Of the first twelve none was read whole; of the next fifteen one, one was doubted and thirteen were wrong without a word (the kinds became steps, a case was taken for everybody's, the
second kind was lost); of fifteen more two were whole and five doubted; of the last twelve one or two were whole, eight doubted and three wrong. The first rules went by the words a list of kinds is told with, and each
new text had others. What helped was to turn it round: whatever is listed and then told of, each alone, are the kinds (`KindsText.Lists`, `KindsText.Cases`). Two texts of the 54 are still doubted: a second work
of one person that is said without its object, and a mission that is parted by its length and by the board at once.

**Sixteen long descriptions told as stories** were then asked of a writer who had not seen the rules: how it goes today, questions in place of fields, conditions without «اگر», official letters, dictated talk. By the
rules alone 26 of their 97 steps were right (27 of a hundred), none was read whole, and all sixteen were marked as doubted. With the rules made for them (`TodayText`, `AskedText`, `IfText`, `CasesText`,
`KindsText.Needs`, `MemoText`, `TalkText`) ten of the sixteen are read whole or nearly; the other six — kinds told between semicolons, papers of each kind told at the end, lines headed by a kind, «با اجازهٔ A و بعد B
می‌دهم» — still in part. That says what was learned of these sixteen and nothing of the next: of a long story nobody has read before, expect the first number. Such a text is what the model is asked about, and what the person
should look at step by step. Silent losses found on the way were worse than what was looked for, and are cases now: the first of two fields that share a noun («نام و کد ملی مشتری» was one field), several papers entered at once
(«گواهی و تعهدنامه را ثبت می‌کند» left none), and a limit in euros held against an amount in rials.

The examples of the kinds in §2.1 were then tried as they stand there: three of the first sixteen were read wrong, one of them without a word, and are cases of `rules.txt` now.

**Two reviews of the code** wrote 107 more, short and ordinary most of them, that the rules read wrong or in part: what is said after a list, kinds told one to a line, a deadline told steps later, a start told
last, an exemption after a ladder. Three were right before the rules were changed for them. Of sixteen everyday descriptions typed after that, seven were wrong or in doubt at first (one thing alone in brackets, a
wait said after its verb, an exemption told before everything). All of them are cases now, and `MadeProcessTests` plays the ones that decide who gets the work.

So the number to expect of a new text has stayed at about two thirds to three quarters of its steps for the rules alone; what the rounds change is what happens with the rest: it is
doubted, asked or told, and less of it is sure and wrong.

**Played in the engine.** A plan that is right may still be made into a process that does something else. `MadeProcess` composes a description without a model, commits
and publishes it, and plays cases of it in the engine itself: the start page and every task page filled as they ask, each step done by somebody the engine gave it
to. `MadeProcess.Compare` runs a case for each way the plan can go (`PlanRun`: both sides of every condition and the values between them, each approval refused
once) and asks the directory itself, not the compiler's rule, who may do each step. `MadeProcessTests` plays every process of the scenarios and processes of the
grammars; `RAVAL_COMPOSER_PLAYED` says how many of each.

**Rules.** `readings/rules.txt` holds a small case for every wording a rule was made for (`ReadingRuleTests`): the text, `>>` later instructions, and the
plan in lines (`PlanLines`): `task role … {fields} if [condition] due P1D reject previous`, `label (شخص)` for a field that picks a person,
`label <min..max>` for limits, `label = [a] * [b]` for what is worked out, `label <= [other]` for what it is held to, `label (a | b)` for a table and its columns, `form start «…»`, `form s1 «…»` and `own form s1`
for the forms the text names, `= doubted` and `= noted` where the reading says so.

**Fields.** `readings/fields.txt` holds a sentence and the fields its step gets with their kinds (`FieldReadingTests`): from the words of the label, from
what is said beside it (choices, limits, a unit, lengths, a first value, a formula), and from the verb. `readings/forms.txt` holds descriptions of one form as the
form agent reads them (`FormTextTests`).

**Ordinary wordings.** `readings/wordings.txt` lists some 950 ways of saying each thing (approves, enters, if, over an amount, within, late, refused,
told, the kinds of a request and who does what for each, …). `WordingReadingTests` puts each into short descriptions, by several people, with and without a lead, first and between other steps, and
draws them at random into whole processes: a rule is usually right in one company of words and wrong in another.

**People.** `readings/people.txt` lists 132 titles and offices («مدیر خرید»، «رئیس اداره بازرسی»، «پزشک معتمد»، «انبار») and 155 sentences with a place for one («{T} مدارک را بررسی
می‌کند»، «درخواست به {T} ارجاع می‌شود»، «تأیید {T} لازم است»). `PeopleReadingTests` puts every title in every sentence, in an organisation that has none of these names and in the test bank: the
step is theirs, by their whole name and no word more. Before it was made several hundred of them went to somebody else without a doubt («مدیر خرید» to the requester's own manager).

**Grammars.** `GrammarTexts` makes descriptions together with their plan — steps in order, structures, ladders of approval, later instructions — and
`GrammarReadingTests` asks for every one of them right.

**Texts nobody should write.** `No_text_makes_the_rules_throw` reads the sets cut off, shuffled, without their commas and run into each other;
`A_text_made_to_be_slow_is_not` reads the longest text the API takes, made of the words the rules look at most (a second or two; «مبلغ و مبلغ و …» took a minute until a sentence had an end and
the name of a unit a length), and
`HeuristicPlannerTests` gives the heuristic planner the same length of spaces after «اگر» (its amount condition reads a field of up to twelve words
between runs of space, so a run is read once). `No_pattern_tries_a_long_run_every_way` puts every regular expression of the composer on runs of spaces, line breaks, digits and letters and on
its own words over and over: a group that may begin with the spaces that another before it may end with tries every way of sharing them, so it begins with `[^\s…]`, or the
pattern looks behind for the beginning of the run. `No_pattern_grows_faster_than_its_text` reads every pattern on half the longest text and on the
longest, of line breaks, blank lines and blanks with list marks and connectives, as the reading folds them (and the patterns of round 7's
findings as written): none takes much more than twice as long on twice the text. `ReadingCostTests` reads texts made to be slow — empty lines,
blanks after «توش», «و», «مرحله اول:», «آغازگر», «ضمنا», a hundred and more late conditions — in about the time of an ordinary text of the
same length, and a step past its time as a note to the person.

**Live run** (never a gate). `LiveScenarioTests` scores a real model on the scenarios through the pipeline and writes a report: `RAVAL_LIVE_AI` (an
OpenAI-compatible address), `RAVAL_LIVE_MODEL`, `RAVAL_LIVE_SCENARIOS`, `RAVAL_LIVE_REPORT`, `RAVAL_LIVE_TIMEOUT` (seconds), `RAVAL_LIVE_FOLDER` (other
texts in the shape of `scenarios`).

## 9. The form agent and the process agent by themselves

The composer makes a whole process. Two smaller agents make one half of it for a designer who already has the other: «ساخت از توصیف» of a form
(`POST /api/forms/ai/generate`, the form designer's drawer and the new-form window) and «ساخت پیش‌نویس از شرح فارسی» of a process
(`POST /api/processes/ai/generate`, the process designer). Neither saves anything. Each is for whoever may design what it drafts — a form:
ManageLists on the workspace; a process: DesignProcess on the process being designed (`processId`, which is then not named as one like itself) or on
the workspace it is to be made in (`workspaceId`) —, is audited without the words (`forms.ai_generate`, `process.ai_generate`: the length, what
answered), and takes a place in the server's line of drafts (`Core/Resources/DraftLine.cs`: as many at once as the hardware's heavy requests, four
times as many waiting, 429 `busy` past them) for what it does on the server's processors — the rules read the whole text, for seconds when it is long,
and the draft is compiled. A model's answer is waited for without the place (`DraftTurn.Outside`), which the next draft takes meanwhile, and a draft
back from a model waits its turn again without being refused; a person has two drafts in hand at most, their sessions and tokens together (a third is
refused at once, 429 `busy`), so that one person's drafts waiting for a model hold up nobody else's, and nobody signed out reaches the line. The
designer's window cancels its request when closed, which stops the server's work and the wait for the model. Both know what the organisation has through
`Core/Ai/Drafts.cs` (`IFormDrafts`, `IProcessDrafts`), which `Modules/Composer/Drafts` implements over the same catalog, directory, rules and
compiler as the composer — so a field, a list, a form or a process is used or named, not made twice, and everything is trimmed for the person asking.
An API token may ask (these endpoints change nothing) but finds nobody, no group and no unit by name, and its prompt names none of them nor who holds a
role: its scope is not the directory's (`ComposerCatalog.ViewsDirectory`, the one rule of the snapshot and of the directory's names and hints).

**The form agent.** `FormText` reads the description by rules: its title, the information it lists (after «شامل», «با فیلدهای» or a colon, or a line
each), choices, lists («از فهرست …»), headings («بخش …:»), the settings of each field and what is worked out (§2.1); a text it stumbles over is read as
§2.1 says, as a form without fields. When that is everything the text says, no model is asked. Otherwise the
model answers an outline (its prompt has the names of known fields, forms and lists), and `Complete` puts everything the person listed into it, in
their words; what the model added is told. Then `IPlanCompiler.Form` makes the fields as §3.1 makes them. The answer:
`{ title, schema, source: "ai" | "rules", warnings, reused: [label], similar: [{ id, key, title, shared }] }`. The new-form window shows a form like it
before a second one is made, and every warning before the form is made when there is more than one (one is told as it is made).

**The process agent.** The description is read as §2.1 reads it; a model is asked once, only when the rules are not sure, its plan held to the text and
taken only when it fits better; a description too long for one question is drafted by the rules, saying so, and known to be before the directory's hints
are looked for. The plan is compiled with `CompileOptions.ProcessOnly`: people, groups, roles and units are found as §3.3 says, a form
of the organisation the text names is shown by the steps, and a form that does not exist yet is not referred to. The answer:
`{ xml, issues, ai, name, notes: [text], variables: [{ key, label, type }], similar: [{ id, key, name }] }`; the notes say what is left to the designer —
who could not be settled, the information no form holds yet, processes like this one — and stay beside the diagram until closed.
