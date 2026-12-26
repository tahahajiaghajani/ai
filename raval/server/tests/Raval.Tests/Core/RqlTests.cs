using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Conditions;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// RQL (Core/Conditions/Rql.cs) against the shared cases in rql-cases.json — the web parser (web/src/lib/rql.ts) runs
/// the same file in rql.test.ts, so both give identical conditions, sorts, errors and texts. The compiled conditions of
/// the cases are also run through ConditionEvaluator and ConditionSql against the sample records: both select exactly
/// the records the case lists.
/// </summary>
public class RqlTests(TestDb db) : IClassFixture<TestDb>
{
    // ------------------------------------------------------------------ the shared file

    private static readonly Lazy<JsonObject> File = new(() => JsonNode.Parse(System.IO.File.ReadAllText(Locate()))!.AsObject());

    private static string Locate([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "rql-cases.json");
        if (System.IO.File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Core", "rql-cases.json");
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && System.IO.File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("rql-cases.json not found");
    }

    private static DateTime Now => DateTime.Parse(File.Value["now"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    /// <summary>"Now" of a case: its own (e.g. in a summer of daylight saving) or the file's.</summary>
    private static DateTime NowOf(JsonObject c) =>
        c["now"] is { } now ? DateTime.Parse(now.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) : Now;

    private static IReadOnlyList<RqlField> Fields(string set) => File.Value["fieldSets"]![set]!.AsArray().Select(f => new RqlField(
        f!["key"]!.GetValue<string>(), f["label"]!.GetValue<string>(), f["type"]!.GetValue<string>(),
        f["options"] is JsonArray o ? o.Select(x => new RqlOption(x!["value"]!.GetValue<string>(), x["label"]!.GetValue<string>())).ToList() : null,
        f["filterable"]?.GetValue<bool>() ?? true)).ToList();

    private static JsonObject Case(string name) => File.Value["cases"]!.AsArray().Select(c => c!.AsObject()).Single(c => c["name"]!.GetValue<string>() == name);

    public static TheoryData<string> ParseCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in File.Value["cases"]!.AsArray()) if (c!["text"] is not null) data.Add(c["name"]!.GetValue<string>());
        return data;
    }

    public static TheoryData<string> FormatCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in File.Value["cases"]!.AsArray()) if (c!["formatCondition"] is not null) data.Add(c["name"]!.GetValue<string>());
        return data;
    }

    public static TheoryData<string> MatchCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in File.Value["cases"]!.AsArray()) if (c!["matches"] is not null) data.Add(c["name"]!.GetValue<string>());
        return data;
    }

    /// <summary>JSON with object keys sorted and numbers written canonically (12.50 = 12.5).</summary>
    private static string Canon(JsonNode? n) => n switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canon(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canon)) + "]",
        JsonValue v when v.GetValueKind() == JsonValueKind.Number =>
            decimal.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture).ToString("0.############################", CultureInfo.InvariantCulture),
        _ => n.ToJsonString(),
    };

    private static RqlResult ParseCase(JsonObject c) =>
        Rql.Parse(c["text"]!.GetValue<string>(), Fields(c["fields"]?.GetValue<string>() ?? "loan"), new RqlOptions { NowUtc = NowOf(c) });

    // ------------------------------------------------------------------ parser, compiler and formatter

    [Fact]
    public void TheFileHasEnoughCases() => Assert.True(File.Value["cases"]!.AsArray().Count >= 60);

    [Theory]
    [MemberData(nameof(ParseCases))]
    public void ParsesLikeTheSharedCase(string name)
    {
        var c = Case(name);
        var r = ParseCase(c);
        Assert.Equal(Canon(c["condition"]), Canon(r.Condition));
        Assert.Equal(Canon(c["sort"]), Canon(new JsonArray(r.Sort.Select(s => (JsonNode)new JsonObject { ["field"] = s.Field, ["dir"] = s.Dir }).ToArray())));
        Assert.Equal(Canon(c["errors"]), Canon(new JsonArray(r.Errors.Select(e => (JsonNode)new JsonObject { ["message"] = e.Message, ["start"] = e.Start, ["end"] = e.End }).ToArray())));
        Assert.Equal(Canon(c["names"] ?? new JsonArray()),
            Canon(new JsonArray(r.Names.Select(x => (JsonNode)new JsonObject { ["kind"] = x.Kind, ["text"] = x.Text, ["start"] = x.Start, ["end"] = x.End }).ToArray())));
        Assert.Equal(c["persian"]?.GetValue<bool>() ?? false, r.Persian);
        if (c["format"] is not null)
        {
            var fields = Fields(c["fields"]?.GetValue<string>() ?? "loan");
            Assert.Equal(c["format"]!.GetValue<string>(), Rql.Format(r.Condition, r.Sort, fields));
            Assert.Equal(c["formatFa"]!.GetValue<string>(), Rql.Format(r.Condition, r.Sort, fields, new RqlFormatOptions { Persian = true }));
        }
    }

    /// <summary>The text of a condition reads back as the same condition and sort (English and Persian keywords, labels or keys).</summary>
    [Theory]
    [MemberData(nameof(ParseCases))]
    public void FormatReadsBackAsTheSameCondition(string name)
    {
        var c = Case(name);
        var r = ParseCase(c);
        if (!r.Ok) return;
        var fields = Fields(c["fields"]?.GetValue<string>() ?? "loan");
        foreach (var options in new[] { new RqlFormatOptions(), new RqlFormatOptions { Persian = true }, new RqlFormatOptions { UseKeys = true } })
        {
            var text = Rql.Format(r.Condition, r.Sort, fields, options);
            var back = Rql.Parse(text, fields, new RqlOptions { NowUtc = NowOf(c) });
            Assert.True(back.Ok, $"{text}: {string.Join(" ", back.Errors.Select(e => e.Message))}");
            Assert.Equal(Canon(r.Condition), Canon(back.Condition));
            Assert.Equal(r.Sort, back.Sort);
        }
    }

    [Theory]
    [MemberData(nameof(FormatCases))]
    public void FormatsConditionsOfTheConditionBuilder(string name)
    {
        var c = Case(name);
        var fields = Fields(c["fields"]?.GetValue<string>() ?? "loan");
        var sort = c["formatSort"] is JsonArray s ? s.Select(x => new RqlSort(x!["field"]!.GetValue<string>(), x["dir"]!.GetValue<string>())).ToList() : null;
        Assert.Equal(c["format"]!.GetValue<string>(), Rql.Format(c["formatCondition"], sort, fields));
        Assert.Equal(c["formatFa"]!.GetValue<string>(), Rql.Format(c["formatCondition"], sort, fields, new RqlFormatOptions { Persian = true }));
        Assert.Equal(c["formatKeys"]!.GetValue<string>(), Rql.Format(c["formatCondition"], sort, fields, new RqlFormatOptions { UseKeys = true }));
    }

    /// <summary>Texts of ConditionBuilder conditions read back as the same condition: stars of the value itself, user.id.</summary>
    [Theory]
    [InlineData("""{"field":"fullName","op":"contains","value":"*VIP"}""")]
    [InlineData("""{"field":"fullName","op":"startsWith","value":"*"}""")]
    [InlineData("""{"field":"fullName","op":"endsWith","value":"x*"}""")]
    [InlineData("""{"field":"fullName","op":"startsWith","value":"**a\\*"}""")]
    [InlineData("""{"field":"fullName","op":"ncontains","value":"*"}""")]
    [InlineData("""{"field":"fullName","op":"contains","ref":"user.id"}""")]
    [InlineData("""{"field":"dueDate","op":"gte","value":"1753-02-16"}""")]
    public void TextsOfConditionBuilderConditionsReadBack(string json)
    {
        var fields = Fields("loan");
        var condition = JsonNode.Parse(json);
        foreach (var options in new[] { new RqlFormatOptions(), new RqlFormatOptions { Persian = true } })
        {
            var text = Rql.Format(condition, null, fields, options);
            var back = Rql.Parse(text, fields, new RqlOptions { NowUtc = Now });
            Assert.True(back.Ok, $"«{text}»: {string.Join(" | ", back.Errors.Select(e => e.Message))}");
            Assert.Equal(Canon(condition), Canon(back.Condition));
        }
    }

    [Fact]
    public void PersianAndEnglishAcceptanceQueriesGiveTheSameCondition()
    {
        var fa = ParseCase(Case("acceptance: Persian keywords, labels, option labels, thousands separators"));
        var en = ParseCase(Case("acceptance: the same query with English keywords and keys"));
        Assert.True(fa.Ok && en.Ok);
        Assert.Equal(Canon(fa.Condition), Canon(en.Condition));
        Assert.Equal(fa.Sort, en.Sort);
        Assert.Equal([new RqlSort("amount", "desc")], fa.Sort);
    }

    [Fact]
    public void MisspelledFieldIsReportedAtItsPositionInPersian()
    {
        var r = Rql.Parse("شعبه = «تهران» و مبلع > 5", Fields("loan"));
        var e = Assert.Single(r.Errors);
        Assert.Equal("فیلد «مبلع» شناخته نیست؛ منظورتان «مبلغ» است؟", e.Message);
        Assert.Equal((17, 21), (e.Start, e.End));
        Assert.Null(r.Condition);
    }

    [Fact]
    public void LongTextsAreRefused()
    {
        var r = Rql.Parse(new string('a', Rql.MaxLength + 1), Fields("loan"));
        Assert.Equal("عبارت جستجو بیش از حد طولانی است.", Assert.Single(r.Errors).Message);
    }

    [Fact]
    public void NamesAreResolvedThroughTheCallback()
    {
        var fields = Fields("loan");
        var ok = Rql.Parse("ثبت‌کننده = «مریم احمدی» AND گروه = «اعتبارات»", fields, new RqlOptions
        {
            ResolveName = (kind, text) => kind == "user" ? ("22222222-2222-2222-2222-222222222222", null) : (null, $"گروه «{text}» پیدا نشد."),
        });
        Assert.Equal("گروه «اعتبارات» پیدا نشد.", Assert.Single(ok.Errors).Message);
        var good = Rql.Parse("ثبت‌کننده = «مریم احمدی»", fields, new RqlOptions { ResolveName = (_, _) => ("22222222-2222-2222-2222-222222222222", null) });
        Assert.Equal("""{"field":"$createdBy","op":"eq","value":"22222222-2222-2222-2222-222222222222"}""", good.Condition!.ToJsonString());
        Assert.Equal("ثبت‌کننده = «مریم»", Rql.Format(good.Condition, good.Sort, fields, new RqlFormatOptions { NameOf = (_, _) => "مریم" }));
    }

    [Fact]
    public void JalaliCalendarAgreesWithTheWebAlgorithmAroundLeapYears()
    {
        // Nowruz and Esfand 30 of leap years (1399, 1403, 1408) — web/src/lib/jalali.ts gives the same days
        var fields = Fields("loan");
        foreach (var (jalali, iso) in new[]
                 {
                     ("1399/12/30", "2021-03-20"), ("1400/01/01", "2021-03-21"), ("1403/12/30", "2025-03-20"), ("1404/01/01", "2025-03-21"),
                     ("1405/12/29", "2027-03-20"), ("1406/01/01", "2027-03-21"), ("1408/12/30", "2030-03-20"), ("1409/01/01", "2030-03-21"),
                 })
            Assert.Equal(iso, Rql.Parse($"dueDate = {jalali}", fields).Condition!["value"]!.GetValue<string>());
        Assert.NotEmpty(Rql.Parse("dueDate = 1405/12/30", fields).Errors);
    }

    /// <summary>
    /// A Jalali day of a date-time field is the Tehran day SQL core.jalali_date and the server's Jalali give an instant — in
    /// the summers of daylight saving before 1401 too (+04:30), on the day whose midnight the clocks skipped and on the day an
    /// hour longer.
    /// </summary>
    [DbFact]
    public async Task ADayIsTheTehranDayOfSqlAndOfTheServerJalali()
    {
        var fields = Fields("loan");
        await using var conn = await db.Db.OpenAsync();
        foreach (var text in new[]
                 {
                     "2021-06-01T19:45:00Z", "2021-06-01T19:15:00Z", "2021-03-21T20:45:00Z", "2021-03-21T20:15:00Z", "2021-09-21T19:15:00Z",
                     "2021-09-21T20:15:00Z", "2021-09-21T20:45:00Z", "2010-08-15T20:00:00Z", "1999-07-01T19:40:00Z", "2026-12-01T08:00:00Z",
                 })
        {
            var at = DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var sqlDay = await conn.ExecuteScalarAsync<string>("select core.jalali_date(@at)", new { at });
            Assert.Equal(sqlDay!.Replace('-', '/'), Jalali.Format(at));
            var record = new JsonObject { ["signedAt"] = text };
            foreach (var (op, selects) in new[] { ("=", true), (">=", true), ("<=", true), ("<", false), (">", false), ("!=", false) })
            {
                var r = Rql.Parse($"signedAt {op} {sqlDay}", fields);
                Assert.True(ConditionEvaluator.Evaluate(r.Condition, k => record[k], new ConditionContext()) == selects,
                    $"{text} is {sqlDay} for SQL and Jalali.Format; RQL «signedAt {op} {sqlDay}» gives {r.Condition?.ToJsonString()}");
            }
        }
    }

    // ------------------------------------------------------------------ evaluation: memory and SQL agree

    private static ConditionContext Context(JsonObject? of = null)
    {
        var c = File.Value["context"]!.AsObject();
        return new ConditionContext
        {
            UserId = Guid.Parse(c["userId"]!.GetValue<string>()),
            Username = c["username"]!.GetValue<string>(),
            OrgUnitId = Guid.Parse(c["orgUnitId"]!.GetValue<string>()),
            Groups = c["groups"]!.AsArray().Select(g => Guid.Parse(g!.GetValue<string>())).ToArray(),
            Attributes = (JsonObject)c["attributes"]!.DeepClone(),
            NowUtc = of is null ? Now : NowOf(of),
        };
    }

    /// <summary>The records a case is matched against: its own set (recordSets) or the file's.</summary>
    private static List<JsonObject> Records(JsonObject c) =>
        (c["records"] is { } set ? File.Value["recordSets"]![set.GetValue<string>()]! : File.Value["records"]!).AsArray()
        .Select(r => (JsonObject)r!.DeepClone()).ToList();

    /// <summary>A record's value as RecordSecurity.FieldSql reads it: principals by id, lookups by value, system columns as they are.</summary>
    private static JsonNode? Value(JsonObject record, string key)
    {
        var v = record[key];
        if (key.StartsWith('$')) return v;
        var f = Fields("loan").FirstOrDefault(x => x.Key == key);
        return f?.Type switch
        {
            "user" or "group" or "orgUnit" => v is JsonObject o ? o["id"] : v,
            "users" => v is JsonArray a ? new JsonArray(a.Select(x => x is JsonObject xo ? xo["id"]?.DeepClone() : x?.DeepClone()).ToArray()) : v,
            _ => v,
        };
    }

    private static (string Sql, FieldKind Kind)? Column(string key)
    {
        if (SystemFields.ByKey.TryGetValue(key, out var s)) return (ConditionSql.JsonField("t.data", key, s.Kind), s.Kind);
        var f = Fields("loan").FirstOrDefault(x => x.Key == key);
        return f is null ? null : RecordSecurity.FieldSql(new FieldDef { Key = f.Key, Type = f.Type }, "t.data");
    }

    [Theory]
    [MemberData(nameof(MatchCases))]
    public void EvaluatorSelectsTheListedRecords(string name)
    {
        var c = Case(name);
        var cond = ParseCase(c).Condition;
        var ctx = Context(c);
        var got = Records(c).Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(cond, k => Value(x.r, k), ctx)).Select(x => x.i).ToList();
        Assert.Equal(c["matches"]!.AsArray().Select(x => x!.GetValue<int>()).ToList(), got);
    }

    [DbTheory]
    [MemberData(nameof(MatchCases))]
    public async Task SqlSelectsTheSameRecords(string name)
    {
        var c = Case(name);
        if (c["parity"]?.GetValue<bool>() == false) return;
        var cond = ParseCase(c).Condition;
        var args = new DynamicParameters();
        var where = new ConditionSql(Column, Context(c), args).Compile(cond);
        args.Add("rows", Records(c).Select(r => r.ToJsonString()).ToArray());
        await using var conn = await db.Db.OpenAsync();
        var got = (await conn.QueryAsync<int>($"select (t.i - 1)::int from unnest(@rows::jsonb[]) with ordinality as t(data, i) where {where} order by 1", args)).ToList();
        Assert.Equal(c["matches"]!.AsArray().Select(x => x!.GetValue<int>()).ToList(), got);
    }
}

