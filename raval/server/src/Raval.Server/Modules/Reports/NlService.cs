using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Reports;

/// <summary>The answer to a natural-language question: the spec, how it was understood, and the report itself (and whether it
/// may leave the screen: «خروجی و چاپ» on its data).</summary>
public sealed record NlAnswer(
    bool Ok, string Question, string Source, double Confidence, QuerySpec? Spec, string? Understood, List<string> Unknown, List<string> Notes,
    QueryResult? Result, ChartChoice? Chart, NarrativeResult? Narrative, string? Error, List<string>? Suggestions, bool CanExport = false);

/// <summary>
/// Persian question → report. With a model: a JSON schema built from the person's catalogue (dataset and field
/// enums) constrains the answer, which is validated like any spec; without one (or when it fails) the
/// rule-based parser answers. Sensitive fields are never described to the model and record values are never
/// sent to it. The report runs under the person's row security; numbers come only from the database.
/// </summary>
public sealed class NlService(ReportEngine engine, Catalog catalog, IAiGateway ai, SettingsService settings, Db db, ILogger<NlService> log)
{
    private static readonly ConcurrentDictionary<string, (DateTime At, List<OptionDef> Items)> Directory = new();
    private static readonly TimeSpan DirectoryTtl = TimeSpan.FromMinutes(5);

    /// <summary>The rule-based answer's confidence when another dataset fits the question about as well.</summary>
    public const double MaxConfidenceWhenAmbiguous = 0.6;

