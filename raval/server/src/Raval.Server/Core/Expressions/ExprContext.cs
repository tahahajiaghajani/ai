using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Persian;

namespace Raval.Core.Expressions;

/// <summary>
/// Who and when a form expression runs for: the variables <c>$me</c> (the person: <c>{type: "user", id, name, username,
/// title}</c>), <c>$myUnit</c> (their org unit: <c>{type: "org_unit", id, name, code}</c>), <c>$myRoles</c> (the codes of the
/// business roles they hold now, in any unit) and <c>$today</c> (Tehran's date, yyyy-mm-dd). The server fills them for the
/// person a record is saved, validated or created for (<see cref="Load"/>) and decides with them; the browser gets the
/// same values (GET /api/forms/context) and only previews with them. The helpers currentUser(), currentUnit(),
/// hasRole(code…), today() and age(date) read them (<see cref="ExpressionEngine"/> ↔ web/src/lib/expr.ts). Without a person
/// (system work) they are null, null, [] and today.
/// </summary>
public sealed record ExprContext(JsonObject? Me, JsonObject? MyUnit, IReadOnlyList<string> MyRoles, string Today)
{
    public const string MeVar = "$me";
    public const string UnitVar = "$myUnit";
    public const string RolesVar = "$myRoles";
    public const string TodayVar = "$today";

    /// <summary>Every context variable, in the order the designer lists them.</summary>
    public static readonly string[] Variables = [MeVar, UnitVar, RolesVar, TodayVar];

    /// <summary>The variables that are about the person (their values need <see cref="Load"/>; $today does not).</summary>
    public static readonly HashSet<string> PersonVariables = [MeVar, UnitVar, RolesVar];

    /// <summary>The context variable each helper reads (passed to the sandbox when an expression calls it).</summary>
    public static readonly IReadOnlyDictionary<string, string> Reads = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["currentUser"] = MeVar, ["currentUnit"] = UnitVar, ["hasRole"] = RolesVar, ["today"] = TodayVar, ["age"] = TodayVar,
    };

    /// <summary>Tehran's date of an instant (yyyy-mm-dd, invariant digits).</summary>
    public static string TodayText(DateTime utc) => Jalali.ToTehran(utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>No person: what system work (service tasks, automation as the system) and calls without a context read.</summary>
    public static ExprContext Anonymous() => new(null, null, [], TodayText(DateTime.UtcNow));

    /// <summary>Puts the variables into an expression scope.</summary>
    public void AddTo(JsonObject scope)
    {
        scope[MeVar] = Me?.DeepClone();
        scope[UnitVar] = MyUnit?.DeepClone();
        scope[RolesVar] = new JsonArray([.. MyRoles.Select(r => (JsonNode?)JsonValue.Create(r))]);
        scope[TodayVar] = Today;
    }

    /// <summary>The context as the browser receives it (keys are the variable names).</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        AddTo(o);
        return o;
    }

    /// <summary>
    /// The context of <paramref name="who"/> now, read from the directory on <paramref name="c"/> (inside the caller's
    /// transaction when it passes one): their name, username and title, their org unit and the roles they hold (a holding
    /// past its valid_to is gone). A deleted unit is no unit.
    /// </summary>
    public static async Task<ExprContext> Load(NpgsqlConnection c, NpgsqlTransaction? tx, UserContext who, CancellationToken ct)
    {
        var today = TodayText(DateTime.UtcNow);
        if (who.User is not { } user) return new(null, null, [], today);
        var row = await c.QueryFirstOrDefaultAsync<PersonRow>(new CommandDefinition("""
            select u.display_name, u.username::text as username, u.title, ou.id as unit_id, ou.name as unit_name, ou.code as unit_code,
              array(select distinct r.code from iam.user_roles ur join iam.roles r on r.id = ur.role_id
                    where ur.user_id = u.id and (ur.valid_to is null or ur.valid_to > now()) order by 1) as roles
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
            where u.id = @id
            """, new { id = user.Id }, tx, cancellationToken: ct));
        if (row is null) return new(Person(user.Id, user.DisplayName, user.Username, null), null, [], today);
        var unit = row.UnitId is { } uid
            ? new JsonObject { ["type"] = "org_unit", ["id"] = uid.ToString(), ["name"] = row.UnitName, ["code"] = row.UnitCode }
            : null;
        return new(Person(user.Id, row.DisplayName ?? user.DisplayName, row.Username ?? user.Username, row.Title), unit, row.Roles ?? [], today);
    }

    private static JsonObject Person(Guid id, string name, string username, string? title) =>
        new() { ["type"] = "user", ["id"] = id.ToString(), ["name"] = name, ["username"] = username, ["title"] = title };

    private sealed class PersonRow
    {
        public string? DisplayName { get; set; }
        public string? Username { get; set; }
        public string? Title { get; set; }
        public Guid? UnitId { get; set; }
        public string? UnitName { get; set; }
        public string? UnitCode { get; set; }
        public string[]? Roles { get; set; }
    }
}

/// <summary>
/// Persian names of the expression helpers (<c>امروز()</c> is <c>today()</c>, <c>سن(تاریخ)</c> is <c>age(تاریخ)</c> …).
/// Form expressions accept them in both evaluators: the server rewrites a call to the helper's own name
/// (Modules/Forms/Validation/ExprRunner), the browser looks the name up (web/src/lib/expr.ts ALIASES); both read
/// server/tests/Raval.Tests/Forms/expr-context-cases.json. A name is read with Arabic ي/ى and ك as Persian ی and ک and a
/// zero-width non-joiner as «_» (<c>واحد‌من</c> is <c>واحد_من</c>).
/// </summary>
public static class ExprAliases
{
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["امروز"] = "today", ["اکنون"] = "now", ["الان"] = "now",
        ["من"] = "currentUser", ["واحد_من"] = "currentUnit", ["نقش_دارد"] = "hasRole", ["سن"] = "age",
        ["جمع"] = "sum", ["میانگین"] = "avg", ["کمینه"] = "min", ["بیشینه"] = "max", ["تعداد"] = "count", ["گرد"] = "round",
        ["خالی"] = "isEmpty", ["شامل"] = "contains", ["اگر"] = "iif",
        ["شمسی"] = "jalali", ["افزودن_روز"] = "addDays", ["فاصله_روز"] = "diffDays",
    };

    /// <summary>The helper a Persian name stands for, or null.</summary>
    public static string? Of(string name) => Names.TryGetValue(Spelling(name), out var helper) ? helper : null;

    /// <summary>A name as the aliases are written: Arabic yeh and kaf as Persian, ZWNJ as «_», no tatweel.</summary>
    public static string Spelling(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            switch (ch)
            {
                case 'ي' or 'ى': sb.Append('ی'); break;
                case 'ك': sb.Append('ک'); break;
                case '‌': sb.Append('_'); break;
                case 'ـ': break;
                default: sb.Append(ch); break;
            }
        return sb.ToString();
    }
}
