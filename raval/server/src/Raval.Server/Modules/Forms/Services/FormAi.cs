using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

public sealed record GenerateInput(Guid WorkspaceId, string Description);
public sealed record ExtractInput(Guid? BlobId, string? Text);

/// <summary>
/// AI helpers of the form designer and the fill page, each with a non-AI path:
/// <list type="bullet">
/// <item>generate a form from a Persian description — read by rules first: a description that lists its fields needs no model;
/// for the rest the model answers a JSON schema-constrained outline, completed by what the description lists. The fields are
/// made with what the organisation already has (<see cref="IFormDrafts"/>: a field it knows is that field, a list it has is
/// pointed to, a form like it is named), its keys, types, options and validators suggested from the names otherwise. The reading and the
/// making take a place in the server's line of drafts (<see cref="DraftLine"/>); the model is waited for without one;</item>
/// <item>fill a form from a document — rules find Iranian identifiers, e-mails and dates; the model (when available)
/// reads the text for the other fields. Fields marked sensitive are never described to the model, and identifiers of
/// sensitive types are removed from the text it gets.</item>
/// </list>
/// </summary>
public sealed partial class FormAi(IAiGateway ai, Db db, AccessService access, AuditService audit, BlobStore blobs, FormStore forms, IFormDrafts drafts, DraftLine line)
{
    // ================================================================== generate

    public static readonly string[] GenTypes =
    [
        "text", "textarea", "number", "currency", "percent", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card",
        "postalCode", "date", "datetime", "time", "select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating",
        "user", "orgUnit", "file", "files", "image", "signature",
    ];

    private static JsonNode GenSchema() => JsonNode.Parse($$"""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string" },
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "title": { "type": "string" },
                  "fields": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "label": { "type": "string" },
                        "key": { "type": "string" },
                        "type": { "type": "string", "enum": [{{string.Join(",", GenTypes.Select(t => "\"" + t + "\""))}}] },
                        "required": { "type": "boolean" },
                        "options": { "type": "array", "items": { "type": "string" } },
                        "list": { "type": "string" },
                        "help": { "type": "string" }
                      },
                      "required": ["label", "type"]
                    }
                  }
                },
                "required": ["fields"]
              }
            }
          },
          "required": ["title", "sections"]
        }
        """)!;

    private const string GenPrompt = """
        تو طراح فرم‌های اداری یک بانک ایرانی هستی. از توصیف کاربر یک فرم بساز و فقط JSON مطابق ساختار خواسته‌شده برگردان.
        - عنوان فیلدها فارسی، کوتاه و رسمی باشد؛ key با حروف لاتین به سبک camelCase (مثل nationalCode، loanAmount).
        - برای کد ملی نوع nationalCode، شناسهٔ ملی legalId، شبا sheba، شمارهٔ کارت card، موبایل mobile، کد پستی postalCode،
          ایمیل email، تاریخ date، مبلغ‌ها currency و توضیحات طولانی textarea را به کار ببر.
        - برای فیلدهای چندگزینه‌ای (select، radio، multiselect، checkboxes) گزینه‌ها را فارسی در options بنویس.
        - فیلدهای مرتبط را در بخش‌ها (sections) با عنوان مناسب گروه کن؛ فیلدهای ضروری را required بگذار.
        - همهٔ اطلاعاتی را که کاربر نام برده بیاور، هر کدام یک بار و با همان نام.
        - اگر فیلدی در «نام‌های موجود در سامانه» همان است، برچسب آن را عیناً بنویس؛ اگر مقدار از فهرستی موجود انتخاب می‌شود، عنوان آن فهرست را در list بنویس.
        """;

    private const string HintsTitle = "نام‌های موجود در سامانه (فقط اگر به توصیف مربوط است به کار ببر):";

