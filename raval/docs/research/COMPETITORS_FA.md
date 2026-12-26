# تحلیل رقبا برای «روال»

> پلتفرم فرآیندساز (BPMN) + فرم‌ساز + هوش مصنوعی، فارسی و راست‌به‌چپ، درون‌سازمانی و قابل نصب بدون اینترنت (air-gapped) برای بانک‌های ایران؛ نصب با یک نصاب روی Windows Server، با PostgreSQL و مدل‌های زبانی محلی (llama.cpp).
>
> تاریخ تهیه: ۱۰ آذر ۱۴۰۵ (2026-12-01). منابع: جست‌وجوی وب در همین تاریخ به‌اضافهٔ دانش پیشین نویسنده.
>
> راهنمای نشانه‌ها: **[نامطمئن]** = تأییدنشده یا متناقض در منابع؛ **(ادعای فروشنده)** = فقط در مطالب خود شرکت آمده؛ **[برآورد]** = تحلیل نویسنده، نه نقل از منبع.

---

## ۱. خلاصهٔ مدیریتی

1. **موج اصلی بازار در ۲۰۲۵ و ۲۰۲۶ «ارکستراسیون عامل‌محور» (agentic orchestration) است، نه چت‌بات جدا.** نمونه‌ها: Camunda 8.8 (مهر ۱۴۰۴) با AI Agent connector و ad-hoc sub-process، Camunda 8.10 (۲۱ مهر ۱۴۰۵) با «دیدپذیری عامل» (agent visibility). Pega Infinity '25 با Agentic Process Fabric. Appian Agent Studio (GA در 25.4). ServiceNow AI Agents و کنش «Use an AI Agent» در Flow Designer (نسخهٔ Australia). «Agents in Jira» (GA در بهار ۲۰۲۶). سطوح خودمختاری در Flowable 2026.1. AI Workers در Bizagi. Agent Designer در Nintex. نتیجه برای روال: «وظیفهٔ هوش مصنوعی» باید یک **عنصر BPMN با حاکمیت** باشد، شامل مجوز، سقف هزینه، ردگیری گام‌به‌گام و تأیید انسانی.
2. **هوش مصنوعی درون‌سازمانی دیگر انحصاری نیست، ولی سنگین است.** Nintex K2 5.9.1 (اردیبهشت ۱۴۰۵) موتور AI محلی دارد. Bonita 2025.2 کانکتور Ollama دارد. در Appian 26.10 مدل اختصاصی (BYO) حتی آفلاین ولی فقط روی Kubernetes کار می‌کند. ServiceNow Private Stack هوش مصنوعی مولد را روی GPU مشتری اجرا می‌کند. Pega هم ظاهراً از Infinity '26 «مدل خودِ مشتری» (BYOM) را پشتیبانی می‌کند [نامطمئن]. همهٔ این‌ها به زیرساخت سنگین (K8s، GPU، تیم عملیات) نیاز دارند و انگلیسی‌محورند. **مزیت واقعی روال:** نصب یک‌مرحله‌ای روی Windows Server، کارکرد روی سخت‌افزار محدود، کیفیت فارسی، تقویم جلالی و انطباق با نیازهای بانکی ایران.
3. **محصولات خارجی عملاً در دسترس بانک‌های ایران نیستند و خطوط on-prem آن‌ها هم در حال تعطیلی است.** قابلیت‌های AI آن‌ها (Rovo، Copilot، Now Assist) فقط ابری‌اند یا روی نسخهٔ on-prem محدودند. Jira Data Center در ۸ فروردین ۱۴۰۸ (2029-03-28) به پایان عمر می‌رسد و فروش به مشتری جدید از ۱۰ فروردین ۱۴۰۵ (2026-03-30) متوقف شده است. پشتیبانی SharePoint 2016/2019 و Project Server 2016/2019 در ۲۳ تیر ۱۴۰۵ (2026-07-14) تمام شد. Project Online در ۸ مهر ۱۴۰۵ (2026-09-30) بازنشسته شد. Camunda 7 Community با نسخهٔ 7.24 (مهر ۱۴۰۴) به پایان رسید. پشته‌های قدیمی و بی‌به‌روزرسانی در بانک‌ها یک **پنجرهٔ مهاجرت** ساخته‌اند [برآورد].
4. **رقبای ایرانی** (دیدگاه چارگون، آی‌کن، فراگستر، پگاه آفتاب، راهکاران، رایورز، شبکه فردا و دیگران) در این زمینه‌ها قوی‌اند: کارتابل، ارجاع و پاراف، فارسی و جلالی، یکپارچگی با سامانه‌های داخلی و خرید قانونی. در این زمینه‌ها ضعیف یا ناشناخته‌اند: هوش مصنوعی مولد، کاوش فرآیند، مدل دسترسی پیشرفته (وراثت، سطح ردیف، سطح فیلد)، ممیزی ضدجعل و پوشش کامل BPMN [برآورد]. برخی هم بر موتورهای متن‌باز سوارند؛ مثلاً BPMS فراگستر نسخهٔ بومی‌شدهٔ ProcessMaker متن‌باز است. **روال باید آداب کارتابل ایرانی را کامل پیاده کند، وگرنه کاربران بانکی آن را نمی‌پذیرند.**
5. **بهترین الگوی کنترل دسترسی ترکیبی است از:** SharePoint: سطح مجوز، وراثت و شکستن وراثت، Limited Access و security trimming. Project Web App: «Category» پویا نسبت به کاربر، RBS (ساختار سلسله‌مراتبی منابع)، قاعدهٔ «Deny همیشه برنده است»، قالب امنیتی (Security Template) و جانشین. Jira: طرح‌های (Scheme) قابل‌استفادهٔ مجدد، سطح امنیتی issue و شرط‌های workflow. Dataverse: ضرب «امتیاز × عمق» (کاربر، واحد، زیرواحدها، سازمان)، امنیت سطح فیلد و امتیازهای Append/Assign/Share. Pega: ABAC با تفکیک «Discover» از «Read».

   درس مهم Copilot: **AI مجوزهای بد را تقویت می‌کند.** قبل از روشن کردن RAG باید گزارش «اشتراک بیش‌ازحد» (oversharing)، بازبینی دسترسی و برچسب حساسیت وجود داشته باشد.
6. **فرم‌ساز:** سه مرجع اصلی: Camunda form-js: ۲۱ عنصر و منطق FEEL. SurveyJS: منطق غنی، کتابخانهٔ MIT، اجرای کامل سمت مشتری و مستقل از سرور. Form.io: طرح JSON، ACL روی فرم و ارسال، نصب self-hosted و PDF.

   روال به این‌ها نیاز دارد: طرح JSON نسخه‌دار با زبان عبارت، اعتبارسنجی دوباره در سرور، وضعیت فیلد به تفکیک هر گام فرآیند، و فیلدهای ایرانی (کد ملی، شبا، کارت، مبلغ به حروف، تاریخ جلالی).
7. **کاوش فرآیند و تحلیل اکنون جزو استاندارد iBPMS است.** نمونه‌ها: Celonis، کاوش شیءمحور در Power Automate (GA در موج ۱ سال ۲۰۲۶)، Appian Process HQ، Camunda Optimize، ProcessMaker Process Intelligence. **مزیت ذاتی روال:** لاگ رویداد مستقیم از موتور خودش می‌آید، پس کاوش فرآیند بدون ETL ممکن است.
8. **گزارش‌ساز زبان طبیعی روی دادهٔ واقعی** («نمودار تأخیر تسهیلات شعب استان تهران در شش ماه اخیر») اگر امن ساخته شود یک وجه تمایز است. شرط امنیت: لایهٔ معنایی (semantic layer)، اعمال مجوز ردیف، و تولید «مشخصهٔ پرس‌وجو» به‌جای SQL خام. هیچ‌کدام از رقبای ایرانی چنین قابلیتی ندارند [برآورد].
9. **مدل محلی روی سخت‌افزار محدود به صف و مدیریت منابع جدی نیاز دارد.** اجزای لازم: اولویت تعاملی بالاتر از دسته‌ای، سهم منصفانه برای هر کاربر و واحد، کنترل ورود بر اساس slotهای llama.cpp، حالت router با `--models-max`، و پنجرهٔ شبانه برای کارهای سنگین. **هر قابلیت AI باید مسیر جایگزین بدون AI داشته باشد.**
10. **الزامات بانکی جزو حداقل انتظار بانک‌اند ولی در ابزارهای جهانی معمولاً «پیکربندی دستی» است، نه قابلیت آماده.** این الزامات عبارت‌اند از: maker-checker (اصل چهار چشم)، تفکیک وظایف (SoD)، ماتریس سقف اختیارات بر حسب مبلغ، کنترل دوگانه برای تغییرات مدیریتی، ممیزی زنجیره‌هش و تقویم کاری جلالی برای SLA. روال باید این‌ها را **آماده و پیش‌فرض** عرضه کند.

---

## ۲. بررسی محصول‌ها به تفکیک گروه

### ۲.۱ Atlassian Jira (Software، Service Management، Jira for business) + Automation + Rovo

**بخش‌ها و ماژول‌ها**
- **Jira:** از ۲۰۲۴ Jira Software و Jira Work Management یکی شده‌اند. اجزا: Board (Scrum/Kanban)، Backlog، Timeline، List، Calendar، Forms، گزارش‌ها و داشبوردها، Jira Product Discovery و Jira Align.
- **تغییر نام‌ها:** از اسفند ۱۴۰۳ (مارس ۲۰۲۵) «issue» به «work item» تغییر کرد. از شهریور ۱۴۰۴ (سپتامبر ۲۰۲۵) «project» به «space» تغییر کرد. JQL هر دو نام را می‌پذیرد.
- **Jira Service Management (JSM):** اجزا: request type، پرتال مشتری، صف (queue)، SLA با تقویم کاری، تأیید (approval) در وضعیت‌های workflow، پایگاه دانش (Confluence)، Assets (CMDB با زبان AQL)، و مدیریت رخداد، تغییر و مشکل. از ۲۰۲۶ JSM بخشی از «Service Collection» است، همراه Customer Service Management. Assets در پلن Standard این مجموعه گنجانده شده است.
- **ساختار پیکربندی بر پایهٔ «طرح‌ها» (Schemes):** workflow scheme، permission scheme، issue security scheme، notification scheme، field configuration scheme، screen scheme و issue type screen scheme. هر طرح بین چند پروژه قابل اشتراک است.
- **Workflow:** وضعیت‌ها، گذارها (transitions)، شرط‌ها (conditions)، اعتبارسنج‌ها (validators)، پس‌کارکردها (post functions) و ویژگی‌های وضعیت. مثال ویژگی: `jira.issue.editable=false` برای قفل کردن رکورد پس از تأیید، یا `jira.permission.*` برای محدود کردن مجوز در یک وضعیت خاص.
- **Automation:** هر قاعده = trigger + condition + action + branch. امکانات: smart values، تریگرهای زمان‌بندی‌شده، تریگر دستی، webhook ورودی، لاگ ممیزی برای هر قاعده و سقف اجرا بر حسب پلن.

**قابلیت‌های برجسته:** JQL، زبان پرس‌وجوی ساده و قدرتمند برای فیلتر، گزارش و قاعده. SLA با تقویم و هدف‌های چندگانه. request type که یک «فرم ساده‌شده روی یک فرآیند» است. اکوسیستم بزرگ افزونه‌ها (Marketplace).

**هوش مصنوعی (با تاریخ)**
- **Rovo** (جست‌وجو، چت، عامل‌ها، Studio) از ۲۰ فروردین ۱۴۰۴ (2025-04-09) بدون هزینهٔ جداگانه در پلن‌های ابری پولی فعال شد. سهمیهٔ اعتبار ماهانه برای هر کاربر: ۲۵ (Standard)، ۷۰ (Premium) و ۱۵۰ (Enterprise). اعمال سقف و صورتحساب از ۱۲ آذر ۱۴۰۵ (2026-12-03) شروع می‌شود.
- **بهار ۲۰۲۶: «Agents in Jira» به GA رسید.** کار را می‌توان به عامل Rovo یا عامل شخص ثالث واگذار کرد. GitHub Copilot نخستین عامل کدنویسی شخص ثالث است. هر کنش عامل در لاگ ممیزی ثبت می‌شود. مدیر تعیین می‌کند کدام عامل‌ها و در کجا اجرا شوند. Rovo مهارت‌های مدیریتی برای workflow، مجوزها و پیکربندی گرفت.
- **تابستان ۲۰۲۶:** Delivery Agent: بررسی سلامت، خلاصهٔ standup و گزارش به ذی‌نفعان. نمای Capacity (ظرفیت افراد). Rovo Studio برای ساخت عامل و اتوماسیون توسط افراد غیرفنی. Rovo Dev: تبدیل task به Pull Request.
- **JSM:** Rovo Ops، عامل آمادهٔ عملیات. واگذاری تیکت به عامل Rovo از منوی Agents. مسیریابی با طبقه‌بندی هوشمند (در نقشهٔ راه برای فصل چهارم ۲۰۲۶).

**مدل دسترسی**
- **مجوزهای سراسری (Global):** مدیریت Jira، مرور کاربران، تغییر دسته‌جمعی و ساخت اشیای اشتراکی.
- **Permission scheme:** فهرست مجوزهای پروژه، از جمله: Browse، Create، Edit، Transition، Assign، Assignable User، Delete، Move، Link و Set Issue Security. کامنت: Add / Edit own / Edit all / Delete own / Delete all. پیوست: Create / Delete own / Delete all. Worklog. Administer Project.
- **گیرنده‌های مجوز (grantee):** کاربر، گروه، نقش پروژه، گزارش‌دهنده (Reporter)، مسئول (Assignee)، سرپرست پروژه، مقدار فیلد کاربر یا گروه، و دسترسی برنامه.
- **Project Role:** نقشی که عضویتش برای هر پروژه جداگانه تعیین می‌شود. یک scheme برای همهٔ پروژه‌ها کافی است، ولی افراد پروژه‌به‌پروژه فرق می‌کنند.
- **Issue Security Level:** امنیت سطح ردیف؛ هر رکورد یک سطح امنیتی دارد که اعضایش را تعیین می‌کند.
- **کاستی‌ها:** مجوز **Deny وجود ندارد.** امنیت سطح فیلد واقعی وجود ندارد؛ فقط پنهان کردن فیلد با field configuration ممکن است. در JSM کامنت داخلی از کامنت مشتری جداست.

**نصب on-prem / بدون اینترنت:** Data Center تا ۸ فروردین ۱۴۰۸ (2029-03-28) قابل استفاده است و پس از آن فقط‌خواندنی می‌شود. فروش به مشتری جدید از ۱۰ فروردین ۱۴۰۵ (2026-03-30) و فروش به مشتری فعلی از ۱۰ فروردین ۱۴۰۷ (2028-03-30) متوقف می‌شود. **Rovo روی Data Center در دسترس نیست.** فقط کانکتوری هست که محتوای DC را به Rovo ابری وصل می‌کند. برای ایران، به دلیل محدودیت صادرات، استفادهٔ قانونی ممکن نیست.

**نقاط ضعف:** BPMN ندارد. هر رکورد یک ماشین حالت است و انشعاب موازی، تایمر مرزی یا زیرفرآیند ندارد. دادهٔ فرم‌محور و جدول تکرارشونده در هستهٔ محصول ضعیف است. اداره و نگهداری schemeها پیچیده است و به «انفجار scheme» می‌انجامد. گزارش پیشرفته به Atlassian Analytics یا افزونه نیاز دارد. AI فقط ابری است. رابط فارسی رسمی ندارد [نامطمئن] و تقویم جلالی ندارد.

**درس‌ها برای روال:** schemeهای قابل‌استفادهٔ مجدد به‌جای تنظیم تک‌تک فرآیندها. Project Role (نقش + عضویت محلی). قفل رکورد با ویژگی وضعیت. زبان پرس‌وجوی ساده (معادل JQL). قاعدهٔ اتوماسیون با لاگ اجرا. SLA با تقویم. «عامل به‌عنوان مسئول کار» با ممیزی کامل.

---

### ۲.۲ Microsoft: SharePoint، Power Platform (Power Automate، Power Apps، Dataverse، Forms) و Project Web App