    public async Task<NlAnswer> Ask(ScopeContext sc, string? question, string? datasetHint, bool useAi, CancellationToken ct)
    {
        var q = PersianText.Clean(question);
        if (q.Length == 0) throw ApiException.BadRequest("پرسش را بنویسید.");
        if (q.Length > 600) throw ApiException.BadRequest("پرسش بیش از حد طولانی است.");
        var visible = await catalog.Visible(sc, ct);
        if (visible.Count == 0)
            return Fail(q, "هیچ منبع داده‌ای برای گزارش در دسترس شما نیست.", null);
        var notes = new List<string>();
        // the dataset the person chose, else the best fit, and the datasets the question fits about as well
        var chosen = datasetHint is not null && visible.Any(v => v.Dataset.Key == datasetHint);
        List<DatasetMatch> ranked = chosen ? [] : NlParser.RankDatasets(q, visible);
        (DatasetDef Dataset, Scope Scope, double Score)? choice = chosen ? NlParser.ChooseDataset(q, visible, datasetHint)
            : ranked.Count > 0 ? (ranked[0].Dataset, ranked[0].Scope, ranked[0].Score) : null;
        var alternatives = NlParser.Alternatives(ranked);
        NlParse? rules = null;
        if (choice is { } c)
        {
            var values = await KnownValues(sc, c.Dataset, c.Scope, ct);
            rules = NlParser.Parse(q, c.Dataset, c.Scope, values, sc.NowUtc);
            if (rules.Refusal is { } refusal)
            {
                // a confidential field asked for: no other report, and the question goes to no model
                await Remember(sc, q, c.Dataset.Key, null, "failed", ct);
                return Fail(q, refusal, null);
            }
        }

        QuerySpec? spec = null;
        var source = "rules";
        var s = await settings.Get<ReportSettings>(ct);
        if (useAi && s.AiQuestions && !ai.IsAvailable(AiCapability.Chat))
            notes.Add("هوش مصنوعی در دسترس نیست؛ تحلیل‌گر قاعده‌محور به کار رفت.");
        else if (useAi && s.AiQuestions)
        {
            try
            {
                List<DatasetDef> guesses = choice is { } g ? [g.Dataset, .. alternatives.Select(a => a.Dataset)] : [];
                spec = await AskModel(sc, q, visible, guesses, rules?.Spec, ct);
                if (spec is not null) source = "ai";
                else notes.Add("پاسخ مدل معتبر نبود؛ تحلیل‌گر قاعده‌محور به کار رفت.");
            }
            catch (AiUnavailableException) { notes.Add("هوش مصنوعی در دسترس نیست؛ تحلیل‌گر قاعده‌محور به کار رفت."); }
            catch (AiBusyException) { notes.Add("صف هوش مصنوعی پر است؛ تحلیل‌گر قاعده‌محور به کار رفت."); }
            catch (ApiException e) when (e.Code is "ai_bad_output") { notes.Add("پاسخ مدل قابل استفاده نبود؛ تحلیل‌گر قاعده‌محور به کار رفت."); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "AI question parsing failed");
                notes.Add("خطا در فراخوانی هوش مصنوعی؛ تحلیل‌گر قاعده‌محور به کار رفت.");
            }
        }
        spec ??= rules?.Spec;
        if (spec is null)
        {
            await Remember(sc, q, null, null, "failed", ct);
            return Fail(q, rules?.Error ?? "موضوع پرسش را پیدا نکردم؛ نام فرم یا موضوعی مثل «پرونده‌ها»، «کارها» یا «اسناد» را در پرسش بیاورید.",
                Examples(visible.Select(v => v.Dataset).ToList()));
        }
        var (ds, scope) = visible.First(v => v.Dataset.Key == spec.Dataset);
        QueryResult result;
        // a list's first page (the screen reads the others)
        try { result = await engine.Run(sc, spec, ct, page: spec.IsList ? ListPage.Of(0, null) : null); }
        catch (ApiException e) when (e.Status == 422 && source == "ai" && rules?.Spec is { } fallback)
        {
            notes.Add("پاسخ مدل قابل اجرا نبود؛ تحلیل‌گر قاعده‌محور به کار رفت.");
            spec = fallback;
            source = "rules";
            result = await engine.Run(sc, spec, ct, page: spec.IsList ? ListPage.Of(0, null) : null);
        }
        var chart = ChartAdvisor.Recommend(spec, result);
        var facts = Narrative.Facts(result, spec);
        await Remember(sc, q, spec.Dataset, spec, source, ct);
        var confidence = source == "ai" ? Math.Max(0.75, rules?.Confidence ?? 0) : rules?.Confidence ?? 0;
        if (source == "rules")
        {
            if (rules is not null) notes.AddRange(rules.Notes);
            var others = alternatives.Where(a => a.Dataset.Key != spec.Dataset).Select(a => $"«{a.Dataset.Label}»").ToList();
            if (others.Count > 0)
            {
                // «تعداد درخواست‌ها»: a form «درخواست وام» and process cases both fit; say which one answered and how to ask the other
                notes.Add($"پرسش با {string.Join(" و ", others)} هم جور است و «{ds.Label}» به کار رفت؛ برای دیگری، منبع داده را انتخاب کنید.");
                confidence = Math.Min(confidence, MaxConfidenceWhenAmbiguous);
            }
        }
        return new NlAnswer(true, q, source, confidence, spec, Describe(ds, spec, rules?.ValueLabels), source == "rules" ? rules?.Unknown ?? [] : [], notes,
            result, chart, new NarrativeResult(facts, Narrative.Text(facts), false, null), null, null, scope.CanExport);
    }

    private static NlAnswer Fail(string q, string error, List<string>? suggestions) =>
        new(false, q, "rules", 0, null, null, [], [], null, null, null, error, suggestions);

    private async Task Remember(ScopeContext sc, string q, string? dataset, QuerySpec? spec, string source, CancellationToken ct)
    {
        if (sc.Who.User is null) return;
        try
        {
            await db.Exec("insert into rpt.questions (id, user_id, question, dataset, spec, source) values (@id, @u, @q, @dataset, @spec, @source)",
                new { id = Guid.CreateVersion7(), u = sc.UserId, q, dataset, spec = new Jsonb(spec?.ToJson()), source }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogDebug(e, "question not recorded"); }
    }

    // ------------------------------------------------------------------------------------------ known values
    /// <summary>Values the parser may recognise in a question: unit, people, process and library names (directory data)
    /// and the text values of the dataset's small text fields (read under the person's row security).</summary>
    public async Task<Dictionary<string, IReadOnlyList<OptionDef>>> KnownValues(ScopeContext sc, DatasetDef ds, Scope scope, CancellationToken ct)
    {
        var map = new Dictionary<string, IReadOnlyList<OptionDef>>();
        FieldDef? Pick(FieldType t, string? preferred) =>
            ds.Field(preferred) is { } p && p.Type == t ? p : ds.Fields.FirstOrDefault(f => f.Type == t && f.Filterable && !QueryCompiler.Masked(f, scope));
        if (Pick(FieldType.Unit, ds.UnitField) is { } unit)
            map[unit.Key] = await Dir("units", "select id::text as value, name as label from iam.org_units where deleted_at is null order by name limit 5000", ct);
        if (Pick(FieldType.Process, "process") is { } proc)
            map[proc.Key] = await Dir("processes", "select id::text as value, name as label from bpm.processes where deleted_at is null order by name limit 2000", ct);
        if (Pick(FieldType.Library, "library") is { } lib)
            map[lib.Key] = await Libraries(sc, ct);
        if (Pick(FieldType.User, ds.MeField) is { } person)
            map[person.Key] = await Dir("users", "select id::text as value, display_name as label from iam.users where deleted_at is null and status = 'active' order by display_name limit 5000", ct);
        var texts = ds.Fields.Where(f => f.Type == FieldType.Text && f.Dimension && !f.HighCardinality && !f.Sensitive && f.Filterable).Take(6).ToList();
        foreach (var f in texts)
        {
            try
            {
                var spec = new QuerySpec { Dataset = ds.Key, Dimensions = [new DimensionSpec { Field = f.Key }], Measures = [new MeasureSpec { Agg = "count" }], Limit = 200 };
                var r = await engine.Run(sc, spec, ct);
                map[f.Key] = r.Rows.Select(x => x["d0"]?.ToString()).Where(v => !string.IsNullOrWhiteSpace(v) && v!.Length <= 60)
                    .Select(v => new OptionDef(v!, v!)).ToList();
            }
            catch (ApiException e) { log.LogDebug(e, "values of {Field} not loaded", f.Key); }
        }
        return map;
    }

    private async Task<List<OptionDef>> Dir(string key, string sql, CancellationToken ct)
    {
        if (Directory.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < DirectoryTtl) return hit.Items;
        var items = (await db.Query<(string Value, string Label)>(sql, ct: ct)).Select(x => new OptionDef(x.Value, x.Label)).ToList();
        Directory[key] = (DateTime.UtcNow, items);
        return items;
    }

    private sealed record LibraryNames(DateTime At, List<(string Value, string Label, Guid SecurableId)> Items);
    private static LibraryNames? _libraries;

    /// <summary>The libraries the person's library list shows (browse or view on the library): the name of another is not
    /// recognised in a question, so asking cannot tell whether it exists.</summary>
    private async Task<List<OptionDef>> Libraries(ScopeContext sc, CancellationToken ct)
    {
        if (_libraries is not { } hit || DateTime.UtcNow - hit.At >= DirectoryTtl)
            _libraries = hit = new LibraryNames(DateTime.UtcNow, (await db.Query<(string Value, string Label, Guid SecurableId)>(
                "select id::text as value, name as label, securable_id from docs.libraries where deleted_at is null order by name limit 2000", ct: ct)).ToList());
        var list = new List<OptionDef>();
        foreach (var (value, label, securable) in hit.Items)
        {
            if (!sc.IsSystem)
            {
                Perm p;
                // a library purged since the names were read (its securable gone) is no name to recognise, not a question's failure
                try { p = await sc.Access.Effective(sc.Who, securable, ct); }
                catch (ApiException e) when (e.Status == 404) { continue; }
                if (!p.Has(Perm.BrowseStructure) && !p.Has(Perm.ViewItems)) continue;
            }
            list.Add(new OptionDef(value, label));
        }
        return list;
    }

    public static void ForgetDirectory()
    {
        Directory.Clear();
        _libraries = null;
    }

    // ------------------------------------------------------------------------------------------ model
    /// <param name="guesses">the rule-based choice and the datasets that fit as well (the model chooses among them); all visible ones when empty</param>
    private async Task<QuerySpec?> AskModel(ScopeContext sc, string q, IReadOnlyList<(DatasetDef Dataset, Scope Scope)> visible, IReadOnlyList<DatasetDef> guesses,
        QuerySpec? rules, CancellationToken ct)
    {
        var candidates = guesses.Count > 0 ? guesses.ToList() : visible.Select(v => v.Dataset).Take(25).ToList();
        var schema = Schema(candidates);
        var (jy, jm, jd) = Jalali.Parts(sc.NowUtc);
        // '\n' and not AppendLine (the OS newline): the Windows service sends the model the prompt the tests see
        var prompt = new StringBuilder();
        prompt.Append("تو پرسش فارسی کاربر را به «مشخصهٔ گزارش» (JSON) تبدیل می‌کنی؛ SQL نمی‌نویسی و عددی حدس نمی‌زنی.").Append('\n');
        prompt.Append($"امروز {Periods.FaDate(jy, jm, jd)} (تقویم جلالی) است.").Append('\n');
        prompt.Append("قواعد: فقط کلیدهای فهرست‌شده را به کار ببر. اگر سنجه‌ای گفته نشده، agg=count بدون field.").Append('\n');
        prompt.Append("برای «به تفکیک/بر اساس/هر X» آن فیلد را در dimensions بگذار؛ برای تفکیک زمانی یک فیلد تاریخ با bucket (day، week، jalali_month، jalali_quarter، jalali_year، hour، weekday).").Append('\n');
        prompt.Append("برای «N تای اول/برتر» sort=desc و limit=N. فیلتر گزینه‌ای را با value گزینه بنویس، نه برچسب آن.").Append('\n');
        prompt.Append("برای «فهرست/لیست/ریز …» (خود ردیف‌ها، نه عددی دربارهٔ آن‌ها): list=true، ستون‌ها در columns و measures خالی؛ برای ترتیب ردیف‌ها sortField و sort.").Append('\n');
        prompt.Append("سنجهٔ count یا sum با window=percent_of_total سهم هر گروه از کل است («سهم/درصد هر شعبه») و با window=cumulative جمع تجمعی در طول تفکیک زمانی («تجمعی»). filters یک سنجه فقط ردیف‌های همان سنجه را برمی‌گزیند.").Append('\n');
        prompt.Append("برای «نرخ/درصد X» (سهم ردیف‌های دارای شرط X از همه): سه سنجه به این ترتیب — agg=formula با formula=\"m1 / m2\" و format=percent، سپس count با filters شرط X، سپس count بی‌شرط. فرمول فقط m0، m1 …، عدد و + - * / و پرانتز دارد.").Append('\n');
        prompt.Append("بازهٔ زمانی: timePreset (today، yesterday، this_week، last_week، this_month، last_month، this_quarter، last_quarter، this_year، last_year) یا lastN+lastUnit یا jalaliYear (+jalaliMonth).").Append('\n');
        prompt.Append("عملگرهای فیلتر: eq ne gt gte lt lte in nin contains between empty notEmpty isMe inMyUnit withinLastDays olderThanDays.").Append('\n');
        prompt.Append('\n');
        prompt.Append("منبع‌های داده:").Append('\n');
        foreach (var ds in candidates) prompt.Append(DescribeForModel(ds)).Append('\n');
        if (rules is not null)
            prompt.Append('\n').Append("برداشت اولیهٔ تحلیل‌گر قاعده‌محور (ممکن است ناقص باشد): " + rules.ToJson().ToJsonString(Json.Options)).Append('\n');
        var answer = await ai.ChatJson([ChatMessage.System(prompt.ToString()), ChatMessage.User(q)], schema,
            new AiCaller(sc.Who.User?.Id, "reports.nl", AiPriority.Interactive), 700, ct: ct);
        var spec = FromModel(answer, candidates, visible);
        if (spec is null) return null;
        var scope = visible.First(v => v.Dataset.Key == spec.Dataset).Scope;
        var ds2 = candidates.First(d => d.Key == spec.Dataset);
        var s = await settings.Get<ReportSettings>(ct);
        if (QueryCompiler.Errors(ds2, spec, scope, s.MaxRows).Count == 0) return spec;
        // drop what the model got wrong before giving up on it
        spec.Filters = null;
        spec.Sort = [];
        return QueryCompiler.Errors(ds2, spec, scope, s.MaxRows).Count == 0 ? spec : null;
    }

    private static string DescribeForModel(DatasetDef ds)
    {
        var sb = new StringBuilder($"- {ds.Key} «{ds.Label}»؛ فیلدها: ");
        sb.Append(string.Join("، ", ds.Fields.Where(f => !f.Sensitive).Select(f =>
        {
            var t = f.Type switch
            {
                FieldType.Number => "عدد" + (f.Unit is null ? "" : $" ({f.Unit})"),
                FieldType.Date => "تاریخ",
                FieldType.Bool => "بله/خیر",
                FieldType.Select or FieldType.Multi when f.Options is { Count: > 0 } => "گزینه‌ای: " + string.Join("، ", f.Options.Take(12).Select(o => $"{o.Value}={o.Label}")),
                FieldType.User => "کاربر",
                FieldType.Unit => "واحد سازمانی",
                _ => "متن",
            };
            return $"{f.Key} «{f.Label}» [{t}]";
        })));
        if (ds.DefaultTime is not null) sb.Append($"؛ تاریخ پیش‌فرض: {ds.DefaultTime}");
        return sb.ToString();
    }

    private static JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Distinct().Select(v => (JsonNode)v).ToArray()) };

    /// <summary>JSON schema of the model's answer, with the datasets and their (non-sensitive) fields as enums.</summary>
    public static JsonObject Schema(IReadOnlyList<DatasetDef> datasets)
    {
        var fields = datasets.SelectMany(d => d.Fields.Where(f => !f.Sensitive)).Select(f => f.Key).Distinct().ToList();
        var dates = datasets.SelectMany(d => d.Fields.Where(f => f.IsTime && !f.Sensitive)).Select(f => f.Key).Distinct().ToList();
        JsonObject Obj(JsonObject props, params string[] required) => new()
        {
            ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        };
        return Obj(new JsonObject
        {
            ["dataset"] = Enum(datasets.Select(d => d.Key)),
            ["measures"] = new JsonObject
            {
                ["type"] = "array", ["minItems"] = 0, ["maxItems"] = 4,
                ["items"] = Obj(new JsonObject
                {
                    ["agg"] = Enum(Aggregations.All.Append(Aggregations.Formula)), ["field"] = Enum(fields.Append("none")),
                    ["window"] = Enum(Aggregations.Windows.Append("none")),
                    // the measure's own condition (the rows it counts or sums), as the report's filters are written
                    ["filters"] = new JsonObject
                    {
                        ["type"] = "array", ["maxItems"] = 3,
                        ["items"] = Obj(new JsonObject { ["field"] = Enum(fields), ["op"] = Enum(Condition.Operators), ["value"] = new JsonObject() }, "field", "op"),
                    },
                    ["formula"] = new JsonObject { ["type"] = "string", ["maxLength"] = Formula.MaxLength },
                    ["format"] = Enum(Aggregations.FormulaFormats),
                }, "agg"),
            },
            // a list: the rows themselves, these columns
            ["list"] = new JsonObject { ["type"] = "boolean" },
            ["columns"] = new JsonObject { ["type"] = "array", ["maxItems"] = 12, ["items"] = Enum(fields) },
            ["sortField"] = Enum(fields.Append("none")),
            ["dimensions"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = 2,
                ["items"] = Obj(new JsonObject { ["field"] = Enum(fields), ["bucket"] = Enum(Buckets.All.Append("none")) }, "field"),
            },
            ["filters"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = 6,
                ["items"] = Obj(new JsonObject { ["field"] = Enum(fields), ["op"] = Enum(Condition.Operators), ["value"] = new JsonObject() }, "field", "op"),
            },
            ["timePreset"] = Enum(Periods.Presets.Where(p => p is not "custom" and not "last_n").Append("none")),
            ["lastN"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 3650 },
            ["lastUnit"] = Enum(["day", "week", "month", "year"]),
            ["jalaliYear"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1300, ["maximum"] = 1500 },
            ["jalaliMonth"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 12 },
            ["timeField"] = Enum(dates.Append("none")),
            ["sort"] = Enum(["desc", "asc", "none"]),
            ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 1000 },
            ["chart"] = Enum(ChartAdvisor.Types.Append("auto")),
            ["compare"] = Enum(["none", "previous_period", "previous_year"]),
        }, "dataset", "measures");
    }

    /// <summary>Spec from the model's JSON: unknown keys dropped, option labels mapped to values, invalid parts skipped.</summary>
    public static QuerySpec? FromModel(JsonNode? n, IReadOnlyList<DatasetDef> candidates, IReadOnlyList<(DatasetDef Dataset, Scope Scope)> visible)
    {
        if (n is not JsonObject o) return null;
        var ds = candidates.FirstOrDefault(d => d.Key == o.Str("dataset"));
        if (ds is null) return null;
        var scope = visible.First(v => v.Dataset.Key == ds.Key).Scope;
        FieldDef? F(string? key) => key is null or "none" ? null : ds.Field(key) is { Sensitive: false } f ? f : null;
        var spec = new QuerySpec { Dataset = ds.Key };
        // the model's rules on the dataset's rows: option labels mapped to values, rules on unknown, sensitive or unfilterable fields
        // and operators that cannot apply dropped
        JsonObject? Rules(JsonNode? items)
        {
            var rules = new JsonArray();
            foreach (var x in items as JsonArray ?? [])
            {
                var f = F(x.Str("field"));
                var op = x.Str("op");
                if (f is null || !f.Filterable || op is null || !Condition.Operators.Contains(op)) continue;
                var value = x?["value"]?.DeepClone();
                if (f.Options is { Count: > 0 } opts)
                {
                    JsonNode? Map(JsonNode? v)
                    {
                        var str = v is null ? null : ConditionEvaluator.Str(v);
                        if (str is null) return v;
                        var hit = opts.FirstOrDefault(p => p.Value == str) ?? opts.FirstOrDefault(p => PersianText.Normalize(p.Label) == PersianText.Normalize(str));
                        return hit is null ? v : JsonValue.Create(hit.Value);
                    }
                    value = value is JsonArray arr ? new JsonArray(arr.Select(Map).ToArray()) : Map(value);
                }
                if (op is "in" or "nin" && value is not JsonArray) value = new JsonArray(value);
                // «برچسب = قرارداد» on a list means «شامل قرارداد»; an operator that cannot apply is dropped
                if (QueryCompiler.FitToField(f, new JsonObject { ["field"] = f.Key, ["op"] = op, ["value"] = value }) is { } fitted) rules.Add(fitted);
            }
            return rules.Count > 0 ? new JsonObject { ["all"] = rules } : null;
        }
        foreach (var m in o["measures"] as JsonArray ?? [])
        {
            var agg = m.Str("agg") ?? "count";
            if (agg == Aggregations.Formula)
            {
                // parsed when the spec is checked (never SQL text); one that does not parse fails it, and the rules answer
                if (m.Str("formula") is { Length: > 0 } formula)
                    spec.Measures.Add(new MeasureSpec { Agg = agg, Formula = formula, Format = m.Str("format") is { } fm && Aggregations.FormulaFormats.Contains(fm) ? fm : "decimal" });
                continue;
            }
            var f = F(m.Str("field"));
            if (!Aggregations.All.Contains(agg)) continue;
            if (f is null && agg != "count") continue;
            if (f is not null && !Aggregations.For(f, QueryCompiler.Masked(f, scope)).Contains(agg)) continue;
            spec.Measures.Add(new MeasureSpec
            {
                Agg = agg, Field = agg == "count" && f?.Type != FieldType.Bool ? null : f?.Key, Filter = Rules(m?["filters"]),
                Window = m.Str("window") is { } w && Aggregations.Windows.Contains(w) && agg is "count" or "sum" ? w : null,
            });
        }
        if (spec.Measures.Count == 0) spec.Measures.Add(new MeasureSpec { Agg = "count" });
        foreach (var d in o["dimensions"] as JsonArray ?? [])
        {
            var f = F(d.Str("field"));
            if (f is null || spec.Dimensions.Any(x => x.Field == f.Key)) continue;
            var bucket = d.Str("bucket") is { } bk && bk != "none" && Buckets.All.Contains(bk) ? bk : null;
            if (f.IsTime) bucket ??= "jalali_month";
            else bucket = null;
            if (!f.Dimension && bucket is null) continue;
            spec.Dimensions.Add(new DimensionSpec { Field = f.Key, Bucket = bucket });
        }
        spec.Filters = Rules(o["filters"]);
        var tf = o.Str("timeField") is { } tfk && tfk != "none" && F(tfk) is { IsTime: true } tff ? tff.Key : null;
        TimeRangeSpec? tr = null;
        if (o["jalaliYear"] is JsonValue jyv && jyv.TryGetValue<int>(out var jy))
            tr = new TimeRangeSpec { JalaliYear = jy, JalaliMonth = o["jalaliMonth"] is JsonValue jmv && jmv.TryGetValue<int>(out var jm) ? jm : null };
        else if (o["lastN"] is JsonValue lnv && lnv.TryGetValue<int>(out var ln))
            tr = new TimeRangeSpec { Preset = "last_n", Last = ln, Unit = o.Str("lastUnit") ?? "day" };
        else if (o.Str("timePreset") is { } tp && tp != "none" && Periods.Presets.Contains(tp))
            tr = new TimeRangeSpec { Preset = tp };
        if (tr is not null)
        {
            if (tf is not null && tf != ds.DefaultTime) tr.Field = tf;
            spec.TimeRange = tr;
        }
        var sort = o.Str("sort");
        if (spec.Dimensions.Count > 0 && sort is "asc" or "desc") spec.Sort = [new SortSpec { By = "m0", Dir = sort }];
        if (o["limit"] is JsonValue lv && lv.TryGetValue<int>(out var limit) && limit > 0 && spec.Dimensions.Count > 0) spec.Limit = Math.Min(limit, 1000);
        if (o.Str("chart") is { } chart && ChartAdvisor.Types.Contains(chart)) spec.Chart = chart;
        if (o.Str("compare") is "previous_period" or "previous_year" && spec.TimeRange is not null) spec.Compare = o.Str("compare");
        if (o["list"] is JsonValue lv0 && lv0.TryGetValue<bool>(out var list) && list) ToList(spec, o, ds, F);
        return spec;
    }

    /// <summary>The model's list: its columns (the dataset's own when it names none) with the filters and period it read, ordered by
    /// its sort field.</summary>
    private static void ToList(QuerySpec spec, JsonObject o, DatasetDef ds, Func<string?, FieldDef?> field)
    {
        var columns = new List<DimensionSpec>();
        void Col(FieldDef? f)
        {
            if (f is not null && columns.Count < QueryCompiler.MaxColumns && columns.All(c => c.Field != f.Key)) columns.Add(new DimensionSpec { Field = f.Key });
        }
        foreach (var c in o["columns"] as JsonArray ?? []) Col(field(c is JsonValue v && v.TryGetValue<string>(out var k) ? k : null));
        if (columns.Count == 0) foreach (var k in Catalog.ListFields(ds)) Col(ds.Field(k));
        spec.Measures.Clear();
        spec.Dimensions = columns;
        spec.Sort = [];
        if (field(o.Str("sortField")) is { } by)
        {
            Col(by);
            if (columns.Any(c => c.Field == by.Key)) spec.Sort = [new SortSpec { By = by.Key, Dir = o.Str("sort") == "asc" ? "asc" : "desc" }];
        }
        spec.Limit = o["limit"] is JsonValue lv && lv.TryGetValue<int>(out var limit) && limit > 0 ? Math.Min(limit, 1000) : null;
        spec.Compare = null;
        spec.Others = false;
        spec.Chart = "table";
    }

    // ------------------------------------------------------------------------------------------ descriptions
    private static readonly Dictionary<string, string> OpWords = new()
    {
        ["ne"] = "غیر از", ["gt"] = "بیشتر از", ["gte"] = "دست‌کم", ["lt"] = "کمتر از", ["lte"] = "حداکثر", ["contains"] = "شامل", ["ncontains"] = "بدون",
        ["startsWith"] = "شروع با", ["endsWith"] = "پایان با", ["nin"] = "به‌جز", ["between"] = "بین",
    };

    /// <summary>How a spec reads in Persian: «تعداد پرونده به تفکیک واحد · امسال (۱۴۰۵) · وضعیت: در جریان · ۱۰ مورد اول».</summary>
    public static string Describe(DatasetDef ds, QuerySpec spec, IReadOnlyDictionary<string, string>? valueLabels = null)
    {
        var parts = new List<string>();
        // the measures a formula reads are columns of its table; the question is the formula
        var read = QueryCompiler.Formulas(spec).Values.SelectMany(Formula.Refs).ToHashSet();
        var told = spec.Measures.Where((_, j) => !read.Contains(j)).ToList();
        var head = spec.Measures.Count == 0
            ? $"فهرست {ds.Label}"
            : string.Join(" و ", (told.Count > 0 ? told : spec.Measures).Select(m => QueryCompiler.MeasureLabel(ds, ds.Field(m.Field), m, spec: spec)));
        if (spec.Measures.Count > 0 && !head.Contains(ds.Noun)) head += $" ({ds.Label})";
        var dims = spec.Dimensions.Select(d => ds.Field(d.Field) is { } f ? d.Bucket is null ? f.Label : Buckets.Name(d.Bucket) : d.Field).ToList();
        if (dims.Count > 0) head += (spec.Measures.Count == 0 ? " با ستون‌های " : " به تفکیک ") + string.Join(" و ", dims);
        parts.Add(head);
        if (Periods.Resolve(spec.TimeRange, DateTime.UtcNow) is { } p)
        {
            var tf = spec.TimeRange?.Field is { } k && k != ds.DefaultTime && ds.Field(k) is { } tff ? $" (بر اساس {tff.Label})" : "";
            parts.Add(p.Label + tf);
        }
        foreach (var leaf in Leaves(spec.Filters))
            if (LeafText(ds, leaf, valueLabels) is { } text) parts.Add(text);
        // the groups listed: those whose measures meet a condition
        if (!Condition.IsEmpty(spec.Having) && ConditionText(ds, spec.Having, valueLabels, spec) is { Length: > 0 } having) parts.Add("فقط " + having);
        // the RQL text as written (it is parsed for each person who runs the report)
        if (spec.Rql?.Trim() is { Length: > 0 } rql) parts.Add("جستجو: " + (rql.Length > 200 ? rql[..200] + "…" : rql));
        if (spec.Limit is { } n && spec.Dimensions.Count > 0)
            parts.Add($"{Periods.Fa(n)} مورد {(spec.Sort.FirstOrDefault()?.Dir == "asc" ? "آخر" : "اول")}");
        if (spec.Compare is not null) parts.Add(spec.Compare == "previous_year" ? "در مقایسه با سال قبل" : "در مقایسه با دورهٔ قبل");
        if (spec.Chart is { } chart) parts.Add("نمودار " + ChartAdvisor.Name(chart));
        return string.Join(" · ", parts);
    }

    /// <summary>One rule of a condition in Persian («نتیجه بررسی: تأیید شده», «مبلغ وام بیشتر از ۱ میلیارد ریال»); of a condition on
    /// measures (<paramref name="spec"/>'s, the rule's field a measure key), the measure's label. Null for a field that is not there.</summary>
    public static string? LeafText(DatasetDef ds, JsonObject leaf, IReadOnlyDictionary<string, string>? valueLabels = null, QuerySpec? spec = null)
    {
        var key = leaf.Str("field");
        var f = ds.Field(key);
        string label;
        string? format = null, unit = null;
        if (spec is not null && QueryCompiler.MeasureIndex(spec, key) is int j)
        {
            var m = spec.Measures[j];
            var mf = ds.Field(m.Field);
            label = QueryCompiler.MeasureLabel(ds, mf, m, spec: spec);
            (format, unit) = m.IsFormula ? (m.Format ?? "decimal", null) : m.Window == "percent_of_total" ? ("percent", null) : (mf?.Format, mf?.Unit);
            if (m.Agg is "count" or "count_distinct" && m.Window is null) (format, unit) = ("integer", null);
            f = null;
        }
        else if (f is null) return null;
        else label = f.Label;
        var op = leaf.Str("op") ?? "eq";
        string Val(JsonNode? v)
        {
            var s = v is null ? "" : ConditionEvaluator.Str(v);
            if (f is null) return ConditionEvaluator.Num(v) is { } mv ? Fmt.Value((double)mv, format, unit) : PersianText.ToPersianDigits(s);
            if (valueLabels?.TryGetValue(f.Key + "\u001f" + s, out var l) == true) return l;
            if (f.OptionLabel(s) is { } ol) return ol;
            if (f.Type == FieldType.Bool) return s == "true" ? "بله" : "خیر";
            if (ConditionEvaluator.Num(v) is { } num && f.IsNumeric) return Fmt.Value((double)num, f.Format, f.Unit);
            return PersianText.ToPersianDigits(s);
        }
        return op switch
        {
            "eq" => $"{label}: {Val(leaf["value"])}",
            "in" => $"{label}: {string.Join(" یا ", (leaf["value"] as JsonArray ?? []).Select(Val))}",
            "nin" => $"{label}: به‌جز {string.Join(" و ", (leaf["value"] as JsonArray ?? []).Select(Val))}",
            "between" when leaf["value"] is JsonArray { Count: 2 } bw => $"{label} بین {Val(bw[0])} و {Val(bw[1])}",
            "isMe" => $"{label}: من",
            "inMyUnit" => $"{label}: واحد من",
            "inMyUnitTree" => $"{label}: واحد من و زیرمجموعه",
            "inMyGroups" => $"{label}: گروه‌های من",
            "withinLastDays" => $"{label} در {PersianText.ToPersianDigits(ConditionEvaluator.Str(leaf["value"]))} روز اخیر",
            "olderThanDays" => $"{label} قدیمی‌تر از {PersianText.ToPersianDigits(ConditionEvaluator.Str(leaf["value"]))} روز",
            "empty" => $"{label}: خالی",
            "notEmpty" => $"{label}: دارای مقدار",
            _ => $"{label} {OpWords.GetValueOrDefault(op, op)} {Val(leaf["value"])}",
        };
    }

    /// <summary>A condition in Persian: its rules joined by «و» (all of them) or «یا» (any of them), «نه …» for a negation.</summary>
    public static string ConditionText(DatasetDef ds, JsonNode? cond, IReadOnlyDictionary<string, string>? valueLabels = null, QuerySpec? spec = null)
    {
        string? Go(JsonNode? c)
        {
            if (c is not JsonObject o) return null;
            if (o["all"] is JsonArray all) return Join(all, " و ");
            if (o["any"] is JsonArray any) return Join(any, " یا ");
            if (o.ContainsKey("not")) return Go(o["not"]) is { } inner ? $"نه ({inner})" : null;
            return o.ContainsKey("field") ? LeafText(ds, o, valueLabels, spec) : null;
        }
        string? Join(JsonArray items, string sep)
        {
            var parts = items.Select(x => x is JsonObject io && (io["all"] is JsonArray || io["any"] is JsonArray) && Go(x) is { } inner ? $"({inner})" : Go(x))
                .OfType<string>().ToList();
            return parts.Count == 0 ? null : string.Join(sep, parts);
        }
        return Go(cond) ?? "";
    }

    private static IEnumerable<JsonObject> Leaves(JsonNode? c)
    {
        if (c is not JsonObject o) yield break;
        if (o["all"] is JsonArray all)
        {
            foreach (var x in all)
                foreach (var l in Leaves(x)) yield return l;
            yield break;
        }
        if (o.ContainsKey("field")) yield return o;
    }

    /// <summary>Example questions built from the catalogue the person sees.</summary>
    public static List<string> Examples(IReadOnlyList<DatasetDef> datasets)
    {
        var list = new List<string>();
        foreach (var ds in datasets)
        {
            switch (ds.Key)
            {
                case "instances":
                    list.Add("تعداد پرونده‌ها به تفکیک وضعیت");
                    list.Add("روند ماهانهٔ پرونده‌های امسال");
                    break;
                case "tasks":
                    list.Add("۱۰ همکار با بیشترین کار باز");
                    list.Add("درصد انجام به‌موقع کارها در ماه جاری");
                    list.Add("کارهای معوق به تفکیک واحد");
                    break;
                case "documents":
                    list.Add("تعداد اسناد به تفکیک کتابخانه");
                    break;
                default:
                    if (ds.Group != "form") break;
                    var choice = ds.Fields.FirstOrDefault(f => f.Type == FieldType.Select && !f.Key.StartsWith('_') && f.Key != "status");
                    var amount = ds.Field(ds.DefaultMeasureField);
                    list.Add(choice is not null ? $"تعداد {ds.Noun} به تفکیک {choice.Label}" : $"تعداد {ds.Noun} ماهانه امسال");
                    if (amount is not null) list.Add($"مجموع {amount.Label} {ds.Noun} در ۶ ماه اخیر به تفکیک ماه");
                    break;
            }
            if (list.Count >= 8) break;
        }
        return list.Distinct().Take(8).ToList();
    }
}
