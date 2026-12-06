using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Forms.Services;
using Raval.Modules.Reports;

namespace Raval.Modules.Query;

/// <summary>Where an RQL text searches: its fields for this person, "now" (shared with the query that runs it) and the title.</summary>
public sealed record RqlSource(IReadOnlyList<RqlField> Fields, DateTime NowUtc, string Title, bool CanUseAi);

/// <summary>
/// RQL for a form (records list) or a report dataset: the person's fields (sensitive and hidden fields known but not
/// filterable), parsing with names resolved from the directory, and natural-language translation. Translation sends
/// the model field keys, labels and types and the labels of options — never a record value, never a sensitive field —
/// validates the answer with the parser, retries once with the parser's errors, and leaves running it to the person.
/// </summary>
public sealed class RqlService(Db db, AccessService access, FormStore forms, RecordQuery records, ReportEngine reports, IAiGateway ai)
{
    private const int MaxQuestion = 500;
    private const int MaxOptions = 40;

    public async Task<RqlSource> Source(UserContext who, Guid? formId, string? datasetKey, CancellationToken ct = default)
    {
        who.Require();
        if (formId is { } id && string.IsNullOrWhiteSpace(datasetKey))
        {
            var form = await forms.Require(id, ct);
            var perms = await forms.Perms(who, form, ct);
            if (!perms.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
            return new RqlSource(await records.RqlFields(who, form, ct), DateTime.UtcNow, form.Title, who.IsSystem || perms.Has(Perm.UseAi));
        }
        if (formId is null && !string.IsNullOrWhiteSpace(datasetKey))
        {
            var sc = reports.Context(who);
            var (ds, scope) = await reports.Resolve(sc, datasetKey, ct);
            var canAi = who.IsSystem || ds.SecurableId is not { } sid || (await access.Effective(who, sid, ct)).Has(Perm.UseAi);
            return new RqlSource(RqlFilter.Fields(ds, scope), sc.NowUtc, ds.Label, canAi);
        }
        throw ApiException.BadRequest("فرم یا منبع داده (یکی از آن دو) را مشخص کنید.");
    }

    public static object Describe(RqlField f) => new
    {
        f.Key, f.Label, f.Type, family = Rql.Family(f.Type), f.Filterable, f.Sensitive,
        options = f.Options?.Select(o => new { o.Value, o.Label }),
    };

    public static object Describe(RqlResult r, IReadOnlyList<RqlField> fields, string? text) => new
    {
        condition = r.Condition,
        sort = r.Sort.Select(s => new { s.Field, s.Dir }),
        errors = r.Errors.Select(e => new { e.Message, e.Start, e.End }),
        text = Rql.Text(r, fields, text),
        persian = r.Persian,
    };

    public async Task<object> Parse(UserContext who, RqlParseRequest req, CancellationToken ct = default)
    {
        var source = await Source(who, req.FormId, req.DatasetKey, ct);
        var r = await Rql.ParseResolved(db, access, who, req.Text, source.Fields, source.NowUtc, ct);
        return Describe(r, source.Fields, req.Text);
    }

    // ------------------------------------------------------------------ natural language → RQL

    private static readonly JsonNode Schema = JsonNode.Parse("""
        {"type":"object","properties":{"rql":{"type":"string"}},"required":["rql"],"additionalProperties":false}
        """)!;

    public async Task<object> Translate(UserContext who, RqlTranslateRequest req, CancellationToken ct = default)
    {
        var question = PersianText.Clean(req.Question);
        if (question.Length == 0) throw ApiException.BadRequest("پرسش را بنویسید.");
        if (question.Length > MaxQuestion) throw ApiException.BadRequest("پرسش بیش از حد طولانی است.");
        var source = await Source(who, req.FormId, req.DatasetKey, ct);
        if (!source.CanUseAi) throw ApiException.Forbidden("اجازهٔ استفاده از هوش مصنوعی در این فرم را ندارید؛ عبارت جستجو را دستی بنویسید.");
        if (!ai.IsAvailable(AiCapability.Chat)) throw new AiUnavailableException();
        var caller = new AiCaller(who.User?.Id, "query.rql", AiPriority.Interactive);
        var messages = new List<ChatMessage> { ChatMessage.System(Prompt(source)), ChatMessage.User(question) };
        var rql = await Ask(messages, caller, ct);
        var r = await Rql.ParseResolved(db, access, who, rql, source.Fields, source.NowUtc, ct);
        if (!r.Ok)
        {
            // one more try, with the parser's own messages — read against the fields the model was told of only, so that
            // they never name a sensitive or hidden field («did you mean …», «not allowed for you»)
            var told = await Rql.ParseResolved(db, access, who, rql, [.. source.Fields.Where(Described)], source.NowUtc, ct);
            IEnumerable<string> errors = told.Ok ? [NotAmongTheFields] : told.Errors.Select(e => e.Message).Distinct();
            messages.Add(ChatMessage.Assistant(JsonSerializer.Serialize(new { rql }, Json.Options)));
            messages.Add(ChatMessage.User("این عبارت RQL درست نیست:\n" + string.Join("\n", errors.Select(e => $"- {e}"))
                                          + "\nعبارت درست را فقط با فیلدها و قواعد گفته‌شده بنویس."));
            rql = await Ask(messages, caller, ct);
            r = await Rql.ParseResolved(db, access, who, rql, source.Fields, source.NowUtc, ct);
        }
        if (rql.Length == 0)
            r = new RqlResult { Errors = [new RqlError("این پرسش به عبارت جستجو تبدیل نشد؛ آن را دستی بنویسید.", 0, 0)] };
        return new
        {
            rql,
            condition = r.Condition,
            sort = r.Sort.Select(s => new { s.Field, s.Dir }),
            errors = r.Errors.Select(e => new { e.Message, e.Start, e.End }),
            text = r.Ok && rql.Length > 0 ? Rql.Text(r, source.Fields, rql) : rql,
        };
    }

    /// <summary>The fields the prompt describes to the model: filterable, never sensitive, searchable at all.</summary>
    private static bool Described(RqlField f) => f.Filterable && !f.Sensitive && Rql.Family(f.Type) != "none";

    private const string NotAmongTheFields = "فیلدی که نوشتی در فهرست فیلدهای گفته‌شده نیست.";

    private async Task<string> Ask(List<ChatMessage> messages, AiCaller caller, CancellationToken ct)
    {
        var json = await ai.ChatJson(messages, Schema, caller, maxTokens: 400, ct: ct);
        return json is JsonObject o && o["rql"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
    }

    private static string TypeName(RqlField f) => Rql.Family(f.Type) switch
    {
        "number" => "عدد",
        "date" => "تاریخ",
        "datetime" => "تاریخ و ساعت",
        "bool" => "بله/خیر (true یا false)",
        "choice" => "گزینه‌ای",
        "multi" => "چندگزینه‌ای (~ برای «شامل»)",
        "user" => "کاربر (currentUser() یعنی خودم)",
        "users" => "چند کاربر (~ currentUser())",
        "group" => "گروه (myGroups())",
        "unit" => "واحد سازمانی (myUnit()، myUnitTree())",
        _ => "متن",
    };

    /// <summary>The system prompt: the language in short, today's Jalali date and the fields (no values, no sensitive fields).</summary>
    public static string Prompt(RqlSource source)
    {
        // '\n' and not AppendLine (the OS newline): the Windows service sends the model the prompt the tests see
        var sb = new StringBuilder();
        sb.Append("تو پرسش فارسی کاربر را به یک عبارت جستجوی RQL (زبان پرس‌وجوی روال، شبیه JQL) تبدیل می‌کنی.").Append('\n');
        sb.Append("فقط JSON به شکل {\"rql\": \"...\"} برگردان. اگر پرسش جستجو در این داده‌ها نیست، {\"rql\": \"\"} برگردان.").Append('\n');
        sb.Append('\n');
        sb.Append("قواعد RQL:").Append('\n');
        sb.Append("- شرط: کلید فیلد، عملگر، مقدار. عملگرها: = != > >= < <= ~ (شامل) !~ (شامل نباشد)، IN (...)، NOT IN (...)، IS EMPTY، IS NOT EMPTY، BETWEEN a AND b.").Append('\n');
        sb.Append("- ترکیب با AND، OR، NOT و پرانتز. مرتب‌سازی در پایان: ORDER BY کلید DESC یا ASC.").Append('\n');
        sb.Append("- فیلد را با کلیدش بنویس. متن را داخل «» بنویس؛ برای فیلدهای گزینه‌ای برچسب گزینه را داخل «» بنویس.").Append('\n');
        sb.Append("- عدد بدون جداکننده (500000000). تاریخ شمسی مثل 1404/07/15. تاریخ نسبی: -7d (هفت روز پیش)، -2w، -3m، +1d.").Append('\n');
        sb.Append("- توابع: currentUser()، myGroups()، myUnit()، myUnitTree()، today()، now()، startOfWeek()، startOfMonth()، endOfMonth()، startOfYear(); مثلاً startOfMonth(-1) آغاز ماه قبل است.").Append('\n');
        sb.Append("- فقط فیلدهای فهرست زیر را به کار ببر و چیزی از خودت نساز.").Append('\n');
        sb.Append('\n');
        sb.Append($"امروز (به وقت تهران): {Jalali.Format(source.NowUtc)}").Append('\n');
        sb.Append('\n');
        sb.Append($"فیلدهای «{source.Title}» (کلید | برچسب | نوع | گزینه‌ها):").Append('\n');
        foreach (var f in source.Fields)
        {
            if (!Described(f)) continue;
            var line = $"- {f.Key} | {f.Label} | {TypeName(f)}";
            if (f.Options is { Count: > 0 } options)
                line += " | " + string.Join("، ", options.Take(MaxOptions).Select(o => "«" + o.Label + "»")) + (options.Count > MaxOptions ? "، …" : "");
            sb.Append(line).Append('\n');
        }
        sb.Append('\n');
        sb.Append("نمونه‌ها (با فیلدهای فرضی):").Append('\n');
        sb.Append("پرسش: درخواست‌های بالای ۵۰۰ میلیون که ثبت شده‌اند، جدیدترها اول").Append('\n');
        sb.Append("{\"rql\": \"amount > 500000000 AND status IN («ثبت‌شده») ORDER BY $createdAt DESC\"}").Append('\n');
        sb.Append("پرسش: کارهای من که سررسیدشان گذشته").Append('\n');
        sb.Append("{\"rql\": \"assignee = currentUser() AND dueDate < today()\"}").Append('\n');
        sb.Append("پرسش: ثبت‌شده‌های همین ماه در شعبهٔ تهران").Append('\n');
        sb.Append("{\"rql\": \"$createdAt >= startOfMonth() AND branch = «تهران»\"}").Append('\n');
        return sb.ToString();
    }
}