#### ۲.۲.۱ SharePoint

**بخش‌ها**
- **سلسله‌مراتب:** tenant یا farm ← سایت (Hub، Team، Communication) ← List یا Library ← پوشه ← آیتم یا سند.
- **مدل داده:** site column، content type (طرح قابل‌استفادهٔ مجدد که از hub به سایت‌ها به ارث می‌رسد)، Managed Metadata (Term Store) و Document Set. view، ستون محاسباتی، ستون lookup، اعتبارسنجی ستون و فهرست (فرمول) و قالب‌بندی JSON.
- **نسخه‌گذاری:** نسخهٔ اصلی و فرعی، سقف تعداد نسخه و هرس خودکار تاریخچه. Check-in / Check-out. **Content Approval** همراه با «امنیت آیتم پیش‌نویس»: پیش‌نویس را چه کسی ببیند؛ همهٔ خوانندگان، فقط ویرایشگرها، یا فقط تأییدکنندگان و نویسنده.
- **حاکمیت:** برچسب نگهداری و اعلام «سابقه» (record) که آن را تغییرناپذیر می‌کند (Purview). برچسب حساسیت. امضای الکترونیک Microsoft 365 (GA در Ignite 2025). تأیید (approval) در Lists.
- **بازنشستگی‌ها:** Workflowهای SharePoint 2013 در SharePoint Online کنار گذاشته شدند [تاریخ دقیق: ۲۰۲۶، نامطمئن]. پشتیبانی InfoPath Forms Services هم پایان یافت.

**مدل دسترسی (مرجع کلیدی برای روال)**
- **سطوح مجوز (Permission Levels):** بسته‌ای از مجوزهای پایه (حدود ۳۳ مجوز در سه دسته: فهرست، سایت، شخصی). سطوح پیش‌فرض: Full Control، Design، Edit، Contribute، Read و Limited Access. در Server سطوح View Only، Approve، Manage Hierarchy و Restricted Read هم هست. Full Control و Limited Access قابل تغییر نیستند.
- **گروه‌ها:** گروه‌های SharePoint (Owners، Members، Visitors) و گروه‌های AD/Entra.
- **وراثت:** مجوز از سایت به فهرست، از فهرست به پوشه و از پوشه به آیتم به ارث می‌رسد و در هر سطح قابل شکستن است.
- **Limited Access:** مستقیماً قابل اعطا نیست. وقتی به یک آیتم دسترسی داده می‌شود، SharePoint خودش آن را روی والدها می‌گذارد تا کاربر بتواند به آیتم برسد، بدون اینکه چیز دیگری ببیند.
- **مجوز سطح آیتم در تنظیمات فهرست:** خواندن «همه» یا «فقط مال خودم»؛ ایجاد و ویرایش «همه»، «فقط مال خودم» یا «هیچ».
- **Security trimming:** نتایج جست‌وجو، ناوبری و Copilot فقط چیزهایی را نشان می‌دهند که کاربر به آن دسترسی دارد.
- **ابزار «Check Permissions»:** توضیح می‌دهد چرا یک کاربر به یک شیء دسترسی دارد.
- **حدود عملیاتی:** آستانهٔ نمایش فهرست ۵٬۰۰۰ آیتم است. سقف مجوز یکتا برای هر فهرست ۵۰٬۰۰۰ است، ولی توصیهٔ عمومی حدود ۵٬۰۰۰ است [عدد از اسناد «حدود سرویس»، در این جست‌وجو تأیید نشد].
- **SharePoint Advanced Management:** Restricted Content Discovery: مخفی کردن سایت از جست‌وجو و Copilot. Restricted Access Control. گزارش‌های Data Access Governance (اشتراک بیش‌ازحد). SharePoint Admin Agent (پیش‌نمایش، Ignite 2025): مجوزهای پراکنده و سایت‌های غیرفعال را شناسایی و سیاست اعمال می‌کند.

**هوش مصنوعی**
- **مسیر نام‌ها:** Syntex ← SharePoint Premium (۲۰۲۳). سپس قابلیت‌ها جابه‌جا و نام‌ها عوض شد؛ مثلاً «document processing for Microsoft 365» و autofill column با پرداخت به‌ازای مصرف [نام‌گذاری در حال تغییر؛ نامطمئن].
- **Knowledge Agent:** پیش‌نمایش از مهر ۱۴۰۴ (سپتامبر ۲۰۲۵) و سپس «Copilot in SharePoint». طبق MC1311968، پیش‌نمایش opt-out از نیمهٔ خرداد ۱۴۰۵ (ژوئن ۲۰۲۶) برای کاربران دارای مجوز Copilot شروع شد. قابلیت‌ها: ساخت سایت، صفحه، فهرست و کتابخانه با زبان طبیعی و با رویکرد «اول طرح، بعد اجرا». ساخت فهرست از فایل‌های موجود، با تأیید انسان. عامل‌هایی که یک List تا ۲۰٬۰۰۰ آیتم را منبع دانش قرار می‌دهند. گزارش HTML تعاملی از محتوا (تیر ۱۴۰۵). تنظیمات «Site AI» برای مالک سایت.
- **Ignite 2025:** استدلال روی metadata و درک صفحات intranet: GA. خواندن فایل رمزشده با رعایت برچسب حساسیت و DLP: GA. مدیریت عامل‌ها در Admin Center و گزارش مصرف: GA.

**نصب on-prem:** تنها نسخهٔ on-prem پشتیبانی‌شده SharePoint Server Subscription Edition است. Copilot و قابلیت‌های Premium را ندارد. پشتیبانی 2016 و 2019 در ۲۳ تیر ۱۴۰۵ (2026-07-14) پایان یافت. Power Platform فقط ابری است؛ on-prem data gateway فقط اتصال برقرار می‌کند.

**نقاط ضعف:** موتور فرآیند واقعی ندارد؛ workflowهای کلاسیک بازنشسته شده‌اند. پراکندگی مجوزهای یکتا مشکل همیشگی است و Copilot آن را به «نشت اطلاعات» تبدیل کرد. تقویم جلالی بومی ندارد. در انواع تقویم SharePoint نوع Persian نیست و بازار ایران از افزونه‌های محلی استفاده می‌کند [برآورد بر اساس SPCalendarType]. هزینه و وابستگی به ابر.

**درس‌ها برای روال:** «سطح مجوز = بستهٔ بیت‌های مجوز». وراثت با امکان شکستن و «بازگشت به وراثت». Limited Access خودکار. امنیت پیش‌نویس در گردش تأیید. Security trimming سراسری از جمله در AI. ابزار توضیح دسترسی. گزارش اشتراک بیش‌ازحد و «مخفی‌سازی از کشف» قبل از فعال کردن RAG. content type و ستون اشتراکی.

#### ۲.۲.۲ Power Automate، Power Apps، Dataverse، Microsoft Forms

**بخش‌ها**
- **Power Automate:** Cloud flow (بیش از ۱٬۰۰۰ کانکتور) و Desktop flow (RPA). **Approvals:** حالت‌های «همه باید تأیید کنند» و «اولین پاسخ»، و پاسخ‌های سفارشی. **Business Process Flow:** مراحل گام‌به‌گام هدایت‌شده روی رکورد Dataverse. Process Mining و Task Mining.
- **Power Apps:** Canvas، Model-driven (روی Dataverse)، Power Pages و زبان Power Fx.
- **Dataverse:** جدول، رابطه، قاعدهٔ کسب‌وکار و ممیزی.
- **Microsoft Forms:** پرسش‌های گزینه‌ای، متن، امتیاز، تاریخ، رتبه‌بندی، Likert، بارگذاری فایل و NPS؛ همچنین بخش‌بندی، انشعاب (branching) و آزمون (quiz).

**هوش مصنوعی**
- ساخت flow با زبان طبیعی (Copilot).
- AI Builder: پردازش سند، پیش‌بینی و طبقه‌بندی.
- **موج ۱ سال ۲۰۲۶ (فروردین تا شهریور ۱۴۰۵):** کنش‌های مبتنی بر Copilot Studio درون cloud flowها. فراخوانی desktop flow توسط Copilot Studio. خودترمیمی (self-healing) desktop flow. **کاوش فرآیند شیءمحور: GA.** «process intelligence studio» با KPI سفارشی و اتصال Fabric. سیاههٔ یکپارچهٔ flowها، agent flowها و agent workflowها: GA (اسفند ۱۴۰۴).
- **Copilot in Forms:** قابلیت‌های عامل‌محور از فروردین ۱۴۰۴ (آوریل ۲۰۲۵) با مجوز Copilot. Copilot منطق انشعاب را هم مرور می‌کند.

**مدل دسترسی Dataverse (مرجع کلیدی)**
- **Business Unit** سلسله‌مراتبی است.
- **Security Role** = امتیاز × عمق. امتیازها: Create، Read، Write، Delete، **Append**، **Append To**، **Assign** و **Share**. عمق: None، User، Business Unit، Parent: Child BU و Organization.
- **Team:** owner team، access team و تیم متصل به گروه Entra.
- **اشتراک‌گذاری رکورد** (record sharing).
- **امنیت سلسله‌مراتبی:** مدیر زیردستان را می‌بیند، بر اساس manager یا position.
- **پروفایل امنیت فیلد** (Field Security Profile).
- **سیاست DLP کانکتورها** برای هر محیط.

**نصب:** فقط ابری.

**درس‌ها برای روال:** **عمق دسترسی بر اساس چارت سازمانی:** فقط خودم، واحد من، واحد من و زیرواحدها، کل سازمان. تفکیک Append/Append To (اجازهٔ پیوست کردن یک رکورد به رکورد دیگر) و Assign/Share. Business Process Flow: نوار مراحل بالای فرم. DLP روی کانکتورها.

#### ۲.۲.۳ Microsoft Project Web App (PWA) و Project Server

**وضعیت:** Project Online در ۸ مهر ۱۴۰۵ (2026-09-30) بازنشسته شد. Project Server Subscription Edition همچنان on-prem پشتیبانی می‌شود. پشتیبانی Project Server 2016/2019 در ۲۳ تیر ۱۴۰۵ پایان یافت.

**دو حالت امنیتی:** **SharePoint permission mode** (پیش‌فرض). **Project Server permission mode** (ریزدانه). تغییر بین دو حالت همهٔ تنظیمات امنیتی را پاک می‌کند.

**مدل امنیتی Project Server permission mode (مرجع کلیدی برای روال)**
- **کاربر، گروه، Category و Security Template.**
- **دو نوع مجوز:** مجوز **سراسری** (Global)، مثل «ورود»، «پروژهٔ جدید»، «مدیریت کاربران و گروه‌ها» و «مدیریت جانشین‌ها». مجوز **Category**، مثل «باز کردن پروژه»، «ذخیره»، «ویرایش فیلدهای خلاصه»، «تخصیص منبع» و «تأیید timesheet».
- **هر مجوز سه حالت دارد:** Allow، Deny یا تنظیم‌نشده (که یعنی Not Allow). **Deny بر هر Allow دیگری غلبه می‌کند**، حتی اگر از گروه دیگری آمده باشد.
- **Category = مجموعهٔ پویا از اشیا (پروژه، منبع، نما) که مجوزهای گروه روی آن اعمال می‌شود.** پنج Category پیش‌فرض: My Tasks، My Projects، My Resources، My Direct Reports و My Organization. **قواعد پویا نسبت به کاربر جاری:** کاربر مالک پروژه یا Status Manager است. کاربر عضو تیم پروژه است. مالک پروژه از طریق RBS زیرمجموعهٔ کاربر است. منبعی از تیم پروژه زیرمجموعهٔ RBS کاربر است. مقدار RBS مالک پروژه با کاربر یکی است. برای منابع: «خودِ کاربر»، «زیرمجموعه یا زیرمجموعهٔ مستقیم در RBS» و «هم‌مقدار RBS».
- **RBS (Resource Breakdown Structure):** فیلد سلسله‌مراتبی روی منابع (عملاً چارت سازمانی) که امنیت را می‌راند.
- **گروه‌ها و قالب‌های پیش‌فرض:** Administrators، Executives، Portfolio Managers، Portfolio Viewers، Project Managers، Resource Managers، Team Leads و Team Members. Security Template نقطهٔ شروع استاندارد برای اعطای مجوز به نقش است.
- **جانشین (Delegate):** کاربر می‌تواند «به‌جای» دیگری عمل کند و جلسهٔ جانشینی ثبت می‌شود.
- **Project Permissions:** مدیر پروژه به افراد خاص روی پروژهٔ خودش مجوز می‌دهد.
- **غیرفعال‌سازی قابلیت در سطح نمونه:** با Disable Permissions می‌توان یک قابلیت را برای همه خاموش کرد.
- **همگام‌سازی گروه AD با گروه PWA.**

**درس‌ها برای روال (مهم‌ترین):** «Category پویا» یعنی **دامنهٔ نسبی**، مثل «پرونده‌هایی که من آغازگرشان هستم»، «کارهای واحدهای زیرمجموعهٔ من» یا «پرونده‌هایی که در آن‌ها مشارکت داشته‌ام». این دامنه‌ها باید به‌جای فهرست ثابت اشیا با قاعده تعریف شوند. Deny-wins. تفکیک مجوز سراسری از مجوز شیء. قالب امنیتی. جانشینی با ثبت جلسه. همگام‌سازی گروه AD. کلید خاموش‌کردن قابلیت در سطح نمونه.

---

### ۲.۳ موتورهای BPM: Camunda 8، Flowable، Bonita، jBPM/Kogito، ProcessMaker

#### Camunda 8 (Modeler، BPMN/DMN/Forms، Tasklist، Operate، Optimize، عامل‌ها)

**بخش‌ها**
- Web Modeler و Desktop Modeler (BPMN، DMN، Form).
- Orchestration Cluster: از 8.8 موتور Zeebe، Operate، Tasklist و Identity در یک جزء یکپارچه شده‌اند.
- Connectors، Optimize و Console.
- Test Studio و Camunda Process Test (آزمون low-code در 8.10).
- Marketplace.

**پوشش BPMN**
- **وظایف:** service، user، script (FEEL)، business rule، send و receive.
- **دروازه‌ها:** exclusive، parallel، inclusive و event-based.
- **رویدادها:** timer، message، signal، error، escalation، compensation، link و terminate.
- **زیرفرآیندها:** embedded، event sub-process، **ad-hoc sub-process (از 8.7)** و call activity.
- **multi-instance.**
- **listenerها:** execution listener و user task listener. global user task listener از 8.9 اضافه شد.
- **زبان عبارت:** FEEL.

**فرم (form-js)**
- ۲۱ عنصر: Text view، HTML، Image، iFrame، Table، Text field، Text area، Number، Datetime، Checkbox، Radio، Select، Checklist، Taglist، Filepicker، Group، Dynamic list، Expression field، Spacer، Separator و Button.
- نمایش شرطی و اعتبارسنجی با FEEL.

**هوش مصنوعی و نسخه‌ها**
- **8.7 (فروردین ۱۴۰۴):** ad-hoc sub-process و پردازش هوشمند سند (IDP).
- **8.8 (مهر ۱۴۰۴):** AI Agent connector همراه با ad-hoc sub-process چندنمونه‌ای به‌عنوان «جعبه‌ابزار» عامل. فرآیند آن‌قدر به connector برمی‌گردد که مدل دیگر ابزاری صدا نزند. ابزارهای عامل می‌توانند هر عنصری باشند، حتی user task (انسان در حلقه). MCP Client connector و Vector DB connector (حافظهٔ بلندمدت).
- **8.9 (GA در ۲۵ فروردین ۱۴۰۵):** پایگاه دادهٔ رابطه‌ای برای ذخیره‌سازی ثانویه. global user task listener. **لاگ ممیزی متمرکز.** CLI به نام c8ctl. MCP در Orchestration Cluster.
- **8.10 (GA در ۲۱ مهر ۱۴۰۵):** **Agent visibility:** می‌توان دید کدام پیام‌ها، ورودی‌ها و پاسخ‌های ابزار گام بعدی عامل را شکل داده‌اند. Agent Instance API برای عامل‌های بیرونی مثل LangGraph و CrewAI. AI Agent Task و AI Agent Sub-process به‌صورت element template بومی. Test Studio. نظام طراحی جدید. حذف پشتیبانی PostgreSQL 14.
- **Camunda 7 Community:** با 7.24 (۲۲ مهر ۱۴۰۴) به پایان رسید. نسخهٔ Enterprise تا ۲۰ فروردین ۱۴۰۹ (2030-04-09) وصله دریافت می‌کند.

