using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Conditions;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// Dates in conditions: Jalali dates (Latin or Persian digits) as people type them in the condition builder's text boxes,
/// decision-table cells and row filters, against the ISO dates and instants fields store. ۱۴۰۴/۰۷/۰۱ is 2025-09-23; its
/// Tehran day runs from 2025-09-22T20:30Z to 2025-09-23T20:30Z.
/// </summary>
public class ConditionDateTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly ConditionContext Ctx = new() { UserId = Guid.NewGuid() };

    private static JsonNode Leaf(string field, string op, JsonNode? value) => new JsonObject { ["field"] = field, ["op"] = op, ["value"] = value };

    private static DateTime Utc(string iso) => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    /// <summary>The rows a condition selects in SQL, numbered from 0.</summary>
    private async Task<List<int>> SqlMatches(JsonNode cond, Func<string, (string Sql, FieldKind Kind)?> resolve, string from, object rows, ConditionContext? ctx = null)
    {
        var args = new DynamicParameters();
        var where = new ConditionSql(resolve, ctx ?? Ctx, args).Compile(cond);
        args.Add("rows", rows);
        await using var c = await db.Db.OpenAsync();
        return (await c.QueryAsync<int>($"select (n - 1)::int {from} where {where} order by 1", args)).ToList();
    }

    // ------------------------------------------------------------------------------- Latin-digit Jalali dates

    /// <summary>1404/07/01 with Latin digits (as RQL, the timer field and the docs write dates) is the Jalali day, not the
    /// Gregorian year 1404: .NET's parser accepts yyyy/MM/dd, so it must not see a Jalali year first.</summary>
    [Theory]
    [InlineData("1404/07/01", "2025-09-22T20:30:00Z")]
    [InlineData("1404-07-01", "2025-09-22T20:30:00Z")]
    [InlineData("1404/7/1", "2025-09-22T20:30:00Z")]
    [InlineData("۱۴۰۴/۰۷/۰۱", "2025-09-22T20:30:00Z")]
    [InlineData(" 1404/07/01 ", "2025-09-22T20:30:00Z")]
    [InlineData("1404/07/01 08:30", "2025-09-23T05:00:00Z")]
    [InlineData("2025-09-23", "2025-09-23T00:00:00Z")]
    [InlineData("2025-09-23T05:00:00Z", "2025-09-23T05:00:00Z")]
    public void AJalaliYearIsReadAsJalali(string text, string utc)
    {
        var d = ConditionEvaluator.AsDate(JsonValue.Create(text));
        Assert.True(d == Utc(utc), $"AsDate(\"{text}\") = {d:O}, expected {utc}");
    }

    [Theory]
    [InlineData("1404/13/01")]
    [InlineData("1404/07/32")]
    [InlineData("1500")]
    [InlineData("1404")]
    public void TextThatIsNoJalaliDateIsNoDate(string text) => Assert.Null(ConditionEvaluator.AsDate(JsonValue.Create(text)));

    /// <summary>A record row filter or a records/report filter on a date field (ConditionSql, Date kind) with 1404/07/01
    /// selected every record: the bound literal was 1404-07-01 of the Gregorian calendar.</summary>
    [DbFact]
    public async Task ASqlDateFilterWithALatinDigitJalaliDate()
    {
        var f = new FieldDef { Key = "due", Type = "date", Label = "سررسید" };
        JsonObject[] records = [new() { ["due"] = "2025-08-01" }, new() { ["due"] = "2025-10-15" }];
        var cond = Leaf("due", "gte", "1404/07/01");
        var sql = await SqlMatches(cond, k => k == "due" ? RecordSecurity.FieldSql(f, "t.data") : null,
            "from unnest(@rows::jsonb[]) with ordinality as t(data, n)", records.Select(r => r.ToJsonString()).ToArray());
        Assert.Equal([1], sql);
    }
}