/// <summary>The parse's time, measured alone (<see cref="Timed"/>): beside the suite's CPU-bound tests it measures the machine.</summary>
[Collection(Timed.Name)]
public class RqlParseTimeTests
{
    /// <summary>A long text of misspelt names on a form of 400 fields: 20 errors, then the text is read no further, and the
    /// «did you mean» search stays cheap (it took close to a second before).</summary>
    [Fact]
    public void ManyErrorsStopTheParseEarly()
    {
        var fields = Enumerable.Range(0, 400).Select(i => new RqlField($"field_{i:000}", $"برچسب نسبتاً بلند فیلد شمارهٔ {i:000}", "text")).ToList();
        var sb = new System.Text.StringBuilder();
        while (sb.Length < 3950) sb.Append("برچسب_نسبتا_بلندی_که_نیست = 1 AND ");
        var text = sb.ToString()[..Math.Min(3990, sb.Length)].TrimEnd(' ', 'A', 'N', 'D');
        Rql.Parse(text, fields);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = Rql.Parse(text, fields);
        watch.Stop();
        Assert.Equal(20, r.Errors.Count);
        Assert.Equal("فیلد «برچسب_نسبتا_بلندی_که_نیست» شناخته نیست.", r.Errors[0].Message);
        Assert.True(watch.ElapsedMilliseconds < 400, $"{watch.ElapsedMilliseconds} ms");
    }
}