**مدل دسترسی (8.8 به بعد)**
- **صاحبان مجوز:** User، Group، Role، Client و Mapping rule. Mapping rule ادعاهای OIDC را به نقش، گروه یا tenant نگاشت می‌کند.
- **منابع و مجوزها:** هر نوع منبع (PROCESS_DEFINITION، DECISION_DEFINITION، DOCUMENT، SECRET، TENANT، AUDIT_LOG و غیره) مجوزهای خودش را دارد.
  - مثال: روی PROCESS_DEFINITION مجوزهای CREATE_PROCESS_INSTANCE، READ_USER_TASK، COMPLETE_USER_TASK و MODIFY_PROCESS_INSTANCE تعریف شده‌اند.
- **مجوز مبتنی بر ویژگی برای USER_TASK:** شرط روی assignee، candidateUsers یا candidateGroups، با کنش‌های READ، CLAIM و COMPLETE.
  - **نکتهٔ مهم:** مجوز سطح فرآیند (READ_USER_TASK) بر بررسی سطح task غلبه می‌کند.
- **چندمستأجری (tenant).**
- **پیش‌فرض:** کاربر هیچ مجوزی ندارد.
- **SECRET:** تفکیک READ از REVEAL.

**نصب:** SaaS و Self-Managed (Kubernetes با Helm، یا Docker). استفادهٔ تولیدی از Self-Managed مجوز تجاری می‌خواهد [جزئیات مجوز: نامطمئن]. زیرساخت سنگین است: تا 8.9 به Elasticsearch یا OpenSearch نیاز داشت.

**نقاط ضعف:** توسعه‌دهنده‌محور است. ماژول داده و فهرست و مدیریت سند ندارد. تجربهٔ کاربری Tasklist ساده است. RTL و جلالی ندارد. عملیات و نگهداری سنگین است. هزینهٔ مجوز.

**درس‌ها برای روال:** ad-hoc sub-process به‌عنوان ابزارخانهٔ عامل. ثبت کامل رد عامل. task listener سراسری برای قاعده‌های حاکمیتی. لاگ ممیزی متمرکز. مهاجرت و اصلاح نمونهٔ در حال اجرا. Operate برای رسیدگی به خطا (incident). آزمون فرآیند. تفکیک READ و REVEAL برای اسرار.

#### Flowable
- **اجزا:** Flowable Work، Engage، Design و Control. موتورهای BPMN، **CMMN** (مدیریت پرونده) و DMN.
- **2025.1 (تابستان ۲۰۲۵):** عامل‌های AI در چهار نوع و «دکمهٔ AI» در نمای پرونده. اتصال به عامل‌های بیرونی (AWS Bedrock، Azure AI، Salesforce).
- **2025.2 (آذر ۱۴۰۴):** ارکستراسیون چندعاملی حاکمیت‌شده.
- **2026.1:** **سطوح خودمختاری** قابل‌تنظیم: AI تا چه حد استدلال کند، تصمیم بگیرد و عمل کند. سرور MCP که دستیار متصل را قادر می‌کند کارهای قابل‌مشاهدهٔ کاربر را بیابد و تکمیل کند.
- **نصب:** on-prem و ابری. موتورها متن‌باز هستند.

#### Bonita (Bonitasoft)
- Studio و Runtime، BPMN، UI Builder یکپارچه در Studio (2025.2).
- **2025.2:** کانکتورهای AI (Ask، Extract، Classify) با **Ollama محلی**.
- **2026.1:** AI Agent Orchestrator و کانکتورهای WhatsApp و Telegram [بر اساس صفحهٔ وبینار].
- تبدیل متن به BPMN.
- on-prem قوی؛ نسخهٔ Community و Enterprise.

#### jBPM / Kogito (Apache KIE)
- هنوز در مرحلهٔ incubation بنیاد Apache است. نسخه‌ها: 10.0، 10.1 و **10.2.0 (اردیبهشت ۱۴۰۵)**. فارغ‌التحصیلی از incubation تا پایان ۲۰۲۶ هدف‌گذاری شده است.
- BPMN، DMN، قواعد Drools و Kogito ابرمحور.
- محصول کاربرپسند ندارد و کتابخانه‌محور است.
- **درس:** انطباق با DMN TCK.

#### ProcessMaker (اکنون ادغام‌شده با Decisions)
- **بخش‌ها:** Process Modeler (BPMN 2.0). **Screen Builder:** فرم، نمایش، ایمیل، فرم گفت‌وگویی (conversational)، screen تودرتو، خصیصهٔ محاسباتی و watcher. Scripts چندزبانه در Docker. Decision Tables؛ حالت **Multi-Hit** در بهار ۲۰۲۵ اضافه شد. Data Connectors و Collections (انبارهٔ داده). **Vocabularies:** اعتبارسنجی دادهٔ درخواست با JSON Schema؛ قرارداد داده برای هر فرآیند. Saved Search و زبان پرس‌وجوی PMQL. Process Intelligence (کاوش فرآیند)، IDP، PM Blocks (قطعهٔ فرآیند قابل‌استفادهٔ مجدد)، Launchpad و Cases.
- **هوش مصنوعی:** ProcessMaker AI (۲۰۲۳): تولید فرآیند از متن و موتور تصمیم. **FlowGenie:** عامل‌های LLM برای انجام task. **RAG Collections** (بهار ۲۰۲۵): دانش اختصاصی سازمان برای عامل‌ها. زمستان ۲۰۲۵: تبدیل فرم‌های پیچیده به تجربهٔ گفت‌وگویی و عامل FlowGenie درون چت. **ادغام با Decisions در ۱۹ آبان ۱۴۰۴ (2025-11-10)** با تمرکز بر بازار BOAT.
- **دسترسی:** مجوز بر حسب نوع دارایی (فرآیند، screen، اسکریپت و غیره). مجوز «شروع» روی start event. **قواعد تخصیص task:** کاربر، گروه، درخواست‌دهنده، مسئول task قبلی، مدیر فرآیند، self-service و عبارت قاعده. تخصیص مجدد و تشدید (escalation).
- **نصب:** ابر و on-prem سازمانی. پشته PHP/Laravel و MySQL است. ProcessMaker 3 متن‌باز پایهٔ نسخهٔ بومی فراگستر است.
- **ضعف:** AI عمدتاً به LLM ابری وابسته است [برآورد]. فارسی و جلالی بومی نیست. ابهام آینده پس از ادغام.
- **درس‌ها:** فرم گفت‌وگویی. Vocabularies (قرارداد داده). PM Blocks. Multi-hit decision table. RAG Collection با دامنهٔ فرآیند.

---

### ۲.۴ iBPMS و Low-code سازمانی

#### Pega (Infinity '25، GenAI Blueprint، Process AI)
- **بخش‌ها:** Case Lifecycle Management (مرحله، گام، فرآیند). App Studio و Dev Studio، رابط Constellation. **Blueprint:** طراحی با AI؛ در ۲۰۲۵ عامل‌هایی اضافه شد که دارایی‌های قدیمی را تحلیل می‌کنند (ویدئو، سند، نمودار فرآیند، کد). عبارت «GenAI» از نام رسمی حذف شده است. Customer Decision Hub. **Process AI:** تصمیم و پیش‌بینی بلادرنگ درون فرآیند. Process Mining. **Knowledge Buddy:** RAG با ارجاع. GenAI Coach/Autopilot.
- **Infinity '25 (مهر ۱۴۰۴):** «Predictable AI». **Agentic Process Fabric:** یک عامل گفت‌وگویی عامل یا سامانهٔ مناسب را انتخاب و اعزام می‌کند. Fabric بعداً عرضه شد.
- **دسترسی:** Access Group (پورتال، نقش‌ها، work pool). Access Role با Access of Role to Object (ARO) و سطح تولید (production level). Access When، **Access Deny** و Privilege. **ABAC (Access Control Policy):** شامل Read، Update، Delete، **Discover** (دانستن وجود رکورد بدون دیدن محتوا)، PropertyRead و PropertyEncrypt. Workbasket و مسیریابی مهارت‌محور.
- **نصب:** Pega Cloud و client-managed (on-prem). **GenAI عمدتاً مخصوص Pega Cloud است.** on-prem از طریق «هیبرید» یا اتصال مدل خودِ مشتری ممکن است؛ BYOM در Infinity '26 [نامطمئن].
- **ضعف:** گران، پیچیده و نیازمند متخصص. BPMN-بومی نیست.
- **درس:** مجوز «Discover». مجوز رمزگذاری سطح ویژگی. مسیریابی مهارت‌محور. «Predictable AI» یعنی عامل‌ها در مسیرهای مقید و منطبق کار کنند.

#### Appian
- **بخش‌ها:** Process Modeler، Interfaces (SAIL)، Records و **Data Fabric**. در آبان ۱۴۰۴ ظرفیت Data Fabric به ۵۰ میلیون ردیف رسید، سرعت نوشتن ۵ برابر شد و رمزگذاری شفاف (TDE) اضافه شد. Decisions، **Process HQ** (کاوش و بینش)، Portals، RPA و IDP.
- **AI:** **Agent Studio** (GA در 25.4، آبان ۱۴۰۴): هدف به زبان طبیعی تعریف می‌شود و عامل دسترسی و حاکمیت را از پلتفرم به ارث می‌برد. **Composer** (GA): تولید برنامه از سند نیازمندی و مدل داده. **فصل اول ۲۰۲۶:** چندعاملی (عامل‌ها ابزار هم می‌شوند)، دستورالعمل عامل به Markdown و ممیزی گام‌به‌گام. جست‌وجوی معنایی روی Data Fabric برای عامل‌های بیرونی. تحلیل گلوگاه با MCP.
- **دسترسی:** گروه با **قاعدهٔ عضویت پویا**. نقش امنیتی شیء (Viewer، Editor، Manager، Administrator، **Deny**). امنیت سطح رکورد و ردیف.
- **نصب:** ابر، و self-managed روی Kubernetes. **از 26.10، هوش مصنوعی در self-managed با مدل خودِ مشتری (BYO AI Provider) و حتی آفلاین ممکن است.** پیش از آن فقط روی AWS بود. قابلیت‌های AI پیش‌فرض خاموش است و با تیکت پشتیبانی روشن می‌شود.
- **درس:** عضویت پویای گروه بر اساس ویژگی کاربر. «AI خاموش به‌صورت پیش‌فرض». حالت «اول طرح» در تولید برنامه.

#### ServiceNow (App Engine، Workflow Studio / Flow Designer، Now Assist)
- **بخش‌ها:** App Engine Studio، UI Builder و جدول‌ها. Workflow Studio: Flow Designer، Playbook (Process Automation Designer) و Decision Builder. IntegrationHub، Process Mining و Platform Analytics. AI Control Tower.
- **AI:** Now Assist (for Creator و App Engine). **Build Agent:** flow و عامل را می‌سازد و ویرایش می‌کند. AI Agents و AI Agent Orchestrator. **نسخهٔ Australia (GA در اردیبهشت ۱۴۰۵):** کنش بومی «Use an AI Agent» در Flow Designer. playbook تودرتو. **مکث عامل، ارائهٔ اصلاح و ادامه با برنامه‌ریزی مجدد.** تحلیل اجرای flow.
- **دسترسی:** نقش‌ها. **ACL** روی جدول، فیلد و رکورد با عملیات read، write، create و delete و ترکیبی از نقش، شرط و اسکریپت. ACL از نوع Deny-unless [نسخهٔ معرفی: نامطمئن]. **Domain separation** برای چندمستأجری درون یک نمونه. Delegate.
- **نصب:** SaaS. **Private Stack** (پیش‌تر «self-hosted»): هوش مصنوعی مولد روی GPU مشتری، تصاویر سالی دو بار به‌روز می‌شوند، عامل‌ها از نسخهٔ Zurich. بخشی از قابلیت‌های Now Assist برای self-hosted در دسترس نیست.
- **درس:** ACL فیلد و رکورد. domain separation برای هلدینگ بانک و شرکت‌های تابعه. کنترل «مکث، اصلاح، ادامه» برای عامل.

#### IBM Business Automation Workflow (BAW) / Cloud Pak for Business Automation
- **بخش‌ها:** Process Designer، Case، Workplace، Business Automation Insights، FileNet Content و ODM.
- **AI:** CP4BA 25.0.0 (تیر ۱۴۰۴): Workflow Assistant مبتنی بر watsonx.ai (خلاصه، مدیریت تیم، پیش‌نویس). BAW 25.0.1: فراخوانی عامل‌های watsonx Orchestrate با MCP. Authoring Assistant (پیش‌نمایش ۲۰۲۶).
- **نصب:** on-prem سنتی یا کانتینری روی OpenShift. سنگین و گران است.

#### Bizagi
- **بخش‌ها:** Modeler (BPMN رایگان)، Studio، Automation (اجرای ابری)، Pipelines و AI Hub.
- **AI:** Ask Ada (گفت‌وگو و نمودار). **AI Workers** (بهار ۲۰۲۵): پیش‌انجام taskهای انسانی با سطوح مختلف خودمختاری. پاییز ۲۰۲۵ (۳۰ آبان ۱۴۰۴): استدلال عامل روی دادهٔ تاریخی موجودیت‌ها. MCP. کاتالوگ دانش سازمانی. **یادگیری تقویتی از تصمیم‌های گذشتهٔ کاربران.** بهار ۲۰۲۶ (۱۰ اردیبهشت ۱۴۰۵): طراحی، ارکستراسیون و پایش AI. تابستان ۲۰۲۶: Kafka و شاخص‌های AI [از منبع ثانویه]. AI روی Azure OpenAI اجرا می‌شود.
- **نصب:** ابرمحور. on-prem قدیمی [نامطمئن]. نسخه‌های بومی‌شده در ایران استفاده شده‌اند (بر اساس یک مقالهٔ فارسی).
- **درس:** AI Worker که «پیش‌نویس تصمیم» را آماده می‌کند و از تأیید یا رد انسان یاد می‌گیرد.

#### Tungsten (Kofax) TotalAgility
- **بخش‌ها:** IDP (پیشتاز)، BPM، RPA و مدیریت تصمیم.
- **AI:** TotalAgility 8: Copilotها. 8.1. **2025.2 (شهریور ۱۴۰۴):** همکاری چندعاملی، سه رده (Standard، Advanced، Enterprise)، Quick AI Agents و **Case Agent** (پرسش با زبان طبیعی از دادهٔ پرونده). 2026.1: عامل‌ها در سراسر IDP.
- **نصب:** on-prem در نسخه‌های تاریخی [برای 2025.x نامطمئن].
- **درس:** «ایستگاه اعتبارسنجی انسانی» کنار سند، که برای مدارک تسهیلات و KYC اهمیت دارد.

#### Nintex (Automation CE، K2، Workflow)
- **AI:** AI Workflow Generator (فروردین ۱۴۰۴). شش کنش AI در پردازش سند و پیش‌نمایش Agent Designer (مهر ۱۴۰۴). عامل‌های supervisor و چندعاملی (اسفند ۱۴۰۴)، در بتای باز (فصل دوم ۲۰۲۶).
- **K2 (on-prem):** 5.9 (بهمن ۱۴۰۴): چارچوب کنترل سفارشی فرم. **5.9.1 (حدود اردیبهشت ۱۴۰۵):** **موتور AI میزبانی‌شدهٔ محلی بدون وابستگی به API بیرونی.** کنش‌ها: تحلیل احساس و نمره‌دهی شدت. راه‌اندازی خودکار OIDC. بهبود دسترس‌پذیری WCAG.
- **درس:** کنش‌های AI ساده و محلی (طبقه‌بندی، احساس، شدت) که شهروند-توسعه‌دهنده به‌راحتی در فرم یا گردش‌کار استفاده کند.