    public async Task<JsonObject> Generate(UserContext who, GenerateInput input, CancellationToken ct = default)
    {
        var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @id", new { id = input.WorkspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.ManageLists, ct, "برای ساخت فرم در این فضای کاری دسترسی طراحی لازم است.");
        var description = (input.Description ?? "").Trim();
        if (description.Length < 3) throw ApiException.Validation(new Dictionary<string, string[]> { ["description"] = ["توصیف فرم را بنویسید."] });
        if (description.Length > 4000) throw ApiException.Validation(new Dictionary<string, string[]> { ["description"] = ["توصیف حداکثر ۴۰۰۰ نویسه است."] });

        var warnings = new List<string>();
        using var turn = await line.Enter(who, ct);
        var draft = await drafts.Open(who, ws.Id, description, ct);
        // «فرم … شامل نام، کد ملی و مبلغ»: everything is said, a model could only guess at more
        var outline = draft.Said is { Whole: true } said ? said : null;
        var source = "rules";
        if (outline is null && ai.IsAvailable(AiCapability.Chat))
        {
            try
            {
                var json = await turn.Outside(() => ai.ChatJson([ChatMessage.System(GenPrompt), ChatMessage.User(draft.Hints.Length == 0 ? description : $"{description}\n\n{HintsTitle}\n{draft.Hints}")], GenSchema(),
                    new AiCaller(who.Id, "forms.generate", AiPriority.Interactive), maxTokens: 3000, ct: ct), ct);
                if (json is JsonObject o && Outline(o) is { } proposed)
                {
                    (outline, var added) = draft.Complete(proposed);
                    source = "ai";
                    if (added.Count > 0 && draft.Said.Fields.Any()) warnings.Add($"این فیلدها پیشنهاد هوش مصنوعی‌اند و در توصیف نیستند: {string.Join("، ", added.Select(x => $"«{x}»"))}.");
                }
                else warnings.Add("پاسخ مدل فیلد قابل استفاده‌ای نداشت؛ فرم با قواعد از توصیف ساخته شد.");
            }
            catch (AiUnavailableException) { warnings.Add("هوش مصنوعی در دسترس نبود؛ فرم با قواعد از توصیف ساخته شد."); }
            catch (AiBusyException) { warnings.Add("صف هوش مصنوعی پر بود؛ فرم با قواعد از توصیف ساخته شد."); }
            catch (ApiException e) when (e.Code == "ai_bad_output") { warnings.Add("پاسخ مدل قابل استفاده نبود؛ فرم با قواعد از توصیف ساخته شد."); }
        }
        else if (outline is null) warnings.Add("هوش مصنوعی راه‌اندازی نشده است؛ فرم با قواعد از توصیف ساخته شد.");
        if (outline is null)
        {
            outline = draft.Said;
            if (outline.Unread.Count > 0) warnings.Add($"این بخش از توصیف در فرم نیامده است: {string.Join("، ", outline.Unread.Take(4).Select(x => $"«{x}»"))}.");
            if (!outline.Fields.Any())
            {
                warnings.Add("توصیف نمی‌گوید چه اطلاعاتی گرفته شود؛ «شرح درخواست» گذاشته شد. فیلدها را پس از «شامل» نام ببرید، یا خودتان بیفزایید.");
                outline = outline with { Sections = [new OutlineSection(null, [new OutlineField("شرح درخواست", "textarea", true)])] };
            }
        }
        var form = draft.Make(outline);
        warnings.AddRange(FormLinter.Lint(form.Schema).Select(i => i.Message));
        warnings.AddRange(form.Notes);
        await audit.Write(who, "forms.ai_generate", "workspace", ws.Id.ToString(), new { source, fields = CountFields(form.Schema), reused = form.Reused.Count, length = description.Length }, ws.Id, ct: ct);
        return new JsonObject
        {
            ["title"] = form.Title,
            ["schema"] = form.Schema,
            ["source"] = source,
            ["warnings"] = new JsonArray([.. warnings.Distinct().Select(w => (JsonNode?)w)]),
            // the organisation's own fields that were used, and its forms like this one
            ["reused"] = new JsonArray([.. form.Reused.Select(l => (JsonNode?)l)]),
            ["similar"] = new JsonArray([.. form.Similar.Select(f => (JsonNode?)new JsonObject { ["id"] = f.Id.ToString(), ["key"] = f.Key, ["title"] = f.Title, ["shared"] = f.Shared })]),
        };
    }

    private static int CountFields(JsonObject schema) => ParsedSchema.Parse((JsonObject)schema.DeepClone()).Entries.Count;