#### Kissflow
- **بخش‌ها:** Process، Board، App، Dataform، Integration و Analytics.
- **AI:** تولید صفحه، مدل داده، workflow، نقش و ناوبری از prompt یا سند نیازمندی. Kissflow Assist: پاسخ از دادهٔ زنده. دکمهٔ «Analyze» در process builder. نقشهٔ راه ۲۰۲۶ [ادعای فروشنده، بدون تعهد]: AI Agents، کنترل‌سنتر پلتفرم AI و **پیشنهاد تصمیم تأیید**. همهٔ قابلیت‌های AI قابل خاموش شدن است.
- **نصب:** فقط ابری.

#### Zoho Creator
- **AI:** **Zia App Builder:** برنامه از prompt یا سند. دو حالت دارد: **Build** و **Plan**؛ در Plan ابتدا سند نیازمندی (BRD) نمایش داده و اصلاح می‌شود. Zia Agents. چند ارائه‌دهندهٔ LLM (OpenAI، Anthropic، Google، Zoho GenAI).
- **نصب:** ابری. on-prem در منابع دیده نشد.

#### monday.com
- **۱۶ اردیبهشت ۱۴۰۵:** بازتعریف به «AI Work Platform».
- **اسفند ۱۴۰۴:** عامل‌ها مثل کاربر ثبت‌نام و احراز هویت می‌کنند و **با همان مجوزهای انسان** کار می‌کنند. پیش از استقرار احراز صلاحیت می‌شوند.
- monday magic (Board از prompt) و monday vibe (نرم‌افزار از prompt؛ بیش از ۱۷٬۰۰۰ برنامه، ادعای فروشنده).
- **حالت شبیه‌سازی** و ردگیری اینکه «عامل چه کرد و چرا».
- **درس:** عامل باید principal مستقل در IAM باشد، با هویت، مجوز و ممیزی خودش.

---

### ۲.۵ فرم‌سازها

#### Form.io
- **ماهیت:** فرم مبتنی بر JSON Schema به‌اضافهٔ API خودکار. Renderer متن‌باز است و سرور Enterprise تجاری.
- **Self-hosted:** داده در MongoDB سازمان. فایل‌ها در S3، Azure Blob یا دیسک محلی؛ برای air-gapped، SeaweedFS. ادعای فروشنده: ۹۰٪ مشتریان self-hosted هستند.
- **اجزا:** انواع فیلد: متن، عدد، ارز، تاریخ، روز، زمان، آدرس، امضا، فایل. ساختارها: Data Grid، Edit Grid، Container، Nested Form، Tabs، Panel و Wizard. Logic (trigger و action). مقدار محاسباتی. **Actions:** ایمیل، webhook، اتصال SQL و انتساب نقش. **Resources:** مدل داده.
- **دسترسی:** نقش‌ها روی هر فرم (create، read، update و delete برای «خود» یا «همه») و دسترسی روی هر submission بر اساس فیلد.
- **۲۰۲۶:** Enterprise Form Builder Module (۲۵ فروردین ۱۴۰۵). **سرور MCP**، Skills و افزونهٔ کدنویسی عامل‌محور متصل به نصب self-hosted (۲ اردیبهشت ۱۴۰۵). Universal Agent Gateway. E-Sign+. تبدیل PDF به فرم و خروجی PDF.
- **ضعف:** توسعه‌دهنده‌محور است و BPMN ندارد.

#### SurveyJS
- **اجزا:** Form Library (MIT)، Survey Creator (تجاری)، Dashboard و PDF Generator.
- **همهٔ اجزا سمت مشتری اجرا می‌شوند و سرور با خود ماست.** بنابراین برای air-gapped ایده‌آل است.
- **انواع پرسش:** text (با inputType)، comment، checkbox، radiogroup، dropdown، tagbox، boolean، ranking، rating، imagepicker، file و signaturepad. matrix، matrixdropdown و matrixdynamic. multipletext، paneldynamic و expression.
- **منطق:** visibleIf، enableIf، requiredIf و setValueIf. triggerها (complete، setvalue، copyvalue، skip، runexpression). calculatedValues و تابع سفارشی همگام یا ناهمگام. choicesByUrl.
- **چندزبانه و RTL** [پشتیبانی فارسی: بر اساس دانش پیشین، در این جست‌وجو تأیید نشد].
- **۲۰۲۶:** **AI Form Response Extractor:** کتابخانهٔ MIT برای تبدیل سند اسکن‌شده به دادهٔ ساخت‌یافته (اردیبهشت ۱۴۰۵). Linter در JSON Editor. اعتبارسنجی عبارت‌های منطق. حالت نمایش فقط‌خواندنی به‌صورت متن. `requireTrue` برای boolean. این موارد بر اساس فهرست ComponentSource است [تاریخ‌ها نامطمئن].
- **درس:** مدل منطق SurveyJS الگوی خوبی برای زبان قواعد فرم روال است. Linter فرم. حالت نمایش متنی برای مرور پرونده.

#### Jotform
- **AI Workflow Builder:** توصیف متنی را به مجموعه‌ای از فرم، task و تأیید با نقاط تصمیم تبدیل می‌کند.
- قالب‌های تأیید (خرید، مرخصی)، Tables، Sign و Apps.
- **AI Agents:** در گفت‌وگو فرم را پر می‌کنند و workflow تأیید را آغاز می‌کنند.
- **نصب:** ابری؛ نسخهٔ Enterprise با اقامت داده.

#### Typeform
- تجربهٔ گفت‌وگویی، هر بار یک پرسش.
- logic jump، متغیر و فیلد پنهان.
- **AI:** Creator AI، Interaction AI و Insights AI. «AI engagement platform» در Typeforum 2025 معرفی شد. انشعاب پویا.
- **نصب:** ابری.

#### Formstack
- فرم، سند و امضا.
- فرم‌ساز AI (از prompt به فیلد).
- ظاهراً در ۲۰۲۵ به **Intellistack** تغییر نام داده و محصول Streamline را عرضه کرده است [نامطمئن].
- **نصب:** ابری.

#### Microsoft Forms و Google Forms
- **MS Forms:** Copilot برای ایجاد، پالایش و مرور انشعاب‌ها؛ مجوز Copilot لازم است.
- **Google Forms:** Gemini برای ساخت فرم. **خلاصهٔ پاسخ‌های متنی** (خرداد ۱۴۰۴). **پیشنهاد پرسش** (مرداد ۱۴۰۴). هر دو فقط انگلیسی هستند و پلن پولی لازم است.
- هر دو فقط ابری‌اند، تقویم جلالی و اعتبارسنج ایرانی ندارند و برای بانک ایرانی قابل استفاده نیستند.

**جمع‌بندی فرم‌سازها برای روال:**
- AI در فرم‌سازها سه کار اصلی دارد: (۱) **ساخت فرم از توصیف یا تصویر**، (۲) **پر کردن گفت‌وگویی فرم**، (۳) **خلاصه و تحلیل پاسخ‌ها**.
- هر سه باید در روال، ولی محلی و فارسی، وجود داشته باشند.

---

### ۲.۶ کاوش فرآیند و تحلیل

#### Celonis
- **Process Intelligence Graph:** مدل شیءمحور. کاتالوگ اشیا و رویدادهای آماده.
- Studio و Action Flows.
- **Orchestration Engine:** GA در Celosphere 2025، بر پایهٔ فناوری Emporix.
- **سرور MCP فرآیندکاوی** که فروشنده «نخستین» می‌نامد.
- **AgentC** (۲۰۲۴، ارتقا در ۲۰۲۵).
- **Context Model** (اردیبهشت ۱۴۰۵): دوقلوی دیجیتال عملیات برای شبیه‌سازی سناریو توسط عامل‌ها.
- توافق خرید **Ikigai Labs** (هوش تصمیم).
- Agent Toolkit برای اتصال به عامل‌های AWS، Databricks، IBM، Microsoft و Oracle با MCP.
- Celosphere 2026 همزمان با تاریخ این سند (۱۰ تا ۱۲ آذر ۱۴۰۵) برگزار می‌شود و اعلان‌هایش هنوز بررسی نشده است.
- **نصب:** ابری [on-prem قدیمی کنار گذاشته شده؛ نامطمئن].

#### Microsoft Power Automate Process Mining / Process Advisor
- برخاسته از Minit [خرید ۲۰۲۲]؛ نسخهٔ دسکتاپ و ابری.
- **کاوش شیءمحور GA** در موج ۱ سال ۲۰۲۶.
- «process intelligence studio» با KPI سفارشی و اتصال Fabric.
- Task mining با ضبط فعالیت کاربر.
- **نصب:** ابری.

#### Camunda Optimize
- گزارش heatmap، مدت و فراوانی گره.
- branch analysis و outlier analysis.
- داشبورد، هشدار و KPI.
- فقط برای فرآیندهای Camunda. به Elasticsearch یا OpenSearch وابسته است [وضعیت پس از RDBMS در 8.9: نامطمئن].

**درس‌ها برای روال**
- استخراج خودکار لاگ رویداد از موتور، شامل:
  - پرونده، فعالیت، زمان شروع و پایان، انجام‌دهنده، واحد و ویژگی‌ها.
- تحلیل‌ها: نقشهٔ مستقیم (DFG) با فراوانی و زمان. variant. گلوگاه بر حسب واحد، شعبه و فرد. دوباره‌کاری (rework). **انطباق (conformance)** با مدل BPMN. مقایسهٔ دوره‌ها. KPI با هدف و هشدار.
- مرحلهٔ بعد: کاوش شیءمحور (پرونده + سند + مشتری) و «اگر-آنگاه» (شبیه‌سازی).

---

### ۲.۷ رقبای ایرانی (بانک‌ها و دستگاه‌ها)

> هشدار روش‌شناختی: بیشتر منابع فارسی، صفحات فروش یا رپورتاژ تبلیغاتی‌اند. چند سایت ایرانی هنگام جست‌وجو در دسترس نبودند: faragostar.net و netrise.net خطای 503 دادند و farayandgostar.com قابل resolve نبود. جدول زیر آمیزه‌ای از یافته‌های جست‌وجو و دانش پیشین است. مشتریان بانکی مشخص در منابع عمومی تأیید نشد.

| فروشنده / محصول | آنچه در منابع آمده | ارزیابی و یادداشت |
|---|---|---|
| **چارگون — دیدگاه (Didgah)** | BPMS تحت وب با مدل‌سازی **BPMN 2.0 در مرورگر بدون نصب**. اتصال به سامانه‌های دیگر با Service Task. نام شناخته‌شده در سازمان‌های بزرگ دولتی و خصوصی. نقاط قوت: پایداری، امنیت و هماهنگی با داده‌های پرسنلی و مالی. نقاط ضعف: وابستگی به اکوسیستم خود و هزینهٔ بالای استقرار و مجوز. | پیشتاز اتوماسیون اداری (نامه، ارجاع، جلسات، بایگانی). پلتفرم احتمالاً .NET و SQL Server [برآورد]. قابلیت AI عمومی یافت نشد. |
| **همکاران سیستم — راهکاران (Rahkaran)** | ابزار BPM در ERP راهکاران (ویدئوی ۱۳۹۵ در زومیت). مقالهٔ دانشی شرکت، Camunda، Bonita، ProcessMaker و Kissflow را به‌عنوان گزینهٔ BPMS معرفی می‌کند و «پشتیبانی فارسی» و «یکپارچگی با سامانه‌های داخلی» را معیار انتخاب می‌داند. | BPM در ERP تنیده است. محصول BPMS مستقل [نامطمئن]. |
| **رایورز (Rayvarz)** | در منابع فقط به «فرم‌ساز رایورز» اشاره شد. | تأمین‌کنندهٔ ERP، منابع انسانی و اتوماسیون اداری. جزئیات BPMS [نامطمئن]. |
| **فراگستر (Faragostar)** | BPMS آن **نسخهٔ بومی‌شده و فارسی‌شدهٔ ProcessMaker متن‌باز** است که با کارتابل اتوماسیون اداری فراگستر یکپارچه شده. فرم‌ساز گرافیکی دارد. نسخهٔ رایگان قابل دانلود هم دارد. | نمونهٔ روشن «بومی‌سازی موتور متن‌باز». همان محدودیت‌های ProcessMaker 3 را به ارث برده است [برآورد]. |
| **آی‌کن (ICAN)** | **Standard BPMS:** فرم‌ساز، گردش‌کار و سرویس، گزارش‌ساز. **Enterprise BPMS:** فرم‌ساز، گردش‌کار، گزارش‌ساز، پرتال، RAD (سیستم‌ساز) و **BAM**. | اشاره‌ای به BPMN 2.0، جلالی یا AI در صفحه نبود. |
| **پگاه آفتاب** | BPMS کم‌کد شامل فرم، گردش‌کار، شروط و قوانین، گزارش و داشبورد. توسعهٔ زیرسیستم‌های فرآیندی و غیرفرآیندی. | رپورتاژ تبلیغاتی. |
| **گراف (GraphBPMS)** | BPMS سازمانی بدون کد، همراه با توسعهٔ سامانه. | — |
| **شبکه فردا (Netrise)** | محصولات تخصصی **بانکی** مبتنی بر BPMS، مثل «ثبت درخواست تسهیلات» با پیگیری و اعلان به کارکنان. | نزدیک‌ترین رقیب «بانکی» در منابع. |
| **کتیبه (ورجاوند)** | طراحی فرآیند، مسیریابی کار، کنترل دسترسی و پایش عملکرد. | — |
| **سایرین** | شماران سیستم (فرم‌ساز به‌عنوان بخشی از BPMS)، سماطوس، فرزین (اتوماسیون اداری)، نسخه‌های بومی‌شدهٔ Bizagi. | — |

**نقاط قوت مشترک رقبای ایرانی** [برآورد]
- رابط فارسی و راست‌به‌چپ.
- **تقویم جلالی.**
- آداب کارتابل: ارجاع، پاراف و امضا. هامش (یادداشت حاشیه). رونوشت. پیگیری. پیش‌نویس. جانشین.
- شماره‌گذاری نامه و پرونده با سال شمسی.
- یکپارچگی با سامانه‌های پرسنلی و مالی داخلی.
- نصب on-prem.
- پشتیبانی محلی و خرید قانونی.

**نقاط ضعف مشترک** [برآورد]
- AI مولد ندارند یا بسیار محدود است.
- کاوش فرآیند ندارند.
- پوشش BPMN اغلب محدود به task کاربر و دروازهٔ انحصاری است؛ multi-instance، رویداد مرزی و جبران نادر است.
- کنترل دسترسی بیشتر نقش‌محور است و این‌ها کم است: وراثت، امنیت سطح ردیف و فیلد، Deny و دامنهٔ پویای چارتی.
- ممیزی تغییرناپذیر و ابزار تفکیک وظایف آماده ندارند.
- گزارش‌ساز ساده و غیرتحلیلی است.
- رابط‌ها قدیمی‌اند.
- وابستگی به مجوز SQL Server.

---

## ۳. ماتریس یکپارچهٔ قابلیت‌ها

راهنما:
- ● کامل یا قوی
- ◐ جزئی، با افزونه یا با محدودیت
- ○ ندارد
- ? نامعلوم

در ستون روال، اولویت پیشنهادی (P0/P1/P2) آمده است.

ستون «Microsoft» = SharePoint + Power Platform + PWA. ستون «ایرانی» = الگوی رایج BPMSهای ایرانی، نه یک محصول خاص [برآورد].

| حوزه / قابلیت | Jira | Microsoft | Camunda 8 | ProcessMaker | Pega | Appian | ServiceNow | ایرانی | **روال (هدف)** |
|---|---|---|---|---|---|---|---|---|---|
| **مدل‌سازی فرآیند** | | | | | | | | | |
| مدل‌ساز گرافیکی BPMN 2.0 | ○ | ◐ | ● | ● | ◐ | ● | ◐ | ● | **P0** |
| جدول تصمیم DMN و hit policy | ○ | ○ | ● | ● | ● | ● | ◐ | ◐ | **P0** |
| مدیریت پرونده و کار ad-hoc | ● | ◐ | ◐ | ◐ | ● | ● | ● | ◐ | **P1** |
| نسخه‌گذاری فرآیند و مهاجرت نمونهٔ در حال اجرا | ◐ | ○ | ● | ◐ | ● | ● | ◐ | ? | **P0/P1** |
| آزمون و شبیه‌سازی فرآیند | ○ | ○ | ● | ? | ◐ | ◐ | ◐ | ? | **P1** |
| تولید فرآیند از متن با AI | ◐ | ● | ● | ● | ● | ● | ● | ○ | **P1** |
| **موتور اجرا** | | | | | | | | | |
| کارتابل یا Tasklist | ● | ◐ | ● | ● | ● | ● | ● | ● | **P0** |
| قواعد تخصیص (نقش، چارت، بار کاری) | ◐ | ◐ | ◐ | ● | ● | ● | ● | ● | **P0** |
| SLA و تشدید با تقویم کاری | ● | ◐ | ◐ | ● | ● | ● | ● | ◐ | **P0 (جلالی)** |
| تأیید موازی «n از m» (multi-instance) | ◐ | ● | ● | ● | ● | ● | ● | ◐ | **P0** |
| رسیدگی به خطا: retry، repair و تغییر مسیر | ○ | ◐ | ● | ◐ | ● | ● | ● | ? | **P0** |
| **فرم** | | | | | | | | | |
| فرم‌ساز بصری | ◐ | ● | ● | ● | ● | ● | ● | ● | **P0** |
| منطق شرطی و فیلد محاسباتی | ◐ | ● | ● | ● | ● | ● | ● | ◐ | **P0** |
| جدول و بخش تکرارشونده | ◐ | ● | ● | ● | ● | ● | ◐ | ● | **P0** |
| وضعیت فیلد به تفکیک گام فرآیند | ◐ | ◐ | ◐ | ● | ● | ● | ● | ● | **P0** |
| تاریخ جلالی و اعتبارسنج‌های ایرانی | ○ | ○ | ○ | ○ | ○ | ○ | ○ | ● | **P0** |
| ساخت فرم با AI | ◐ | ● | ? | ● | ● | ● | ● | ○ | **P1** |
| **داده و فهرست** | | | | | | | | | |
| فهرست و جدول بدون کد با نما | ◐ | ● | ○ | ● | ● | ● | ● | ◐ | **P0** |
| زبان پرس‌وجو و فیلتر ذخیره‌شده | ● | ◐ | ◐ | ● | ◐ | ◐ | ● | ◐ | **P1** |
| **سند** | | | | | | | | | |
| کتابخانهٔ سند با نسخه و check-in | ○ | ● | ○ | ◐ | ◐ | ◐ | ◐ | ◐ | **P1** |
| IDP (استخراج و طبقه‌بندی) | ○ | ● | ● | ● | ● | ● | ● | ○ | **P1 (OCR فارسی)** |
| امضای الکترونیک | ○ | ● | ○ | ◐ | ◐ | ◐ | ◐ | ◐ | **P1 (PKI داخلی)** |
| تولید سند (نامه یا قرارداد) از دادهٔ پرونده | ◐ | ◐ | ○ | ● | ● | ● | ◐ | ● | **P0** |
| **کنترل دسترسی** | | | | | | | | | |
| سطح مجوز یا طرح قابل‌استفادهٔ مجدد | ● | ● | ◐ | ◐ | ● | ● | ● | ◐ | **P0** |
| وراثت با امکان شکستن در سطح آیتم | ○ | ● | ○ | ○ | ◐ | ◐ | ◐ | ? | **P0** |
| امنیت سطح ردیف | ● | ● | ◐ | ◐ | ● | ● | ● | ◐ | **P0** |
| امنیت سطح فیلد | ◐ | ● | ○ | ◐ | ● | ◐ | ● | ? | **P0** |
| دامنهٔ پویای سلسله‌مراتبی (Category یا عمق BU) | ○ | ● | ○ | ◐ | ◐ | ◐ | ◐ | ◐ | **P0** |
| Deny-wins | ○ | ● | ○ | ○ | ● | ● | ● | ? | **P0** |
| جانشین و تفویض | ○ | ● | ○ | ◐ | ● | ◐ | ● | ● | **P0** |
| Security trimming در جست‌وجو و AI | ● | ● | ◐ | ? | ◐ | ● | ● | ? | **P0** |
| ممیزی تغییرناپذیر | ◐ | ● | ● | ◐ | ● | ● | ● | ◐ | **P0 (زنجیره‌هش)** |
| SoD و maker-checker آماده | ◐ | ◐ | ○ | ◐ | ● | ◐ | ◐ | ? | **P0** |
| **هوش مصنوعی** | | | | | | | | | |
| دستیار و چت روی داده با ارجاع | ● | ● | ◐ | ● | ● | ● | ● | ○ | **P0** |
| عامل درون فرآیند | ● | ● | ● | ● | ● | ● | ● | ○ | **P1** |
| گزارش و نمودار با زبان طبیعی از DB | ◐ | ● | ○ | ◐ | ◐ | ◐ | ● | ○ | **P0/P1** |
| پیش‌بینی (ریسک تأخیر، مدت) | ○ | ◐ | ○ | ◐ | ● | ◐ | ● | ○ | **P1** |
| کاوش فرآیند | ○ | ● | ◐ | ● | ● | ● | ● | ○ | **P1** |
| AI کاملاً درون‌سازمانی و آفلاین | ○ | ○ | ◐ | ? | ◐ | ◐ | ◐ | ○ | **P0** |
| **گزارش و تحلیل** | | | | | | | | | |
| داشبورد و گزارش‌ساز | ● | ● | ● | ● | ● | ● | ● | ● | **P0** |
| KPI و پایش فعالیت کسب‌وکار (BAM) | ◐ | ◐ | ● | ● | ● | ● | ● | ◐ | **P1** |
| **یکپارچگی** | | | | | | | | | |
| REST API و webhook | ● | ● | ● | ● | ● | ● | ● | ◐ | **P0** |
| SOAP، ESB و پایگاه دادهٔ قدیمی | ○ | ◐ | ● | ● | ● | ● | ● | ● | **P0** |
| AD، LDAP و SSO | ● | ● | ● | ● | ● | ● | ● | ● | **P0 (Kerberos)** |
| سرور یا کلاینت MCP | ● | ● | ● | ? | ◐ | ● | ◐ | ○ | **P2** |
| **مدیریت و عملیات** | | | | | | | | | |
| نصب on-prem | ◐ (تا ۲۰۲۹) | ◐ (بدون AI) | ● (K8s) | ● | ● | ● (K8s) | ◐ | ● | **P0** |
| نصاب یک‌مرحله‌ای روی Windows Server | ◐ | ● | ○ | ○ | ◐ | ○ | ○ | ● | **P0** |
| انتقال Dev به Test به Prod با بسته | ◐ | ● | ● | ● | ● | ● | ● | ? | **P1** |
| **فارسی و محلی‌سازی** | | | | | | | | | |
| رابط فارسی و RTL | ○ | ◐ | ○ | ◐ | ◐ | ◐ | ◐ | ● | **P0** |
| تقویم جلالی بومی | ○ | ○ | ○ | ○ | ○ | ○ | ○ | ● | **P0** |
| کیفیت NLP و OCR فارسی | ◐ | ◐ | ◐ | ◐ | ◐ | ◐ | ◐ | ○ | **P0** |
| امکان خرید و پشتیبانی قانونی در ایران | ○ | ○ | ○ | ○ | ○ | ○ | ○ | ● | **●** |

---

## ۴. بهترین‌ها برای روال: فهرست اولویت‌دار و مشخص

> اولویت‌ها:
> - **P0** = برای نسخهٔ نخست فروش به بانک لازم است.
> - **P1** = نسخهٔ دوم یا وجه تمایز.
> - **P2** = بعدی یا اختیاری.
>
> داخل پرانتز، منبع الهام آمده است.

### ۴.۱ سازه‌های BPMN که ارزش پشتیبانی دارند

**P0**
1. **رویداد شروع:** none، **شروع با فرم** (form start) و **timer** برای فرآیند دوره‌ای. خروجی هر رویداد پایان در لاگ ثبت شود.
2. **رویداد پایان:** none، terminate و error.
3. **وظایف:** user task. service task (فراخوانی کانکتور). **business rule task** (DMN). script task: در یک sandbox با سقف زمان و حافظه، مثلاً با Jint که در پروژه هست. اجازهٔ دسترسی به شبکه نداشته باشد. send و receive task برای پیام بین فرآیندها.
4. **دروازه:** exclusive (با جریان پیش‌فرض الزامی) و parallel.
5. **زیرفرآیند embedded** و **call activity**. در call activity نسخهٔ فراخوانی‌شده با یکی از سه روش تعیین شود: latest، «نسخهٔ همان deployment» یا version tag (Camunda).
6. **Multi-instance موازی و ترتیبی** با `completionCondition`. این برای «کمیتهٔ اعتباری: تأیید ۲ از ۳ و موافقت رئیس»، «استعلام از همهٔ شعب» و «تأیید همهٔ معاونان» لازم است.
7. **رویداد مرزی timer:** **غیرقطع‌کننده** برای یادآوری و تشدید. قطع‌کننده برای انقضا.
8. **رویداد مرزی error** روی service task و زیرفرآیند، برای مسیر جبرانی انسانی.
9. **رویداد میانی timer** (انتظار تا تاریخ یا مدت). محاسبهٔ مدت با **تقویم کاری جلالی** انجام شود؛ مثلاً «۳ روز کاری».
10. **Lane** فقط به‌عنوان راهنمای تخصیص، نه مجوز. **Text annotation** و **Group** برای مستندسازی.
11. **Business key** (مثلاً شمارهٔ پرونده یا تسهیلات) و همبستگی پیام بر اساس آن.

**P1**
12. **Inclusive gateway** با معنای درست برای join: منتظر شاخه‌های فعال بماند. **Event-based gateway**، مثلاً «پاسخ مشتری یا انقضای ۷ روز».
13. **رویداد مرزی message و escalation.** رویداد میانی message و signal.
14. **Event sub-process**، مثلاً «لغو درخواست توسط مشتری در هر مرحله».
15. **Ad-hoc sub-process.** هم برای کار پرونده‌محور (مثل جمع‌آوری مدارک به هر ترتیب) و هم به‌عنوان **جعبه‌ابزار عامل AI** (Camunda 8.8).
16. **مهاجرت نمونهٔ در حال اجرا** بین نسخه‌ها، با نگاشت گره و پیش‌نمایش (Camunda). **اصلاح نمونه** (انتقال token) فقط برای مدیر، با ممیزی و تأیید دوم.
17. **Execution listener و task listener سراسری** برای قواعد حاکمیتی. مثال: «هیچ task تأییدی به آغازگر پرونده تخصیص نیابد» (Camunda 8.9).

**P2**
18. compensation و transaction sub-process، link event، conditional event و signal سراسری.
19. **سراغ این‌ها نروید:** CMMN کامل، complex gateway و choreography. هزینهٔ زیادی دارند و کاربرد کمی.

**مدل‌ساز**
- ویرایشگر کامل‌شده با lint زنده. قواعد lint: گره بن‌بست. exclusive gateway بدون جریان پیش‌فرض. user task بدون تخصیص. انتظار طولانی بدون timer. service task بدون مسیر خطا. نقض SoD، یعنی دو task تأیید با تخصیص یکسان.
- چیدمان خودکار.
- مقایسهٔ دو نسخه (diff بصری).
- شبیه‌سازی گام‌به‌گام با دادهٔ نمونه.
- ورود و خروج BPMN XML استاندارد.