    /// <summary>The model's outline with every value checked; null when it has no field.</summary>
    public static FormOutline? Outline(JsonObject outline)
    {
        var sections = new List<OutlineSection>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in (outline["sections"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var fields = new List<OutlineField>();
            foreach (var f in (s["fields"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var label = PersianText.Clean(J.Str(f, "label"));
                // (the same information twice is one field)
                if (label.Length == 0 || labels.Count >= MaxFields || !labels.Add(PersianText.Normalize(label))) continue;
                var options = (f["options"] as JsonArray ?? []).Select(J.Text).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => PersianText.Clean(x)).Distinct().ToList();
                fields.Add(new OutlineField(label, J.Str(f, "type") is { } t && GenTypes.Contains(t) ? t : "text", J.Bool(f, "required"), options,
                    PersianText.Clean(J.Str(f, "help")) is { Length: > 0 } help ? help : null, PersianText.Clean(J.Str(f, "list")) is { Length: > 0 } list ? list : null, J.Str(f, "key")));
            }
            if (fields.Count > 0) sections.Add(new OutlineSection(PersianText.Clean(J.Str(s, "title")) is { Length: > 0 } st ? st : null, fields));
        }
        return sections.Count == 0 ? null : new FormOutline(PersianText.Clean(J.Str(outline, "title")) is { Length: > 0 } title ? title : "فرم جدید", sections, []);
    }

    private const int MaxFields = 80;

    [GeneratedRegex(@"^\s*(?:[-*•·]|\d+[.)\-]|[۰-۹]+[.)\-])\s*")] private static partial Regex Bullet();
    [GeneratedRegex(@"\s*(?:شامل|با فیلدهای|با موارد|دارای|که باید|با اطلاعات)\s*[:：]?\s*", RegexOptions.None)] private static partial Regex Includes();

    /// <summary>Rules when no model answers: each line or «،»-separated item of the description becomes a field.</summary>
    public static (string Title, JsonObject Schema) FromRules(string description)
    {
        var text = description.Replace('\r', '\n');
        var title = "فرم جدید";
        var m = Includes().Match(text);
        if (m.Success && m.Index > 0 && m.Index < 120)
        {
            title = PersianText.Clean(text[..m.Index].Trim(' ', ':', '：', '.'));
            text = text[(m.Index + m.Length)..];
        }
        else if (text.IndexOf(':') is var colon and > 0 and < 120)
        {
            title = PersianText.Clean(text[..colon]);
            text = text[(colon + 1)..];
        }
        var items = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(line => line.Split(['،', ',', '؛', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(x => PersianText.Clean(Bullet().Replace(x, "")).Trim('.', ' ', '-'))
            .Where(x => x.Length is > 0 and <= 80)
            .Distinct()
            .Take(60)
            .ToList();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var comps = new JsonArray();
        foreach (var label in items) comps.Add(Field(label, "text", null, false, [], null, keys));
        return (title.Length == 0 ? "فرم جدید" : title, new JsonObject { ["components"] = comps });
    }

    internal static JsonObject Field(string label, string type, string? key, bool required, List<string> options, string? help, HashSet<string> keys)
    {
        var (suggested, sensitive, defaultOptions) = Suggest(label);
        if (suggested is not null && type is "text" or "number") type = suggested;
        if (type == "currency" && InOtherMoney(label, help)) type = "number";
        if (type is "select" or "radio" or "multiselect" or "checkboxes" && options.Count == 0) options = defaultOptions ?? ["گزینهٔ ۱", "گزینهٔ ۲"];
        if (type is "text" && defaultOptions is not null) { type = "radio"; options = defaultOptions; }
        var k = key is { } kk && FormLinter.KeyRe().IsMatch(kk) && !ExprRunner.Reserved.Contains(kk) ? kk : KeyFrom(label);
        var f = new JsonObject { ["type"] = type, ["key"] = UniqueKey(k, keys), ["label"] = label };
        if (required) f["required"] = true;
        if (!string.IsNullOrWhiteSpace(help)) f["help"] = PersianText.Clean(help);
        if (sensitive) { f["sensitive"] = true; f["mask"] = type is "image" or "file" or "files" ? "all" : "last4"; }
        if (type is "select" or "radio" or "multiselect" or "checkboxes")
            f["options"] = new JsonArray(options.Select((o, i) => (JsonNode?)new JsonObject { ["value"] = OptionValue(o, i), ["label"] = o }).ToArray());
        if (type == "currency") f["showWords"] = true;
        if (type is "image" or "signature") f["accept"] = "image/*";
        return f;
    }

    private static string OptionValue(string label, int index)
    {
        var k = KeyFrom(label);
        return k.StartsWith("field", StringComparison.Ordinal) ? "o" + (index + 1) : k;
    }

    /// <summary>Validators and types suggested by a field's Persian name («کد ملی» → nationalCode, sensitive).</summary>
    public static (string? Type, bool Sensitive, List<string>? Options) Suggest(string label)
    {
        var s = " " + PersianText.Normalize(label).Replace("\u200c", " ") + " ";
        var (type, options) = Typed(s);
        return (type, HoldsIdentifier(s), options);
    }

    /// <summary>Words that open one («شبا» → «شبای …»), and whole words.</summary>
    private static string[] Opening(params string[] words) => [.. words.Select(w => " " + PersianText.Normalize(w).Replace("\u200c", " "))];
    private static string[] Whole(params string[] words) => [.. Opening(words).Select(w => w + " ")];

    private static readonly string[] NationalCode = Opening("کد ملی", "شماره ملی", "کدملی"), Sheba = Opening("شبا"),
        BankCard = Opening("کارت بانکی", "کارت عابربانک", "عابر بانک"), CardNumber = Whole("شماره کارت"),
        // a staff card, a guest's card or a parking card has a number of its own
        OtherCards = Opening("پرسنلی", "کارت ملی", "ورود", "تردد", "مهمان", "پارکینگ", "عضویت", "شناسایی", "گارانتی", "سوخت", "خودرو"),
        // about one, not one: a day, a count, a reason, a kind
        About = Whole("تاریخ", "تعداد", "علت", "دلیل", "زمان", "ساعت", "وضعیت", "نوع", "نام بانک", "بانک");

    private static readonly string[] OtherMoney = Whole("ارزی", "دلار", "دلاری", "یورو", "یورویی", "درهم", "یوان", "پوند", "لیر", "روبل", "ین", "فرانک"), Rials = Whole("ریال", "ریالی", "تومان", "تومانی");

    /// <summary>
    /// «مبلغ ارزی»، «قیمت به دلار»، and «مبلغ حواله» whose help says «به یورو»: an amount in the money of another country. A field of money is in rials, beside its box and in words, so
    /// such an amount is a number that says of what. («معادل ریالی مبلغ ارزی» is in rials.)
    /// </summary>
    public static bool InOtherMoney(string label, string? help)
    {
        static string Plain(string? text) => " " + new string([.. PersianText.Normalize(text ?? "").Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ')]).Trim() + " ";
        var s = Plain(label);
        if (OtherMoney.Any(s.Contains)) return !Rials.Any(s.Contains);
        // (of a longer help only what it begins with: «به نرخ روز دلار حساب می‌شود» is said of rials)
        var h = Plain(help);
        return OtherMoney.Any(m => h.StartsWith(m, StringComparison.Ordinal) || h.StartsWith(" به" + m, StringComparison.Ordinal));
    }

    private static bool SaysCard(string s) => BankCard.Any(s.Contains) || CardNumber.Any(s.Contains) && !OtherCards.Any(s.Contains);

    /// <summary>
    /// The value holds a person's national code, an IBAN or a bank card, whatever type it has and whatever else it holds («نام و کد ملی
    /// ضامن»، «تصویر کارت بانکی»): such a field is sensitive. «تاریخ انقضای کارت بانکی» is about one, unless it is named beside
    /// something («تاریخ تولد و کد ملی»).
    /// </summary>
    private static bool HoldsIdentifier(string s)
    {
        if (!NationalCode.Any(s.Contains) && !Sheba.Any(s.Contains) && !SaysCard(s)) return false;
        if (!About.Any(w => s.StartsWith(w, StringComparison.Ordinal))) return true;
        var beside = s.IndexOf(" و ", StringComparison.Ordinal);
        return beside >= 0 && NationalCode.Concat(Sheba).Concat(BankCard).Concat(CardNumber).Any(s[(beside + 2)..].Contains);
    }

    /// <param name="s">The label normalised, with a space on both sides.</param>
    private static (string? Type, List<string>? Options) Typed(string s)
    {
        // short patterns («سن») match whole words only; longer ones also as a word prefix («توضیح» → «توضیحات»)
        bool Has(params string[] words) => words.Select(PersianText.Normalize).Any(w => w.Length <= 2 ? s.Contains(" " + w + " ") : s.Contains(" " + w));
        bool First(params string[] words) => words.Select(w => PersianText.Normalize(w).Replace("\u200c", " ")).Any(w => s.StartsWith(" " + w + " ", StringComparison.Ordinal));
        bool Word(params string[] words) => words.Select(PersianText.Normalize).Any(w => s.Contains(" " + w + " ", StringComparison.Ordinal));
        // the first word says what it is, whatever it is about: «تعداد همراهان» is a count, «تاریخ تماس» a day, «علت تغییر شماره همراه» a text
        if (First("تعداد")) return ("number", null);
        if (First("تاریخ") && !Has("تاریخ و ساعت")) return ("date", null);
        if (First("علت", "دلیل", "شرح", "توضیح", "توضیحات", "نظر", "پاسخ", "ملاحظات", "گزارش", "متن", "یادداشت", "جمع‌بندی")) return ("textarea", null);
        if (First("تصویر", "عکس")) return ("image", null);
        if (First("نام", "عنوان", "نوع") && !First("نام شعبه", "نام واحد سازمانی")) return (null, null);
        if (First("آخرین روز", "اولین روز") || First("روز") && s.Trim().Contains(' ') && !Has("هفته", "کاری")) return ("date", null);
        if (First("زمان") && s.Trim().Contains(' ') && !Has("مورد نیاز", "لازم", "تقریبی", "انجام")) return ("datetime", null);
        if (First("کیلومتر", "متراژ", "مساحت", "وزن", "سال", "ظرفیت") || First("مقدار", "میزان") && !Word("درست", "صحیح", "نادرست", "جدید", "قبلی", "فعلی", "رضایت", "تحصیلات", "اهمیت")) return ("number", null);
        if (First("نامه", "پیش‌نویس", "پیشنویس", "پیش‌فاکتور", "فاکتور", "رسید", "صورت‌جلسه", "صورتجلسه", "نسخه", "معرفی‌نامه", "گواهی")) return ("file", null);
        if (NationalCode.Any(s.Contains)) return ("nationalCode", null);
        if (Has("شناسه ملی", "شناسهٔ ملی")) return ("legalId", null);
        if (Sheba.Any(s.Contains)) return ("sheba", null);
        if (SaysCard(s)) return ("card", null);
        if (Has("موبایل", "تلفن همراه", "شماره همراه") || s.Contains(" همراه ", StringComparison.Ordinal)) return ("mobile", null);
        if (Has("کد پستی", "کدپستی")) return ("postalCode", null);
        if (Has("ایمیل", "پست الکترونیک", "رایانامه")) return ("email", null);
        if (Has("تلفن", "شماره تماس") || s == " تماس ") return ("phone", null);
        if (Has("تاریخ و ساعت", "زمان دقیق")) return ("datetime", null);
        if (Has("تاریخ")) return ("date", null);
        // «ساعت شروع»; «میزان ساعت اضافه‌کار» is how many
        if (Has("ساعت")) return (First("میزان", "مجموع", "مدت", "جمع") ? "number" : "time", null);
        if (Has("نرخ ارز") || First("ارزش", "اجاره", "شهریه", "سرمایه", "خسارت", "سپرده", "صرفه‌جویی", "کرایه", "پاداش", "جریمه", "ودیعه", "کارمزد", "حق بیمه", "حق‌الزحمه", "دستمزد", "مساعده", "بدهی", "مانده", "بودجه", "اعتبار باقی‌مانده", "میانگین فروش", "موجودی حساب", "موجودی خزانه", "موجودی صندوق"))
            return ("currency", null);
        // («نرخ تبدیل ارز»: how many of one money for one of another, no percentage)
        if (Has("نرخ تبدیل", "نرخ برابری", "نرخ تسعیر")) return ("number", null);
        if (Has("مبلغ", "ریال", "تومان", "قیمت", "درآمد", "اقساط", "قسط", "هزینه", "بها") || Word("حقوق")) return ("currency", null);
        if (Has("درصد", "نرخ")) return ("percent", null);
        if (Has("تعداد", "سن", "مدت", "تعداد ماه")) return ("number", null);
        if (Has("امضا")) return ("signature", null);
        if (Has("تصویر", "عکس")) return ("image", null);
        if (Has("پیوست", "فایل", "مدرک") || Word("اسکن")) return ("file", null);
        if (Has("توضیح", "شرح", "نشانی", "آدرس", "دلیل", "علت", "یادداشت")) return ("textarea", null);
        if (Has("جنسیت")) return (null, ["مرد", "زن"]);
        if (Has("وضعیت تاهل", "وضعیت تأهل")) return (null, ["مجرد", "متأهل"]);
        if (Has("واحد سازمانی") || First("شعبه", "نام شعبه")) return ("orgUnit", null);
        return (null, null);
    }

    private static readonly Dictionary<string, string> KnownKeys = new()
    {
        ["نام"] = "firstName", ["نام خانوادگی"] = "lastName", ["نام و نام خانوادگی"] = "fullName", ["کد ملی"] = "nationalCode",
        ["شماره ملی"] = "nationalCode", ["تاریخ تولد"] = "birthDate", ["نام پدر"] = "fatherName", ["شماره همراه"] = "mobile",
        ["تلفن همراه"] = "mobile", ["موبایل"] = "mobile", ["تلفن"] = "phone", ["ایمیل"] = "email", ["نشانی"] = "address",
        ["آدرس"] = "address", ["کد پستی"] = "postalCode", ["مبلغ"] = "amount", ["مبلغ وام"] = "loanAmount", ["شبا"] = "sheba",
        ["شماره شبا"] = "sheba", ["شماره کارت"] = "cardNumber", ["توضیحات"] = "description", ["توضیح"] = "description",
        ["تاریخ"] = "date", ["شعبه"] = "branch", ["جنسیت"] = "gender", ["سمت"] = "position", ["شماره حساب"] = "accountNumber",
        ["شناسه ملی"] = "legalId", ["نام شرکت"] = "companyName", ["پیوست"] = "attachment", ["امضا"] = "signature",
        ["مدت"] = "duration", ["تعداد اقساط"] = "installments", ["علت"] = "reason", ["دلیل"] = "reason",
    };

    private static readonly Dictionary<char, string> Translit = new()
    {
        ['ا'] = "a", ['آ'] = "a", ['أ'] = "a", ['إ'] = "e", ['ب'] = "b", ['پ'] = "p", ['ت'] = "t", ['ث'] = "s", ['ج'] = "j", ['چ'] = "ch",
        ['ح'] = "h", ['خ'] = "kh", ['د'] = "d", ['ذ'] = "z", ['ر'] = "r", ['ز'] = "z", ['ژ'] = "zh", ['س'] = "s", ['ش'] = "sh", ['ص'] = "s",
        ['ض'] = "z", ['ط'] = "t", ['ظ'] = "z", ['ع'] = "a", ['غ'] = "gh", ['ف'] = "f", ['ق'] = "gh", ['ک'] = "k", ['ك'] = "k", ['گ'] = "g",
        ['ل'] = "l", ['م'] = "m", ['ن'] = "n", ['و'] = "v", ['ه'] = "h", ['ة'] = "h", ['ی'] = "i", ['ي'] = "i", ['ى'] = "i", ['ئ'] = "e", ['ء'] = "",
    };

    /// <summary>A Latin camelCase key from a Persian label («مبلغ وام» → loanAmount, otherwise transliterated).</summary>
    public static string KeyFrom(string label)
    {
        var clean = PersianText.Clean(label).Replace('ي', 'ی').Replace('ك', 'ک');
        if (KnownKeys.TryGetValue(clean, out var known)) return known;
        var words = Regex.Split(PersianText.ToLatinDigits(clean), @"[\s‌_\-/()«»:،,.]+").Where(w => w.Length > 0).Take(4).ToList();
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            var latin = new StringBuilder();
            foreach (var ch in w)
            {
                if (char.IsAsciiLetterOrDigit(ch)) latin.Append(char.ToLowerInvariant(ch));
                else if (Translit.TryGetValue(ch, out var t)) latin.Append(t);
            }
            if (latin.Length == 0) continue;
            var part = latin.ToString();
            sb.Append(sb.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]);
        }
        var key = sb.ToString();
        if (key.Length == 0 || !char.IsAsciiLetter(key[0])) key = "field" + key;
        if (key.Length > 40) key = key[..40];
        return ExprRunner.Reserved.Contains(key) ? key + "Field" : key;
    }

    private static string UniqueKey(string key, HashSet<string> keys)
    {
        if (!FormLinter.KeyRe().IsMatch(key)) key = "field";
        var k = key;
        for (var i = 2; !keys.Add(k); i++) k = key + i;
        return k;
    }

    // ================================================================== extract

    [GeneratedRegex(@"(?<!\d)\d{10}(?!\d)")] private static partial Regex TenDigits();
    [GeneratedRegex(@"(?<!\d)\d{11}(?!\d)")] private static partial Regex ElevenDigits();
    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){15}\d(?!\d)")] private static partial Regex CardRe();
    [GeneratedRegex(@"IR\s?(?:\d\s?){24}", RegexOptions.IgnoreCase)] private static partial Regex ShebaRe();
    [GeneratedRegex(@"(?<!\d)(?:\+98|0098|0)?9\d{9}(?!\d)")] private static partial Regex MobileRe();
    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")] private static partial Regex EmailRe();
    [GeneratedRegex(@"(?<!\d)(1[34]\d{2})[/\-.](\d{1,2})[/\-.](\d{1,2})(?!\d)")] private static partial Regex JalaliRe();

    public async Task<JsonObject> Extract(UserContext who, FormRow form, ExtractInput input, CancellationToken ct = default)
    {
        who.Require();
        var perms = await access.Effective(who, form.SecurableId, ct);
        if (!perms.Has(Perm.AddItems) && !perms.Has(Perm.EditItems)) throw ApiException.Forbidden("اجازهٔ ثبت در این فرم را ندارید.");
        if (form.CurrentVersion is not { } v || await forms.Version(form.Id, v, ct) is not { } current) throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
        var schema = current.Parsed;
        var warnings = new List<string>();

        string? text = input.Text;
        string? fileName = null;
        if (input.BlobId is { } blobId)
        {
            var blob = await blobs.Get(blobId, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
            if (blob.CreatedBy != who.User!.Id) throw ApiException.Forbidden("فقط فایلی را که خودتان بارگذاری کرده‌اید می‌توان خواند.");
            fileName = blob.FileName;
            text = DocumentText.Extract(await blobs.ReadAll(blobId, ct), blob.FileName, blob.ContentType);
            if (text is null)
            {
                warnings.Add(blob.ContentType.StartsWith("image/", StringComparison.Ordinal)
                    ? "خواندن متن از تصویر (OCR) هنوز پشتیبانی نمی‌شود؛ نسخهٔ PDF یا Word سند را بارگذاری کنید."
                    : "متن این نوع فایل خوانده نمی‌شود؛ PDF، Word یا متن ساده بارگذاری کنید.");
                return Result([], "none", warnings, []);
            }
        }
        text = (text ?? "").Trim();
        if (text.Length == 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["text"] = ["متن یا فایل سند را بفرستید."] });
        if (text.Length > DocumentText.MaxChars) text = text[..DocumentText.MaxChars];

        var fillable = schema.Fields.Where(f => !FieldTypes.Computed.Contains(f.Type) && f.Type is not ("hidden" or "grid" or "lookup")
            && !FieldTypes.Files.Contains(f.Type) && !FieldTypes.Principals.Contains(f.Type)).ToList();
        var values = new JsonObject();
        var sources = new HashSet<string>();

        // ---- rules (no model): identifiers, e-mail, dates — sensitive fields included, nothing leaves the server
        foreach (var (key, value) in RuleExtract(text, fillable)) { values[key] = value; sources.Add("rules"); }

        // ---- model: non-sensitive fields only, sensitive identifiers removed from the text
        var forModel = fillable.Where(f => !f.Sensitive).ToList();
        if (forModel.Count > 0)
        {
            if (!perms.Has(Perm.UseAi)) warnings.Add("اجازهٔ استفاده از هوش مصنوعی در این فرم را ندارید؛ فقط شناسه‌ها و تاریخ‌ها با قواعد خوانده شد.");
            else if (!ai.IsAvailable(AiCapability.Chat)) warnings.Add("هوش مصنوعی در دسترس نیست؛ فقط شناسه‌ها و تاریخ‌ها با قواعد خوانده شد.");
            else
            {
                try
                {
                    var answer = await ai.ChatJson(
                        [ChatMessage.System(ExtractPrompt(forModel)), ChatMessage.User(Redact(text, schema))],
                        ExtractSchema(forModel), new AiCaller(who.Id, "forms.extract", AiPriority.Interactive), maxTokens: 2000, ct: ct);
                    if (answer is JsonObject o)
                        foreach (var f in forModel)
                            if (o.TryGetPropertyValue(f.Key, out var x) && !FormValidator.Empty(x) && !values.ContainsKey(f.Key))
                            {
                                values[f.Key] = FromModel(f, x);
                                sources.Add("ai");
                            }
                }
                catch (AiUnavailableException) { warnings.Add("هوش مصنوعی در دسترس نبود؛ فقط شناسه‌ها و تاریخ‌ها با قواعد خوانده شد."); }
                catch (AiBusyException) { warnings.Add("صف هوش مصنوعی پر است؛ فقط شناسه‌ها و تاریخ‌ها با قواعد خوانده شد."); }
                catch (ApiException e) when (e.Code == "ai_bad_output") { warnings.Add("پاسخ مدل قابل استفاده نبود؛ فقط قواعد به کار رفت."); }
            }
        }

        // ---- keep only values valid for their field
        var result = new JsonObject();
        foreach (var (key, value) in values)
        {
            var f = schema.Field(key)!;
            var normalized = ValueNormalizer.Normalize(f, value);
            if (normalized is null) continue;
            if (FormValidator.CheckType(f, normalized) is { } err) { warnings.Add($"«{f.Label}»: مقدار خوانده‌شده پذیرفته نشد ({err})"); continue; }
            result[key] = normalized;
        }
        var source = sources.Count == 2 ? "ai+rules" : sources.FirstOrDefault() ?? "none";
        await audit.Write(who, "forms.ai_extract", "form", form.Id.ToString(),
            new { source, file = fileName, fields = result.Select(x => x.Key).ToArray(), length = text.Length }, form.WorkspaceId, ct: ct);
        return Result(result, source, warnings, result.Select(x => x.Key).ToList());
    }

    private static JsonObject Result(JsonObject values, string source, List<string> warnings, List<string> filled) => new()
    {
        ["values"] = values,
        ["source"] = source,
        ["warnings"] = new JsonArray(warnings.Distinct().Select(w => (JsonNode?)w).ToArray()),
        ["filled"] = new JsonArray(filled.Select(f => (JsonNode?)f).ToArray()),
    };

    private static string ExtractPrompt(List<FieldDef> fields)
    {
        var sb = new StringBuilder("""
            از متن سندی که کاربر می‌فرستد مقدار فیلدهای زیر را استخراج کن و فقط JSON برگردان. اگر مقداری در متن نیست null بگذار؛
            چیزی را حدس نزن. تاریخ‌ها را به شکل ۱۴۰۵/۰۹/۱۰ (شمسی) و عددها را بدون جداکننده بنویس. برای فیلدهای گزینه‌ای یکی از
            گزینه‌های داده‌شده را عیناً بنویس.
            فیلدها:
            """);
        sb.Append('\n'); // not AppendLine (the OS newline): the same prompt from the Windows service as from the tests
        foreach (var f in fields)
        {
            sb.Append("- ").Append(f.Key).Append(": ").Append(f.Label).Append(" (").Append(FieldTypes.Labels.GetValueOrDefault(f.Type, f.Type)).Append(')');
            if (f.Options is { Count: > 0 } o) sb.Append(" گزینه‌ها: ").Append(string.Join("، ", o.Select(x => x.Label)));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static JsonNode ExtractSchema(List<FieldDef> fields)
    {
        var props = new JsonObject();
        foreach (var f in fields)
            props[f.Key] = f.Type switch
            {
                "number" or "currency" or "percent" or "rating" or "slider" => new JsonObject { ["type"] = new JsonArray("number", "null") },
                "checkbox" or "switch" => new JsonObject { ["type"] = new JsonArray("boolean", "null") },
                "multiselect" or "checkboxes" => new JsonObject { ["type"] = new JsonArray("array", "null"), ["items"] = new JsonObject { ["type"] = "string" } },
                _ => new JsonObject { ["type"] = new JsonArray("string", "null") },
            };
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["additionalProperties"] = false };
    }

    /// <summary>Option labels answered by the model → option values.</summary>
    private static JsonNode? FromModel(FieldDef f, JsonNode? x)
    {
        string? Option(string? s) =>
            s is null ? null : f.Options?.FirstOrDefault(o => o.Value == s || PersianText.Normalize(o.Label) == PersianText.Normalize(s))?.Value ?? s;
        return f.Type switch
        {
            "select" or "radio" => J.Text(x) is { } s ? JsonValue.Create(Option(s)) : x?.DeepClone(),
            "multiselect" or "checkboxes" when x is JsonArray a => new JsonArray(a.Select(i => (JsonNode?)JsonValue.Create(Option(J.Text(i)))).ToArray()),
            _ => x?.DeepClone(),
        };
    }

    /// <summary>Identifiers of the types that are sensitive in this form are removed before the text reaches a model.</summary>
    internal static string Redact(string text, ParsedSchema schema)
    {
        const string secret = "[محرمانه]";
        var types = schema.Fields.Where(f => f.Sensitive).Select(f => f.Type).ToHashSet();
        if (types.Count == 0) return text;
        var t = PersianText.ToLatinDigits(text);
        if (types.Contains("sheba")) t = ShebaRe().Replace(t, secret);
        if (types.Contains("card")) t = CardRe().Replace(t, m => IranValidators.CardNumber(m.Value) ? secret : m.Value);
        // identifiers as people print them: digits in groups split by spaces or dashes («۰۰۱-۲۳۴۵۶۷-۸», «0912 345 6789»,
        // «11936-53471»), national codes without their leading zeros; each run of groups is searched for consecutive groups
        // that make a valid identifier (checksums keep amounts and other numbers)
        bool Identifier(string d) =>
            (types.Contains("nationalCode") && IranValidators.NationalCode(d))
            || (types.Contains("legalId") && IranValidators.LegalNationalId(d))
            || (types.Contains("postalCode") && IranValidators.PostalCode(d))
            || (types.Contains("mobile") && IranValidators.Mobile(d))
            || (types.Contains("phone") && d.TrimStart('+').Length is >= 8 and <= 15);
        t = DigitGroups().Replace(t, m => RedactGroups(m.Value, Identifier, secret));
        if (types.Contains("email")) t = EmailRe().Replace(t, secret);
        return t;
    }

    /// <summary>The longest runs of consecutive digit groups that <paramref name="identifier"/> accepts, replaced.</summary>
    private static string RedactGroups(string run, Func<string, bool> identifier, string secret)
    {
        var groups = DigitGroup().Matches(run);
        var sb = new StringBuilder();
        var pos = 0;
        for (var i = 0; i < groups.Count;)
        {
            var hit = -1;
            for (var j = Math.Min(groups.Count - 1, i + 7); j >= i && hit < 0; j--)
                if (identifier(string.Concat(Enumerable.Range(i, j - i + 1).Select(k => groups[k].Value)))) hit = j;
            if (hit < 0) { i++; continue; }
            sb.Append(run, pos, groups[i].Index - pos).Append(secret);
            pos = groups[hit].Index + groups[hit].Length;
            i = hit + 1;
        }
        return sb.Append(run, pos, run.Length - pos).ToString();
    }

    [GeneratedRegex(@"(?<!\d)\+?\d+(?:[ \-]\+?\d+)*")] private static partial Regex DigitGroups();
    [GeneratedRegex(@"\+?\d+")] private static partial Regex DigitGroup();

    /// <summary>Values found by patterns with checksums: a type with exactly one field gets the first valid match.</summary>
    public static Dictionary<string, JsonNode?> RuleExtract(string text, IReadOnlyList<FieldDef> fields)
    {
        var t = PersianText.ToLatinDigits(text);
        var found = new Dictionary<string, JsonNode?>();
        FieldDef? Single(string type) { var l = fields.Where(f => f.Type == type).ToList(); return l.Count == 1 ? l[0] : null; }
        void Take(string type, IEnumerable<string> candidates, Func<string, bool> valid)
        {
            if (Single(type) is not { } f) return;
            var hit = candidates.FirstOrDefault(valid);
            if (hit is not null) found[f.Key] = hit;
        }
        Take("sheba", ShebaRe().Matches(t).Select(m => m.Value.Replace(" ", "").ToUpperInvariant()), IranValidators.Sheba);
        Take("card", CardRe().Matches(t).Select(m => m.Value.Replace(" ", "").Replace("-", "")), IranValidators.CardNumber);
        Take("legalId", ElevenDigits().Matches(t).Select(m => m.Value), IranValidators.LegalNationalId);
        Take("nationalCode", TenDigits().Matches(t).Select(m => m.Value), IranValidators.NationalCode);
        Take("mobile", MobileRe().Matches(t).Select(m => m.Value), IranValidators.Mobile);
        Take("postalCode", TenDigits().Matches(t).Select(m => m.Value).Where(v => !IranValidators.NationalCode(v)), IranValidators.PostalCode);
        Take("email", EmailRe().Matches(t).Select(m => m.Value), _ => true);
        if (Single("date") is { } df && JalaliRe().Match(t) is { Success: true } jm)
            found[df.Key] = $"{jm.Groups[1].Value}/{jm.Groups[2].Value.PadLeft(2, '0')}/{jm.Groups[3].Value.PadLeft(2, '0')}";
        return found;
    }
}