**DMN**
- **P0:** جدول تصمیم با hit policyهای U، F، P، A، C (و C+، C<، C>، C#)، R و O. Multi-hit در ProcessMaker مثال خوبی است.
- **P0:** زیرمجموعهٔ FEEL یا زبان عبارت ساده و فارسی‌پسند. مثال: `مبلغ > 5_000_000_000 و نوع = "مسکن"`.
- **P1:** DRD (نمودار وابستگی تصمیم‌ها)، literal expression و آزمون جدول با موارد نمونه.

### ۴.۲ موتور اجرا و کارتابل (آداب ایرانی)

**P0**
1. **کارتابل شخصی** با پوشه‌های: جاری، پیگیری (کارهایی که من ارجاع داده‌ام)، ارسالی، پیش‌نویس، بایگانی و **کارتابل گروهی** (صف مشترک واحد).
2. **کنش‌های استاندارد روی task:** برداشتن و رها کردن (claim و unclaim). **ارجاع (forward)** به فرد یا واحد، همراه با **هامش** (یادداشت حاشیه‌ای که در تاریخچه می‌ماند). **رونوشت** (برای اطلاع، بدون اقدام). **برگشت به مرحلهٔ قبل یا آغازگر** با ذکر علت. **پاراف** (تأیید مقدماتی) و **امضا** (تأیید نهایی). درخواست اطلاعات تکمیلی؛ «منتظر پاسخ» که SLA را متوقف کند.
3. **قواعد تخصیص:** کاربر، گروه، نقش در واحد، «**مدیر مستقیم آغازگر**»، «رئیس واحد X» و «سمت Y در شعبهٔ پرونده». چرخشی (round-robin) و کم‌بارترین (least-loaded). مهارت‌محور (Pega). «مسئول task قبلی» و «آغازگر» (ProcessMaker).
4. **جانشین و تفویض:** دامنه: همه یا فرآیندهای خاص. بازهٔ زمانی. سقف مبلغ. ثبت «انجام‌شده توسط X به جانشینی Y» (PWA Delegate).
5. **SLA:** due date و follow-up date (Camunda). هدف، مهلت و «پس از مهلت» (Pega). **تقویم کاری:** ساعت کاری هر شعبه، تعطیلات رسمی، تعطیلات قمری (که هر سال جابه‌جا می‌شوند و باید از فهرست رسمی وارد شوند)، نیمه‌وقت پنجشنبه به‌صورت قابل‌تنظیم و ساعت ماه رمضان.
6. **شماره‌گذاری** پرونده و نامه با الگو، مثلاً `{واحد}/{۱۴۰۵}/{سریال}`، با شمارندهٔ تراکنشی و بدون شکاف (یا با ثبت شکاف).
7. **رسیدگی به خطا** (Operate): فهرست incidentها. retry با backoff. ویرایش متغیر و retry. لغو نمونه. همه با ممیزی.
8. **اجرای قابل‌اعتماد:** jobها روی PostgreSQL با `FOR UPDATE SKIP LOCKED`. الگوی outbox برای فراخوانی بیرونی. کلید idempotency. timer پایدار پس از ری‌استارت.

**P1**
9. **پیش‌انجام task توسط AI** (Bizagi AI Workers): پیش‌نویس تصمیم، خلاصه و ارجاع در کنار task. انسان تأیید یا اصلاح می‌کند و نتیجه برای یادگیری ثبت می‌شود.
10. **نوار مراحل** (Business Process Flow در Dataverse) بالای فرم پرونده: مرحلهٔ فعلی، مراحل گذشته و مراحل باقی‌مانده.
11. **تجربهٔ دوگانه:** «درخواست ساده» برای مشتری داخلی، معادل request type در JSM، با پرتال درخواست و پیگیری.

### ۴.۳ فرم‌ساز: انواع فیلد و قواعد

**انواع فیلد (P0)**
- **متن:** یک‌خطی (با الگو یا regex)، چندخطی، متن غنی (محدود و امن) و ایمیل.
- **عدد:** عدد صحیح و اعشاری با تعیین دقت.
- **ارز:** ریال یا تومان با جداکنندهٔ هزارگان. **نمایش مبلغ به حروف فارسی** زیر فیلد. تبدیل ارقام فارسی و عربی به لاتین در ورودی.
- **تاریخ جلالی:** تاریخ، ساعت، تاریخ‌ساعت و بازهٔ تاریخ. ذخیره به‌صورت UTC یا تاریخ ISO؛ نمایش جلالی؛ قید «فقط روز کاری».
- **انتخاب:** دکمهٔ رادیویی، کشویی، چندانتخابی، برچسب و checkbox یا boolean (با `requireTrue` برای «قبول دارم»).
- **منبع دادهٔ انتخاب:** فهرست ثابت. فهرست یا جدول روال. پرس‌وجوی نام‌دار. REST. **وابسته (cascading)**، مثل استان ← شهر ← شعبه.
- **انتخابگرهای سازمانی:** کاربر، گروه، **واحد سازمانی (درخت چارت)** و سمت.
- **ارجاع به رکورد** (lookup یا رابطه) با جست‌وجو.
- **فایل:** قید نوع و حجم. چندفایلی. پیش‌نمایش. اسکن آنتی‌ویروس محلی در صورت وجود. **دسته‌بندی سند**، مثل «کارت ملی» یا «فیش حقوقی».
- **امضای دستی** (signature pad) و **امضای دیجیتال** (P1).
- **فیلدهای ایرانی با اعتبارسنجی الگوریتمی:**
  - **کد ملی:** ۱۰ رقم. s = Σ (رقم i × (11−i)) برای i از ۱ تا ۹، و r = s mod 11. اگر r<2 رقم کنترل باید برابر r باشد، وگرنه برابر 11−r. رشته‌های تکراری مثل `1111111111` رد شوند.
  - **شناسهٔ ملی اشخاص حقوقی:** ۱۱ رقم. ضرایب ۲۹، ۲۷، ۲۳، ۱۹ و ۱۷ به‌صورت تکراری روی ۱۰ رقم اول، به‌اضافهٔ «رقم دهم + ۲» به هر رقم. mod 11 گرفته شود و ۱۰ معادل ۰ است [الگوریتم از دانش پیشین؛ با نمونه‌های واقعی آزموده شود].
  - **شبا:** `IR` + ۲۴ رقم. اعتبارسنجی ISO 13616 / mod 97. **سه رقم پس از رقم‌های کنترل کد بانک است** و از آن نام و نشان بانک نمایش داده شود.
  - **شمارهٔ کارت:** ۱۶ رقم با Luhn. **۶ رقم اول (BIN) بانک را مشخص می‌کند.**
  - **موبایل:** نرمال‌سازی `+98`، `0098` و `98` به `09xxxxxxxxx`.
  - **کد پستی:** ۱۰ رقم با الگوی قابل‌پیکربندی.
  - **شمارهٔ چک صیادی:** ۱۶ رقم [قالب: نامطمئن].
  - کد اقتصادی و شمارهٔ حساب، با الگوی قابل‌تعریف برای هر بانک.
- **ساختارها:** جدول یا شبکهٔ تکرارشونده با حداقل و حداکثر ردیف و **جمع ستون**. بخش و پنل تکرارشونده (paneldynamic). تب، **گام‌های wizard** و ستون‌بندی. ماتریس (Likert).
- **نمایشی:** متن یا Markdown، تصویر، جداکننده و **فیلد عبارتی یا محاسباتی** (فقط‌خواندنی).
- **پنهان** (hidden) برای متغیرهای فرآیند.

**P1:** امتیازدهی، رتبه‌بندی، انتخاب تصویر، نقشه یا مکان، QR و بارکد، و فیلد «جدول از پرس‌وجو» (جدول فقط‌خواندنی از دادهٔ پایگاه).

**قواعد و رفتار**
- **P0: زبان عبارت واحد** برای فرم، DMN و شرط‌های BPMN، با توابع فارسی‌دوست: `امروز()`، `روزکاری_بعد(تاریخ،n)`، `سن(تاریخ_تولد)`، `کاربر_جاری()`، `واحد_جاری()`. ورژن انگلیسی هر تابع هم وجود داشته باشد.
- **P0:** `visibleIf`، `requiredIf`، `readOnlyIf` و `enableIf`. مقدار پیش‌فرض محاسباتی، مثل کاربر جاری، واحد یا تاریخ امروز. اعتبارسنجی بین‌فیلدی. پیام خطای فارسی.
- **P0: اعتبارسنجی دوباره در سرور** با همان موتور عبارت. به هیچ قاعده‌ای فقط در مرورگر اعتماد نشود. فیلدهای «فقط‌خواندنی» و «پنهان» در سرور رد یا نادیده گرفته شوند تا تزریق مقدار ممکن نباشد.
- **P0: وضعیت فیلد به تفکیک گام فرآیند** (ProcessMaker، Bizagi): ماتریس «فیلد × task» با حالت‌های پنهان، فقط‌خواندنی، ویرایش‌پذیر و الزامی. یک فرم پایه برای کل پرونده، به‌جای فرم جدا برای هر task.
- **P0: نسخه‌گذاری فرم** گره‌خورده به نسخهٔ فرآیند. رکوردهای قدیمی با نسخهٔ خودشان نمایش داده شوند.
- **P0:** ذخیرهٔ خودکار پیش‌نویس. **چاپ و PDF** با فونت فارسی، سربرگ، شمارهٔ پرونده، QR صحت‌سنجی و تاریخ جلالی. حالت «نمایش متنی» برای مرور (SurveyJS).
- **P1:** **Linter فرم**: عبارت نامعتبر، فیلد بی‌استفاده، حلقهٔ وابستگی. **اعتبارسنجی ناهمگام از منبع داده**، مثل «تکراری بودن کد ملی در پرونده‌های باز». قرارداد دادهٔ فرآیند با JSON Schema (Vocabularies در ProcessMaker).
- **P1: امنیت فیلد و ماسک:** نمایش ۴ رقم آخر کارت یا شبا برای نقش‌های فاقد مجوز. **برچسب حساسیت فیلد** (PII یا محرمانه) که به AI هم اعمال شود؛ مثلاً فیلد محرمانه در prompt ارسال نشود.
- **P2:** فرم گفت‌وگویی (ProcessMaker، Typeform) و پر کردن فرم با گفت‌وگو (Jotform AI Agents).

### ۴.۴ داده، فهرست و سند

**P0**
- **فهرست‌های بدون کد** (SharePoint Lists، ProcessMaker Collections): ستون نوع‌دار، lookup و محاسباتی. نمای ذخیره‌شده: فیلتر، مرتب‌سازی، گروه‌بندی و جمع. ورود و خروج Excel. ویرایش دسته‌جمعی. تاریخچهٔ نسخهٔ هر رکورد. مجوز سطح آیتم.
- **سند:** نسخهٔ اصلی و فرعی. check-in و check-out. metadata. **پیش‌نویس با امنیت پیش‌نویس** (SharePoint). پیش‌نمایش بدون دانلود. **watermark پویا** شامل نام کاربر، زمان و IP روی نمایش و دانلود. ثبت دانلود و چاپ.

**P1**
- **content type** (طرح قابل‌استفادهٔ مجدد برای سند یا فهرست).
- برچسب نگهداری و «اعلام سابقه» (تغییرناپذیری).
- **نگهداری قانونی** (legal hold).
- **تولید سند از قالب Word** با دادهٔ پرونده (OpenXml)، مثل نامه و قرارداد، با شماره و تاریخ جلالی.
- طبقه‌بندی و استخراج سند (بخش ۴.۶).

**P2:** taxonomy مدیریت‌شده (Term Store).

### ۴.۵ کنترل دسترسی در سطح SharePoint و PWA

> طراحی فعلی روال (`iam.securables` با `acl_id` و وراثت، `permission_levels` با بیت‌ها، `role_assignments` با allow و deny، `scope_unit_id`، `include_descendants`، `condition`، `row_filter`، `valid_from` و `valid_to`، `delegations`، `access_requests` و `access_reviews`) هم‌اکنون با این الگو همسوست. موارد زیر کامل‌کننده‌اند.

**P0**
1. **درخت securable با وراثت و امکان شکستن** (SharePoint): سطوح: سامانه ← فضای کاری ← فرآیند، فرم یا کتابخانه ← پوشه ← رکورد، نمونه یا سند. دکمهٔ «بازگشت به وراثت». **هشدار و گزارش برای تعداد زیاد ACL یکتا.** حدود SharePoint نشان می‌دهد پراکندگی ACL هم مشکل کارایی است و هم مشکل امنیتی.
2. **سطح مجوز = بستهٔ بیت‌ها.** سطوح پیش‌فرض: مالک کامل. طراح (ساخت فرم و فرآیند). ویرایش. مشارکت. تأییدکننده. خواندن. **فقط‌مشاهده** (بدون دانلود یا چاپ). **دسترسی محدود خودکار** (Limited Access).
3. **مجموعهٔ بیت‌های مجوز پیشنهادی:** View، Open، **Discover** (دانستن وجود بدون دیدن محتوا؛ Pega)، Create، Edit own، Edit all، Delete own، Delete all. **Append** و **AppendTo** (Dataverse)، Assign، Share و **ManagePermissions**. Approve، **ViewVersions**، **ViewDrafts**، Export، Print و Download. **StartProcess**، **ViewInstances**، **ModifyInstance** و **ManageIncidents**. DesignForm، DesignProcess و Deploy. **UseAI**، **ViewAuditLog** و **ViewSensitiveFields**.
4. **مجوز سراسری در برابر مجوز شیء** (PWA). مثال‌های سراسری: «ورود»، «مدیریت کاربران»، «ساخت فضای کاری»، «مشاهدهٔ ممیزی» و «مدیریت مدل‌های AI».
5. **دامنه‌های پویا و نسبی (Category در PWA، عمق Dataverse)** به‌عنوان principal یا شرط: «خودم»، «آغازگر پرونده»، «مسئول فعلی یا قبلی task»، «مشارکت‌کنندهٔ پرونده». «واحد من»، «**واحد من و زیرواحدها**»، «**زیرمجموعهٔ مستقیم یا غیرمستقیم من در چارت**» (RBS)، «هم‌واحدِ مالک رکورد» و «کل سازمان». این‌ها **در زمان پرس‌وجو** ارزیابی شوند، نه به‌صورت فهرست ثابت.
6. **قاعدهٔ ترکیب:** **Deny بر Allow غلبه می‌کند** (PWA). Deny صریح در سطح پایین‌تر وراثت را هم می‌بُرد. اتحاد (union) مجوزها در گروه‌های تودرتو. حالت «تنظیم‌نشده» یعنی عدم اجازه. این قاعده‌ها در ابزار «چرا دسترسی دارد؟» نمایش داده شوند.
7. **امنیت سطح ردیف:** `row_filter` روی فیلدهای رکورد، مثل «شعبه = شعبهٔ کاربر» یا «مبلغ ≤ سقف اختیار کاربر». **دفاع در عمق با PostgreSQL Row-Level Security** روی جدول‌های حساس با `SET app.user_id`، تا خطای لایهٔ برنامه منجر به نشت نشود.
8. **امنیت سطح فیلد** (پروفایل امنیت فیلد Dataverse و PropertyRead/Encrypt در Pega): فیلدهای علامت‌خورده فقط برای پروفایل‌های مجاز خوانا هستند. برای بقیه ماسک یا پنهان می‌شوند. در جست‌وجو، خروجی Excel، API و **AI** هم اعمال شود.
9. **Security trimming سراسری:** فهرست‌ها، شمارنده‌ها، جست‌وجو، داشبورد، اعلان‌ها، پیش‌نمایش لینک و **RAG**. **عدد کل** هم نباید وجود رکوردهای نادیدنی را لو بدهد.
10. **ابزار «بررسی دسترسی و چرا»** (Check Permissions): برای یک کاربر و یک شیء، مجوز مؤثر و مسیر رسیدن به آن را نشان دهد؛ یعنی کدام انتساب، کدام گروه و کدام وراثت.
11. **جانشینی و تفویض** با دامنه، بازهٔ زمانی و سقف مبلغ. مجوزهای تفویض‌شده نباید از مجوز تفویض‌کننده بیشتر باشد. «اقدام به نیابت» در ممیزی ثبت شود.
12. **دسترسی موقت** (`valid_to`) و **درخواست دسترسی** با تأیید مالک.
13. **بازبینی دوره‌ای دسترسی** (access review) با تصمیم نگه‌داشتن یا حذف و حذف خودکار پس از مهلت.
14. **گزارش اشتراک بیش‌ازحد** (Data Access Governance در SharePoint): اشیای باز برای «همه». پوشه‌های با ACL یکتای زیاد. کاربران با مجوز مستقیم. **پیش‌شرط فعال‌سازی RAG روی هر فضای کاری.**
15. **«مخفی از کشف»** (Restricted Content Discovery): فضای کاری یا کتابخانه را از جست‌وجو و AI مستثنا کند، حتی برای کسانی که دسترسی دارند، تا زمانی که بازبینی شود.
16. **کنترل دوگانه برای تغییرات مدیریتی:** تغییر مجوز روی اشیای حساس، استقرار فرآیند و تغییر تنظیمات امنیتی با **تأیید مدیر دوم** نهایی شود (maker-checker برای ادمین).
17. **تفکیک نقش‌های مدیریتی:** مدیر سامانه (بدون دیدن داده). مدیر امنیت (تخصیص مجوز). **ممیز** (فقط‌خواندنی، شامل لاگ). مدیر فضای کاری. هیچ‌کس همهٔ این نقش‌ها را با هم نداشته باشد.
18. **همگام‌سازی AD:** کاربران، گروه‌ها، OUها به واحد سازمانی، و ویژگی `manager` به چارت. با حالت «فقط‌خواندنی از AD» یا «ادغام» (همگام‌سازی گروه AD در PWA).
19. **Security template:** قالب‌های آماده برای نقش‌های بانکی، مثل «کارمند شعبه»، «رئیس شعبه»، «کارشناس اعتبارات استان» و «ممیز داخلی»، که هنگام راه‌اندازی اعمال می‌شوند.
20. **کارایی:** کش مجوز مؤثر برای هر (کاربر، acl_id) با بی‌اعتبارسازی رویدادی. محاسبهٔ مجموعهٔ acl_idهای مجاز کاربر برای فیلتر SQL. closure table برای درخت واحدها.

**P1**
- **ABAC کامل:** شرط روی ویژگی‌های کاربر، محیط (ساعت کاری، IP یا شبکهٔ شعبه، نوع دستگاه) و شیء (حساسیت).
- **گروه پویا با قاعدهٔ عضویت** (Appian)، مثل «همهٔ رؤسای شعب استان فارس».
- **Domain separation** (ServiceNow) برای هلدینگ با چند شرکت یا بانک تابعه روی یک نصب.
- **عامل AI به‌عنوان principal** (monday.com، Jira) با مجوزهای خودش. عامل هرگز بیشتر از کاربری که آن را اجرا کرده دسترسی نداشته باشد (اشتراک دو مجوز).

### ۴.۶ هوش مصنوعی

#### الف) RAG با ارجاع و security trimming (P0)
1. **ورود سند:** استخراج متن: PdfPig برای PDF، OpenXml برای DOCX، ClosedXML برای XLSX. **OCR فارسی** برای اسکن‌ها با Tesseract `fas` یا مدل بینایی-زبانی محلی (P1). ذخیرهٔ شمارهٔ صفحه و مختصات.
2. **نرمال‌سازی فارسی:** `ي`←`ی` و `ك`←`ک`. حذف کشیده (ـ) و اعراب. یکسان‌سازی نیم‌فاصله (U+200C) و فاصله‌ها. تبدیل ارقام فارسی (U+06F0–U+06F9) و عربی (U+0660–U+0669) به لاتین برای نمایه. متن اصلی برای نمایش دست‌نخورده می‌ماند.
3. **قطعه‌بندی ساختاری:** بر اساس عنوان‌ها و ساختار حقوقی فارسی (**ماده، تبصره، بند**) برای بخشنامه‌ها و دستورالعمل‌ها. نگه‌داشتن «مسیر بخش» (فصل > ماده > تبصره).
4. **متادیتای قطعه:** `securable_id` و **`acl_id`**. فهرست principalها کپی نشود تا تغییر مجوز فوراً اعمال شود. حساسیت، نسخهٔ سند، صفحه و **تاریخ اجرا و تاریخ لغو**. رابطهٔ «جایگزین‌شده با» برای بخشنامه‌ها.
5. **بازیابی ترکیبی:** برداری با pgvector و HNSW. از **iterative index scan** در pgvector ≥ 0.8 استفاده شود تا فیلتر ACL باعث افت recall نشود. متنی: tsvector با پیکربندی `simple` روی متن نرمال‌شده و/یا `pg_trgm`. ترکیب با RRF. سپس **reranker** محلی، مثلاً bge-reranker-v2-m3 روی endpoint `/rerank` در llama.cpp.
6. **Trimming پیش از بازیابی:** فیلتر `acl_id = ANY(:allowed)` و حساسیت در **خود پرس‌وجو**. برای `row_filter`های پیچیده، over-fetch و فیلتر پسینی. **هرگز اول بازیابی و بعد فیلتر** با k کوچک انجام نشود.
7. **پاسخ با ارجاع:** منابع شماره‌دار در prompt قرار گیرد و مدل ملزم به ارجاع `[n]` باشد. **راستی‌آزمایی پسینی:** هر ارجاع باید به قطعه‌ای در مجموعهٔ مجاز اشاره کند. نمایش تکهٔ مستند و لینک به صفحه. **«پاسخی در اسناد یافت نشد»** وقتی امتیاز کم است. هشدار «این بخشنامه با … جایگزین شده است».
8. **نشت از طریق وجود:** وجود سند غیرمجاز فقط وقتی اعلام شود که کاربر مجوز **Discover** دارد. در این حالت پیام «سندی مرتبط هست که به آن دسترسی ندارید؛ درخواست دسترسی بدهید» نمایش داده شود.
9. **ایمنی:** متن بازیابی‌شده «داده» است، نه دستور. دستورهای درون سند در prompt خنثی‌سازی یا علامت‌گذاری شوند. در حالت پاسخ RAG، ابزار (tool) فعال نباشد. فیلدهای حساس طبق برچسب ماسک شوند.
10. **کش پاسخ** با کلید (پرسش نرمال‌شده، هش مجموعهٔ ACL کاربر، نسخهٔ مخزن).
11. **ممیزی AI:** پرسش، شناسهٔ قطعه‌های بازیابی‌شده، مدل و نسخه، پاسخ و بازخورد کاربر ثبت شود.

#### ب) گزارش‌ساز و نمودارساز هوشمند از دادهٔ واقعی (P0 پایه، P1 پیشرفته)
1. **لایهٔ معنایی** به‌جای جدول خام: «dataset»های نام‌دار (view) روی رکوردها، نمونه‌ها و taskها. نام و توضیح فارسی، مترادف‌ها و واحد اندازه‌گیری. **بُعد زمان جلالی:** سال، ماه، فصل و هفته. سنجه‌ها: تعداد، جمع، میانگین مدت و درصد در SLA. joinهای ازپیش‌تعریف.
2. **LLM به‌جای SQL یک «مشخصهٔ پرس‌وجو» JSON تولید کند:** اجزا: dataset، measures، dimensions، filters، بازهٔ زمانی، مرتب‌سازی، limit و نوع نمودار. با **خروجی مقید به JSON Schema** (grammar یا `response_format` در llama.cpp). روال آن را به SQL پارامتری **همراه با شرط‌های مجوز ردیف** ترجمه می‌کند. این روش با مدل‌های کوچک محلی هم قابل‌اعتماد است.
3. **حالت SQL برای کاربر حرفه‌ای:** پارس AST. فقط SELECT روی viewهای مجاز. نقش پایگاه دادهٔ فقط‌خواندنی. `statement_timeout`. سقف ردیف. بررسی هزینه با EXPLAIN. اجرا روی replica در صورت وجود.
4. **خروجی:** جدول به‌اضافهٔ پیشنهاد نمودار (میله‌ای، خطی، دایره‌ای، KPI، heatmap تقویمی جلالی). **خلاصهٔ متنی که اعدادش از نتیجهٔ واقعی درج می‌شوند، نه از مدل.** نمایش پرس‌وجوی تولیدشده برای شفافیت. drill-down. ذخیره در داشبورد. زمان‌بندی ارسال. **هشدار آستانه**. خروجی Excel فارسی.
5. **مجموعهٔ ارزیابی فارسی:** پرسش‌های واقعی بانکی با پاسخ مرجع، برای سنجش هر نسخهٔ مدل.

#### ج) پیش‌بینی (P1)
- مدل‌های **کلاسیک ML**، نه LLM، روی دادهٔ موتور: **ریسک نقض SLA** برای هر task باز. زمان باقی‌ماندهٔ پرونده. فعالیت محتمل بعدی. **پیش‌بینی بار کاری** هر واحد (سری زمانی). ناهنجاری حجم.
- در .NET با ML.NET (مثلاً LightGBM). آموزش شبانه.
- **نمایش عوامل مؤثر** (اهمیت ویژگی).
- نشان «ریسک تأخیر: بالا» در کارتابل.

#### د) کاوش فرآیند (P1)
- لاگ رویداد خودکار از موتور: پرونده، فعالیت، شروع و پایان، انجام‌دهنده، واحد، شعبه و ویژگی‌ها.
- تحلیل‌ها: DFG با فراوانی و مدت. variantها. گلوگاه. **دوباره‌کاری و برگشت‌ها** (رایج در کارتابل ایرانی). شبکهٔ دست‌به‌دست شدن کار. **انطباق با مدل BPMN** (token replay). مقایسهٔ دوره‌ها و شعب. KPI با هدف.
- **خروجی XES و OCEL** برای ابزارهای بیرونی.
- P2: شیءمحور و شبیه‌سازی «اگر-آنگاه».

#### هـ) وظایف عامل‌محور (P1)
1. **سه نوع عنصر AI در BPMN:** **وظیفهٔ LLM تک‌مرحله‌ای:** قالب prompt و Schema خروجی که به متغیرها نگاشت می‌شود. برای طبقه‌بندی، استخراج و خلاصه. **وظیفهٔ عامل** با حلقهٔ ابزار روی **فهرست ابزار مجاز**. الگوی ad-hoc sub-process در Camunda. **پیش‌انجام task انسانی** (Bizagi): پیش‌نویس تصمیم با دلیل و ارجاع.
2. **سطوح خودمختاری** (Flowable 2026.1): فقط پیشنهاد. اقدام با تأیید. اقدام خودکار در حدود تعیین‌شده (مثلاً مبلغ زیر سقف).
3. **کنترل‌ها:** سقف گام، توکن و زمان. **نقطهٔ توقف انسانی.** **مکث، اصلاح و ادامه** (ServiceNow Australia). **رد کامل تصمیم:** چه ورودی‌ها و پاسخ‌های ابزار گام بعد را شکل داد (Camunda 8.10). **مسیر جایگزین بدون AI** وقتی مدل در دسترس نیست.
4. **هویت عامل** principal مستقل در IAM است و هر فراخوانی ابزار با **بررسی مجوز** انجام می‌شود (بخش ۴.۵).

#### و) تولید فرم و فرآیند با AI (P1)
- **ورودی:** متن آزاد یا **سند دستورالعمل Word**. ابتدا «خلاصهٔ نیازمندی» نمایش داده و تأیید شود (Plan mode در Zoho). سپس پیش‌نویس تولید شود: BPMN XML که با schema و lint اعتبارسنجی و خودکار چیده شده است. فرم JSON برای هر user task. DMN از جدول‌های سند.
- **تولید فرم از تصویر فرم کاغذی** (الهام از SurveyJS AI Form Response Extractor). **پیشنهاد اعتبارسنج از نام فیلد**؛ مثلاً «کد ملی» ← اعتبارسنج کد ملی.
- **«تحلیل فرآیند»** (Kissflow Analyze): بن‌بست، تخصیص ناقص، نقض SoD و نبود timer.
- **هرگز استقرار خودکار نشود:** خروجی AI پیش‌نویس است و استقرار با maker-checker انجام می‌شود.

#### ز) IDP و پردازش نامه (P1)
- استخراج فیلد از اسکن (کارت ملی، فیش، نامهٔ وارده) با **درجهٔ اطمینان**.
- **ایستگاه اعتبارسنجی** کنار تصویر (Tungsten).
- طبقه‌بندی نامهٔ وارده و پیشنهاد فرآیند یا ارجاع.
- P2: تشخیص مهر و امضا.

#### ح) حاکمیت AI (P0)
- AI قابل خاموش کردن در سطح سامانه، فضای کاری و قابلیت، **و به‌صورت پیش‌فرض خاموش** (Appian).
- مجوز `UseAI`.
- رجیستری مدل‌ها با نسخهٔ ثابت و **مجموعهٔ ارزیابی فارسی** پیش از تعویض مدل.
- لاگ ممیزی هر فراخوانی.
- ثبت مصرف بر حسب کاربر، واحد و قابلیت (جدول `ai.usage` موجود).

### ۴.۷ صف و مدیریت منابع برای مدل‌های محلی روی سخت‌افزار محدود

**P0**
1. **سیاههٔ مدل‌ها:** مدل کوچک (۳ تا ۴ میلیارد پارامتر) برای طبقه‌بندی، استخراج و مسیریابی. مدل متوسط (۷ تا ۱۴ میلیارد) برای چت و RAG. **مدل embedding** و **reranker** جداگانه. تعیین quantization (مثلاً Q4_K_M) و context بر اساس سخت‌افزار.
2. **llama-server:** `--parallel N` (slotها). context کل بین slotها تقسیم می‌شود. continuous batching. `--metrics`، `/health` و `/slots`. **حالت router** با `--models-max` برای سقف مدل‌های بارگذاری‌شده، بارگذاری و تخلیهٔ پویا و `POST /models/unload-all`. **اتصال فقط به 127.0.0.1** با کلید API.
3. **کلاس‌های کار و اولویت:** **تعاملی:** پاسخ چت یا RAG، کمک فرم، خلاصهٔ task هنگام باز کردن آن. هدف تأخیر برای نخستین توکن تعیین شود. **نزدیک‌به‌بلادرنگ:** پیش‌انجام task، طبقه‌بندی نامهٔ وارده. **دسته‌ای:** embedding و نمایه، پیش‌بینی شبانه، گزارش کاوش، طبقه‌بندی انبوه.
4. **کنترل ورود:** تعداد کار همزمان برابر slotهای آزاد. **دست‌کم یک slot همیشه برای تعاملی رزرو باشد.** کار دسته‌ای فقط slot آزاد بگیرد و هنگام فشار تعاملی **متوقف** شود. **پنجرهٔ شبانه** برای کار سنگین.
5. **سهم منصفانه:** سطل توکن برای هر کاربر و واحد. صف وزن‌دار منصفانه. سهمیهٔ قابل‌تنظیم. **نمایش جایگاه در صف و زمان تقریبی** به کاربر. **لغو خودکار** وقتی کاربر صفحه را ترک کند.
6. **بودجهٔ توکن:** تخمین با `/tokenize`. `max_tokens` به تفکیک نوع کار. کوتاه‌سازی هوشمند context. **prompt با پیشوند پایدار** (اول دستور سامانه، بعد اسناد) برای بهره‌گیری از کش KV یا prompt.
7. **پایداری:** jobها روی `core.jobs` با `SKIP LOCKED`، برای هر lane. timeout، retry با backoff و circuit breaker. راه‌اندازی مجدد خودکار سرویس Windows. **حالت تنزل‌یافته:** وقتی AI شلوغ است، رابط مسیر بدون AI را پیشنهاد دهد.
8. **کش:** embedding بر اساس هش قطعه. پاسخ پرسش‌های تکراری. خلاصهٔ task بر اساس نسخهٔ پرونده.
9. **پایش:** توکن بر ثانیه، انتظار در صف و اشغال slot. مصرف به تفکیک قابلیت. داشبورد ظرفیت.
10. **برنامه‌ریز ظرفیت در نصاب:** تشخیص GPU و VRAM، RAM و AVX2/AVX-512. پیشنهاد مدل، quantization، context و `--parallel`. امکان CPU-only با مدل کوچک.

### ۴.۸ الزامات بانکی

**P0**
1. **Maker-checker (اصل چهار چشم)** به‌صورت ویژگی آماده: «آغازگر یا تهیه‌کننده نمی‌تواند تأییدکننده باشد». روی **داده** (تراکنش و پرونده) و روی **پیکربندی** (فرآیند، مجوز، فرم و prompt) هر دو اعمال شود.
2. **تفکیک وظایف (SoD):** **ایستا:** نقش‌های ناسازگار، مثل «ثبت پرداخت» و «تأیید پرداخت»، به یک نفر داده نشود و هشدار هنگام تخصیص. **پویا:** یک نفر در یک پرونده دو task ناسازگار انجام ندهد؛ ویژگی `excludePerformersOf` روی user task. «تأییدکننده باید در چارت بالاتر از آغازگر باشد».
3. **ماتریس سقف اختیارات** (DMN): ورودی‌ها مبلغ، نوع محصول، درجهٔ شعبه و ریسک مشتری؛ خروجی سطح یا کمیتهٔ تأییدکننده. برای **کمیته**، multi-instance با حد نصاب، رأی رئیس و تولید **صورتجلسه**.
4. **ممیزی ضدجعل:** لاگ append-only با **زنجیرهٔ هش** (هر رکورد هش رکورد قبلی را دارد). checkpoint امضاشدهٔ دوره‌ای. **ثبت خواندن** برای اشیای حساس (چه کسی دید). ثبت دانلود و چاپ. ارسال به SIEM (syslog/CEF). نگهداری بر اساس سیاست.
5. **محرمانگی:** برچسب حساسیت. ماسک فیلد. رمزگذاری ستون‌های PII. تصمیم بین pgcrypto و رمزگذاری سمت برنامه گرفته شود؛ ماژول `Crypto.cs` در پروژه موجود است. رمزگذاری دیسک (BitLocker). رمزگذاری پشتیبان.
6. **احراز هویت:** Kerberos/Negotiate با AD (بستهٔ Negotiate در پروژه موجود است). MFA محلی (TOTP). سیاست نشست: timeout و محدودیت ورود همزمان. **محدودیت IP یا شبکهٔ شعبه و ساعت کاری.** حساب **break-glass** با هشدار.
7. **تقویم جلالی** در همه‌جا: نمایش، ورود، فیلتر و گزارش. تعطیلات رسمی و قمری قابل‌ورود از فهرست سالانه (جدول `core.holidays` موجود).
8. **اعتبارسنج‌های ایرانی** (بخش ۴.۳) و **مبلغ به حروف**.
9. **شماره‌گذاری رسمی** با سال شمسی. چاپ با سربرگ و **QR صحت‌سنجی**.
10. **آمادگی ارزیابی امنیتی:** مستندات معماری امنیتی، سخت‌سازی، لاگ و مدیریت وصله برای ارزیابی‌های رایج در بانک‌ها، مثل الزامات بانک مرکزی و گواهی‌های ارزیابی امنیتی محصول [نوع و نام دقیق الزام: در این جست‌وجو تأیید نشد؛ نامطمئن].
11. **تداوم کسب‌وکار:** پشتیبان زمان‌بندی‌شده (pg_dump و آرشیو WAL). آزمون بازیابی. تعریف RPO و RTO. P1: replica انتظاری (streaming replication) و نود دوم برنامه.

**P1:** رأی‌گیری کمیته با ثبت رأی هر عضو، امضای دیجیتال با گواهی زیرساخت کلید عمومی داخلی، و یکپارچگی با سامانه‌های استعلام (ثبت احوال، شاهکار و غیره) **از طریق ESB بانک**.

### ۴.۹ نصب، عملیات و چرخهٔ عمر

**P0**
1. **نصاب آفلاین واحد** (EXE یا MSI) شامل: .NET self-contained. PostgreSQL (با pgvector). باینری‌های llama.cpp: CPU، CUDA و Vulkan. مدل‌ها در **بستهٔ جداگانهٔ اختیاری**. ثبت سرویس‌های Windows. گواهی HTTPS از CA داخلی. پیکربندی AD. صفحهٔ سلامت.
2. **به‌روزرسانی با بستهٔ امضاشدهٔ آفلاین:** migration پایگاه داده. پشتیبان خودکار پیش از ارتقا. برگشت‌پذیری.
3. **فعال‌سازی مجوز آفلاین.**
4. **Operate داخلی:** فهرست نمونه‌ها و incidentها، retry، لغو و مهاجرت.

**P1**
5. **محیط‌ها:** انتقال Dev به Test به Prod با **بستهٔ امضاشده**. **diff** و **تأیید دوم**. مشابه Solutions در Power Platform، packageها در Appian و Deployment Manager در Pega.
6. **آزمون فرآیند:** ضبط، assert و اجرای مجدد (Camunda 8.10 Test Studio).
7. **پیکربندی به‌صورت کد** برای نقش‌ها، مجوزها و قالب‌ها (Camunda Identity as Code).

### ۴.۱۰ یکپارچگی

- **P0:** کانکتور **REST** (با ورود OpenAPI) و **SOAP** (با ورود WSDL؛ ESBهای بانکی). کانکتور **پایگاه داده**: SQL Server و Oracle، با پرس‌وجوی نام‌دار و فقط‌خواندنی به‌صورت پیش‌فرض. ایمیل (Exchange داخلی با SMTP و IMAP؛ MailKit در پروژه هست). درگاه پیامک داخلی. **خزانهٔ اسرار** با تفکیک «استفاده» از «نمایش» (READ در برابر REVEAL در Camunda). webhook خروجی.
- **P1:** پوشهٔ ورودی فایل، صف پیام (RabbitMQ یا Kafka) و API کامل با توکن محدوددار.
- **P2:** **سرور MCP** برای عامل‌های داخلی، مثل Form.io و Flowable 2026.1 که کارهای قابل‌مشاهدهٔ کاربر را در اختیار دستیار می‌گذارند. **کلاینت MCP** برای عامل‌های روال.

### ۴.۱۱ درس‌هایی از ضعف رقبا (کارهایی که نباید کرد)

1. **انفجار scheme و پیکربندی** (Jira): پیش‌فرض‌های معقول، قالب و ابزار «اثر تغییر» ارائه شود.
2. **پراکندگی ACL یکتا** (SharePoint): سقف نرم، گزارش و پیشنهاد ساده‌سازی.
3. **AI روی مجوزهای کثیف** (درس Copilot): پیش از RAG، بازبینی و گزارش اشتراک بیش‌ازحد الزامی باشد.
4. **قالب‌های قفل‌شدهٔ فرم** (بازنشستگی InfoPath و workflowهای SharePoint 2013): طرح فرم و فرآیند باید **قابل حمل** باشد (JSON و BPMN استاندارد) و خروجی‌گیری کامل داشته باشد.
5. **AI فقط ابری یا وابسته به مجوز هر کاربر** (Copilot، Rovo): در روال، مصرف بر اساس منابع سنجیده شود، نه تعداد صندلی.
6. **وابستگی به K8s، Elasticsearch و تیم عملیات** (Camunda، Appian self-managed): روال باید روی **یک سرور Windows** هم کامل کار کند.
7. **زبان اسکریپت اختصاصی** (Deluge، SAIL، Power Fx): زبان عبارت روال کوچک، مستند و فارسی‌پسند باشد و اسکریپت کامل فقط در sandbox اجرا شود.
8. **رابط مدیریتی شلوغ:** تنظیمات پیشرفته پشت «حالت پیشرفته» قرار گیرد.

### ۴.۱۲ تله‌های مجوز (License) اجزای پیشنهادی

- **bpmn-js، dmn-js و form-js** (bpmn.io): مجوز سهل‌گیر است ولی **حذف یا تغییر watermark پروژهٔ bpmn.io در نمودار رندرشده مجاز نیست**. یا آن را بپذیرید یا ویرایشگر خودتان را بسازید.
- **PM4Py:** مجوز GPL؛ برای محصول تجاری بسته مناسب نیست. الگوریتم‌های کاوش (DFG، inductive miner، token replay) را خودتان پیاده کنید.
- **ParadeDB pg_search** (BM25): مجوز AGPL؛ با احتیاط. tsvector و pg_trgm مجوز PostgreSQL دارند.
- **Camunda 8:** برای تولید self-managed مجوز تجاری لازم است. **Camunda 7 CE** دیگر پشتیبانی ندارد.
- **SurveyJS Creator** تجاری است؛ Form Library مجوز MIT دارد. Form.io Enterprise تجاری است.
- **مدل‌ها:** بعضی مجوز غیرتجاری دارند، مثل خانوادهٔ Aya از Cohere (CC-BY-NC). بعضی شرایط «استفادهٔ مجاز» و بندهای صادرات دارند، مثل Llama و Gemma. **مدل‌های Apache-2.0 یا MIT را ترجیح دهید**؛ مثلاً بیشتر مدل‌های Qwen3، و BGE-M3 و Qwen3-Embedding برای embedding. پیش از انتخاب، مجوز هر نسخه جداگانه بررسی شود [نامطمئن برای همهٔ نسخه‌ها].
- **اجزای موجود پروژه:** PdfPig، ClosedXML، OpenXml، Jint و MailKit مجوز سهل‌گیر دارند؛ این مورد بازبینی حقوقی شود.

### ۴.۱۳ جمع‌بندی اولویت‌ها در یک نگاه

| اولویت | بسته |
|---|---|
| **P0** | BPMN پایه همراه با multi-instance و رویداد مرزی timer و error. DMN. کارتابل ایرانی (ارجاع، هامش، رونوشت، برگشت، پاراف، جانشین). فرم با فیلدهای ایرانی، قواعد، اعتبارسنجی سرور و وضعیت فیلد برای هر گام. فهرست‌ها. کنترل دسترسی کامل (وراثت، deny، دامنهٔ چارتی، ردیف، فیلد، trimming، «چرا»، کنترل دوگانه). RAG با ارجاع و trimming. گزارش‌ساز زبان طبیعی پایه. صف LLM. ممیزی زنجیره‌هش. SoD و maker-checker. نصاب آفلاین. |
| **P1** | inclusive و event-based gateway، event و ad-hoc sub-process، مهاجرت نمونه. عامل در فرآیند با سطوح خودمختاری. پیش‌انجام task. تولید فرم و فرآیند با AI. IDP و OCR. پیش‌بینی. کاوش فرآیند. کتابخانهٔ سند پیشرفته. محیط‌ها و آزمون. ABAC و گروه پویا. |
| **P2** | compensation و transaction. کاوش شیءمحور و شبیه‌سازی. MCP. فرم گفت‌وگویی. domain separation. |

---

## ۵. منابع

> فقط URLهایی آمده که در این پژوهش واقعاً جست‌وجو یا خوانده شدند. برخی صفحات فارسی خوانده نشدند (۵۰۳ یا غیرقابل دسترس) و فقط از خلاصهٔ نتیجهٔ جست‌وجو استفاده شد.

**Atlassian**
- https://www.atlassian.com/software/jira/release
- https://www.atlassian.com/blog/development/jira-summer-release
- https://www.atlassian.com/blog/announcements/atlassian-ascend
- https://www.atlassian.com/licensing/data-center-end-of-life
- https://www.atlassian.com/licensing/rovo
- https://support.atlassian.com/rovo/docs/rovo-usage-limits/
- https://community.atlassian.com/forums/Jira-articles/It-s-here-Work-is-the-new-collective-term-for-all-items-you/ba-p/2954892
- https://community.atlassian.com/forums/Jira-articles/Evolving-Jira-terminology-Projects-will-soon-be-Spaces/ba-p/3034977
- https://community.atlassian.com/forums/discussion/3233380/team-26-service-collection-announcements-roundup

**Microsoft**
- https://learn.microsoft.com/en-us/sharepoint/understanding-permission-levels
- https://techcommunity.microsoft.com/blog/spblog/sharepoint-showcase-announcements-at-microsoft-ignite-2025/4470378
- https://techcommunity.microsoft.com/blog/spblog/introducing-knowledge-agent-in-sharepoint/4454154
- https://mc.merill.net/message/MC1311968
- https://mc.merill.net/message/MC1315219
- https://vladtalkstech.com/microsoft-365/sharepoint/sharepoint-premium-is-dead-heres-what-microsoft-just-renamed-again/
- https://learn.microsoft.com/en-us/answers/questions/5871541/about-microsoft-sharepoint-2019-on-premise-support
- https://www.directionsonmicrosoft.com/roadmap/ref/sharepoint-server
- https://learn.microsoft.com/en-us/power-platform/release-plan/2026wave1/
- https://learn.microsoft.com/en-my/power-platform/release-plan/2026wave1/power-automate/
- https://www.microsoft.com/en-us/power-platform/blog/power-apps/whats-new-in-power-platform-march-2026-feature-update/
- https://techcommunity.microsoft.com/t5/microsoft-forms-blog/introducing-new-agentic-features-for-copilot-in-forms-create/ba-p/4406237
- https://mc.merill.net/message/MC1478955
- https://learn.microsoft.com/en-us/answers/questions/5569996/project-web-app-pwa-msp-discontinue
- https://learn.microsoft.com/en-us/project/manage-project-web-app-permissions-project-server-permission-mode
- https://learn.microsoft.com/en-us/project/manage-categories-in-project-server
- https://learn.microsoft.com/en-us/project/default-categories-in-project-server-2013
- https://learn.microsoft.com/en-us/project/plan-user-access-in-project-server

**Google**
- https://workspaceupdates.googleblog.com/2025/08/gemini-google-forms-suggest-questions.html
- https://workspaceupdates.googleblog.com/2025/06/summarize-responses-with-gemini-google-forms.html

**Camunda**
- https://camunda.com/blog/2025/10/enterprise-grade-agentic-automation-is-here/
- https://docs.camunda.io/docs/8.8/components/agentic-orchestration/ai-agents
- https://docs.camunda.io/docs/8.8/components/connectors/out-of-the-box-connectors/agentic-ai-aiagent/
- https://docs.camunda.io/docs/reference/announcements-release-notes/890/whats-new-in-89/
- https://docs.camunda.io/docs/next/reference/announcements-release-notes/8100/whats-new-in-810/
- https://camunda.com/blog/2025/02/camunda-7-enterprise-end-of-life-extension/
- https://docs.camunda.io/docs/components/concepts/access-control/authorizations/
- https://docs.camunda.io/docs/components/modeler/forms/form-element-library/forms-element-library/

**ProcessMaker، Flowable، Bonita، Apache KIE**
- https://www.processmaker.com/blog/processmaker-unveils-spring-2025-release-of-automation-platform
- https://www.processmaker.com/releases/winter-2025
- https://www.processmaker.com/processmaker-decisions-merger-press-release
- https://documentation.flowable.com/latest/admin/release-notes/2026.1.0-release
- https://www.flowable.com/blog/releases/flowable-2025-2-governed-agentic-automation
- https://www.newsfilecorp.com/release/259603
- https://community.bonitasoft.com/t/bonita-2025-2-release-local-ai-native-oauth2-and-seamless-ui-design/27113
- https://www.bonitasoft.com/webinars/webinar-release-bonita-2026-1---whats-new
- https://kie.apache.org/blog/kie_10_2_0_release
- https://whimsy.apache.org/board/minutes/KIE.html

**Pega، Appian، ServiceNow، IBM**
- https://www.businesswire.com/news/home/20250924975521/en/Pega-Launches-Industrys-First-Agentic-Enterprise-Transformation-Platform
- https://www.techzine.eu/blogs/devops/131912/pegasystems-gives-infinity-and-blueprint-agentic-wings
- https://forums.pega.com/t/can-pega-knowledge-buddy-be-implemented-for-an-on-prem-application-without-any-data-going-out-of-the-bank-system/9246
- https://appian.com/about/explore/press-releases/2025/appian-launches-new-ai-capabilities-to-automate-complex-work
- https://appian.com/blog/2026/q1-release-highlights
- https://docs.appian.com/suite/help/26.10/appian-ai-aok.html
- https://docs.appian.com/suite/help/26.10/disable-ai-features.html
- https://www.servicenow.com/community/product-launch-blogs/australia-the-release-where-ai-delivers-for-developers/ba-p/3536992
- https://www.servicenow.com/community/product-launch-blogs/self-hosted-offering-deploy-the-full-servicenow-ai-platform-on/ba-p/3524144
- https://www.servicenow.com/docs/r/zurich/intelligent-experiences/enable-ai-experiences/platform-now-assist-landing.html
- https://www.ibm.com/docs/en/SS8JB4_25.x/com.ibm.wbpm.workflow.main.doc/topics/cbpm_whatsnew-25.0.1.0.html
- https://community.ibm.com/community/user/blogs/shipra-shaw/2025/12/11/cloud-pak-for-business-automation-2501

**Bizagi، Tungsten، Nintex، Kissflow، Zoho، monday.com**
- https://releasenotes.bizagi.com/en/release-notes/releases/fall-2025
- https://releasenotes.bizagi.com/en/release-notes/releases/spring-2026
- https://www.bizagi.com/resources/newsroom/bizagi-launches-new-ai-workers-in-spring-2025-platform-release
- https://www.businesswire.com/news/home/20250916687520/en/Tungsten-Automation-Platform-Purposeful-AI-for-Smarter-Automation
- https://www.tungstenautomation.com/learn/blog/totalagility-2026-1-advancing-idp-to-drive-true-ai-roi
- https://www.nintex.com/blog/new-at-nintex-q2-2026-agentic-orchestration-built-in-ai-and-a-more-unified-platform/
- https://itbrief.com.au/story/nintex-adds-on-premises-ai-to-k2-for-regulated-firms
- https://kissflow.com/platform/ai/
- https://community.kissflow.com/t/q6ypgaa/kissflow-roadmap-2026
- https://help.zoho.com/portal/en/kb/creator/developer-guide/operations/zia/articles/ai-capabilities-in-creator-powered-by-zia
- https://ir.monday.com/news-and-events/news-releases/news-details/2026/monday-com-Goes-All-In-on-AI-From-Work-Management-Platform-to-AI-Work-Platform/
- https://itbrief.com.au/story/monday-com-gives-ai-agents-full-user-status-on-platform

**فرم‌سازها**
- https://form.io/features/self-hosted-forms-for-enterprise
- https://form.io/ai
- https://www.componentsource.com/product/surveyjs-survey-creator/releases
- https://www.jotform.com/ai/workflow-generator/
- https://typeform.com/blog/typeform-launches-ai-engagement-platform
- https://aom.formstack.com/features/the-ultimate-ai-powered-solution-for-form-building

**کاوش فرآیند**
- https://www.celonis.com/news/press/celonis-unveils-platform-innovations-to-power-the-ai-driven-composable-enterprise
- https://www.celonis.com/news/press/celonis-launches-the-context-model-to-eliminate-enterprise-ais-operational-blind-spots-agrees-to-acquire-ai-decision-intelligence-leader-ikigai-labs
- https://www.celonis.com/news/press/companies-realize-billions-in-value-by-reinventing-business-operations-with-celonis

**llama.cpp**
- https://deepwiki.com/ggml-org/llama.cpp/6.3-router-mode-and-model-management
- https://glukhov.org/llm-hosting/llama-cpp/llama-server-router-mode/

**بازار ایران**
- https://ican.ir/articles/best-bpms-software/ (خوانده شد)
- https://ican.ir/products/standard-bpms/
- https://www.systemgroup.net/knowledge-network/best-bpms-software/
- https://www.faragostar.net/automation/bpms/ (۵۰۳؛ از خلاصهٔ جست‌وجو)
- https://www.faragostar.net/bpms/download-free-software/
- https://pegaheaftab.com/best-bpms-software/
- https://www.zoomit.ir/pr/409245-pegaheaftab
- https://www.zoomit.ir/video/147248-bpm-tools-rahkaran/
- https://graphbpms.com/
- https://www.netrise.net/bpms_products/bank (۵۰۳؛ از خلاصهٔ جست‌وجو)
- https://www.varjavandco.com/%D9%86%D8%B1%D9%85-%D8%A7%D9%81%D8%B2%D8%A7%D8%B1-bpms/
- https://virgool.io/@chargoon/%D9%85%D8%AF%DB%8C%D8%B1%DB%8C%D8%AA-%D9%81%D8%B1%D8%A7%DB%8C%D9%86%D8%AF-%DA%86%DB%8C%D8%B3%D8%AA-x4zrarrx989o
- https://digiato.com/promoted/1366980
- https://digiato.com/promoted/best-iranian-bpms-software-for-businesses (۵۰۳؛ از خلاصهٔ جست‌وجو)
- https://www.zoomit.ir/iran-news/468877-iran-banks-local-ssl-certificate/
