using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <summary>
/// «Who has access to what» as files internal audit and regulators keep (Excel): everything a person, group, unit or
/// role can access, the oversharing report, the items with permissions of their own, the separation-of-duties
/// violations and the decisions of access reviews — the same data the access pages show, with Persian names, each file
/// ending with «مشخصات» (what it is, when and by whom it was made, with which filters). Exporting needs what reading the
/// report needs (security administration or the audit log) and is audited: <c>access_report.exported</c>,
/// <c>sod.exported</c>, <c>access_review.exported</c>.
/// </summary>
public sealed class EntitlementExport(AccessReportService reports, SodService sod, AccessReviewService reviews, SettingsService settings, Db db, AuditService audit)
{
    private static readonly IReadOnlyDictionary<string, string> SecurableTypes = new Dictionary<string, string>
    {
        ["system"] = "سامانه", ["workspace"] = "فضای کاری", ["form"] = "فرم/فهرست", ["process"] = "فرایند", ["library"] = "کتابخانه",
        ["folder"] = "پوشه", ["document"] = "سند", ["record"] = "رکورد", ["instance"] = "پرونده", ["report"] = "گزارش",
        ["dashboard"] = "داشبورد", ["dataset"] = "مجموعه‌داده",
    };

    private static readonly IReadOnlyDictionary<string, string> PrincipalTypes = new Dictionary<string, string>
    {
        ["user"] = "کاربر", ["group"] = "گروه", ["org_unit"] = "واحد", ["role"] = "سمت", ["everyone"] = "همهٔ کاربران",
    };

    private static readonly IReadOnlyDictionary<string, string> PermNames = Perms.Catalog.ToDictionary(i => i.Code, i => i.Name);

    private static string? Name(IReadOnlyDictionary<string, string> names, string? code) => code is null ? null : names.GetValueOrDefault(code, code);

    // the reports' JSON, as the pages read it
    private static JsonNode Node(object o) => JsonSerializer.SerializeToNode(o, Json.Options)!;

    private static string? Str(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString(),
    };

    private static long? Num(JsonNode? n) => n is JsonValue v ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : null : null;

    private static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static DateTime? Time(JsonNode? n) => n is JsonValue v && v.TryGetValue<DateTime>(out var d) ? d : null;

    private static IEnumerable<JsonNode> Items(JsonNode? n) => n is JsonArray a ? a.OfType<JsonNode>() : [];

    private static string PermText(JsonNode? codes) => string.Join("، ", Items(codes).Select(c => Name(PermNames, Str(c)) ?? ""));

    private static string Effect(string? effect) => effect == "deny" ? "ممنوع" : "مجاز";

    private async Task<List<(string, object?)>> About(UserContext who, string report, DateTime at, CancellationToken ct, params (string, object?)[] more)
    {
        var me = who.Require();
        var org = (await settings.Get<GeneralSettings>(ct)).OrgName;
        return [("گزارش", report), ("سازمان", org), ("تهیه‌شده در", at), ("تهیه‌کننده", $"{me.DisplayName} ({me.Username})"), .. more];
    }

    // ------------------------------------------------------------------------------------------ a principal's access
    public async Task<TableExport.Result> Principal(UserContext who, string type, Guid id, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        var d = Node(await reports.Principal(type, id, ct));
        var person = type == "user";
        var rows = new List<object?[]>();
        foreach (var item in Items(d["items"]))
        {
            var s = item["securable"];
            foreach (var g in Items(item["grants"]))
                rows.Add([
                    Str(s?["workspaceName"]), Name(SecurableTypes, Str(s?["type"])), Str(s?["title"]), Sensitivity.Label(Str(s?["sensitivity"])),
                    Str(g["level"]), Effect(Str(g["effect"])), Name(PrincipalTypes, Str(g["via"]?["type"])), Str(g["via"]?["name"]),
                    Flag(g["condition"]), Flag(g["rowFilter"]), Time(g["validFrom"]), Time(g["validTo"]), Flag(g["active"]), PermText(g["permissions"]),
                    Num(item["inheritedCount"]), person ? PermText(item["effective"]) : null, Str(s?["id"]),
                ]);
        }
        var name = Str(d["principal"]?["name"]);
        var title = $"دسترسی‌های {Name(PrincipalTypes, type)} «{name}»";
        var about = await About(who, title, at, ct, ("گیرنده", $"{Name(PrincipalTypes, type)}: {name}"), ("تعداد ردیف‌ها", rows.Count));
        if (person)
        {
            about.Add(("مدیر سامانه", Flag(d["systemAdmin"])));
            about.Add(("حساب فعال", Flag(d["active"])));
            about.Add(("دسترسی‌های سامانه‌ای", PermText(d["global"])));
        }
        await audit.Write(who, "access_report.exported", type, id.ToString(), new { report = "principal", rows = rows.Count }, ct: ct);
        return TableExport.Xlsx("access-" + type, [new("دسترسی‌ها", [
            "فضای کاری", "نوع مورد", "مورد", "طبقه‌بندی", "سطح دسترسی", "اثر", "از راه", "گیرنده", "شرط دارد", "فیلتر ردیف دارد",
            "از", "تا", "اکنون معتبر", "دسترسی‌های سطح", "موارد ارث‌بر", "دسترسی مؤثر شخص در این مورد", "شناسهٔ مورد",
        ], rows)], about, at);
    }

    // ------------------------------------------------------------------------------------------ oversharing
    public async Task<TableExport.Result> Oversharing(UserContext who, int largeGroup, int uniqueLimit, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        var d = Node(await reports.Oversharing(largeGroup, uniqueLimit, ct));
        string[] grantHeaders = ["شدت", "فضای کاری", "نوع مورد", "مورد", "طبقه‌بندی", "نوع گیرنده", "گیرنده", "تعداد افراد", "سطح دسترسی",
            "دسترسی‌های سطح", "شرط دارد", "فیلتر ردیف دارد", "تا", "موارد ارث‌بر", "شناسهٔ مورد"];
        IEnumerable<object?[]> Grants(JsonNode? list) => Items(list).Select(g => new object?[]
        {
            Str(g["severity"]) == "high" ? "زیاد" : "متوسط", Str(g["securable"]?["workspaceName"]), Name(SecurableTypes, Str(g["securable"]?["type"])),
            Str(g["securable"]?["title"]), Sensitivity.Label(Str(g["securable"]?["sensitivity"])), Name(PrincipalTypes, Str(g["principal"]?["type"])),
            Str(g["principal"]?["name"]), Num(g["people"]), Str(g["level"]), PermText(g["permissions"]), Flag(g["condition"]), Flag(g["rowFilter"]),
            Time(g["validTo"]), Num(g["inheritedCount"]), Str(g["securable"]?["id"]),
        });
        var problems = new Dictionary<string, string> { ["disabled"] = "حساب غیرفعال", ["deleted"] = "حذف‌شده", ["missing"] = "ناموجود" };
        var summary = d["summary"];
        var sheets = new List<TableExport.Sheet>
        {
            new("باز برای همه", grantHeaders, Grants(d["everyone"])),
            new("گروه‌ها و واحدهای بزرگ", grantHeaders, Grants(d["large"])),
            new("دسترسی اختصاصی هر فضا", ["فضای کاری", "موارد با دسترسی اختصاصی", "همهٔ موارد", "ACLهای اختصاصی", "بیش از سقف"],
                Items(d["unique"]).Select(u => new object?[]
                    { Str(u["workspaceName"]) ?? "بیرون از فضای کاری", Num(u["uniqueItems"]), Num(u["securables"]), Num(u["uniqueAcls"]), Flag(u["overLimit"]) })),
            new("دسترسی مستقیم کاربران", grantHeaders, Grants(d["direct"])),
            new("دسترسی بی‌صاحب", ["فضای کاری", "نوع مورد", "مورد", "نوع گیرنده", "گیرنده", "مشکل", "سطح دسترسی", "شناسهٔ مورد"],
                Items(d["orphaned"]).Select(o => new object?[]
                {
                    Str(o["workspaceName"]), Name(SecurableTypes, Str(o["securableType"])), Str(o["securableTitle"]), Name(PrincipalTypes, Str(o["principalType"])),
                    Str(o["principalName"]), Name(problems, Str(o["problem"])), Str(o["level"]), Str(o["securableId"]),
                })),
            new("منقضی و باقی‌مانده", ["نوع مورد", "مورد", "نوع گیرنده", "گیرنده", "سطح دسترسی", "پایان اعتبار", "شناسهٔ مورد"],
                Items(d["expired"]).Select(e => new object?[]
                {
                    Name(SecurableTypes, Str(e["securableType"])), Str(e["securableTitle"]), Name(PrincipalTypes, Str(e["principalType"])), Str(e["principalName"]),
                    Str(e["level"]), Time(e["validTo"]), Str(e["securableId"]),
                })),
        };
        var about = await About(who, "گزارش دسترسی بیش از اندازه", at, ct,
            ("گروه بزرگ از (نفر)", Num(summary?["thresholds"]?["largeGroup"])), ("سقف دسترسی اختصاصی هر فضای کاری", Num(summary?["thresholds"]?["uniqueLimit"])),
            ("کاربران فعال", Num(summary?["activeUsers"])), ("باز برای همه", Num(summary?["everyone"])), ("گروه/واحد بزرگ", Num(summary?["largeGroups"])),
            ("دسترسی مستقیم کاربر", Num(summary?["directGrants"])), ("فضای کاری بیش از سقف", Num(summary?["workspacesOverLimit"])),
            ("دسترسی بی‌صاحب", Num(summary?["orphaned"])), ("منقضی و باقی‌مانده", Num(summary?["expired"])),
            ("یادداشت", "در برگهٔ «دسترسی مستقیم کاربران» حداکثر ۵۰۰ ردیف و در «بی‌صاحب» و «منقضی» حداکثر ۵۰۰ ردیف آمده است؛ شمار کل در همین برگه است."));
        await audit.Write(who, "access_report.exported", null, null, new { report = "oversharing", largeGroup, uniqueLimit }, ct: ct);
        return TableExport.Xlsx("oversharing", sheets, about, at);
    }

    // ------------------------------------------------------------------------------------------ unique permissions
    public async Task<TableExport.Result> Unique(UserContext who, Guid? workspaceId, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        var rows = (await reports.Unique(workspaceId, ct)).Select(r => new object?[]
        {
            Str(r["workspaceName"]) ?? "بیرون از فضای کاری", Name(SecurableTypes, Str(r["type"])), Str(r["title"]), Str(r["parentTitle"]),
            Sensitivity.Label(Str(r["sensitivity"])), Num(r["assignments"]), Num(r["userGrants"]), Num(r["inheritedBy"]), Time(r["createdAt"]), Str(r["id"]),
        }).ToList();
        var workspace = workspaceId is null ? "همه" : await db.Scalar<string?>("select name from core.workspaces where id = @workspaceId", new { workspaceId }, ct) ?? workspaceId.ToString();
        var about = await About(who, "موارد با دسترسی اختصاصی", at, ct, ("فضای کاری", workspace), ("تعداد ردیف‌ها", rows.Count));
        await audit.Write(who, "access_report.exported", workspaceId is null ? null : "workspace", workspaceId?.ToString(), new { report = "unique", rows = rows.Count }, ct: ct);
        return TableExport.Xlsx("unique-permissions", [new("دسترسی اختصاصی", [
            "فضای کاری", "نوع مورد", "مورد", "والد", "طبقه‌بندی", "دسترسی‌ها", "دسترسی مستقیم به کاربر", "موارد ارث‌بر", "ساخته‌شده در", "شناسهٔ مورد",
        ], rows)], about, at);
    }

    // ------------------------------------------------------------------------------------------ separation of duties
    public async Task<TableExport.Result> SodViolations(UserContext who, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        var rows = new List<object?[]>();
        string Side(JsonNode? rule, string side) =>
            $"{(Str(rule?[side + "Type"]) is "level" ? "سطح" : Name(PrincipalTypes, Str(rule?[side + "Type"])))} «{Str(rule?[side + "Name"])}»";
        foreach (var v in Items(Node(await sod.Violations(ct))))
        {
            var rule = v["rule"];
            var on = Str(rule?["securableId"]) is null ? null : $"{Name(SecurableTypes, Str(rule?["securableType"]))}: {Str(rule?["securableTitle"])}";
            foreach (var u in Items(v["users"]))
                rows.Add([
                    Str(rule?["name"]), Str(rule?["enforcement"]) == "block" ? "جلوگیری" : "هشدار", Str(rule?["description"]),
                    $"{Side(rule, "left")} و {Side(rule, "right")}", on, Str(u["username"]), Str(u["displayName"]), Time(u["foundAt"]),
                    Time(u["exception"]?["expiresAt"]), Str(u["exception"]?["reason"]),
                ]);
        }
        var about = await About(who, "نقض تفکیک وظایف", at, ct, ("تعداد ردیف‌ها", rows.Count));
        await audit.Write(who, "sod.exported", null, null, new { rows = rows.Count }, ct: ct);
        return TableExport.Xlsx("sod-violations", [new("نقض تفکیک وظایف",
            ["قاعده", "اجرا", "توضیح قاعده", "دو سو", "مورد", "نام کاربری", "نام", "دیده‌شده از", "استثنا تا", "دلیل استثنا"], rows)], about, at);
    }

    // ------------------------------------------------------------------------------------------ access reviews
    public async Task<TableExport.Result> Reviews(UserContext who, Guid? id, string? status, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        status = IdentityText.Trim(status);
        var list = await reviews.List(null, id is null ? status : null, ct, id);
        if (id is not null && list.Count == 0) throw ApiException.NotFound("بازبینی پیدا نشد.");
        var ids = list.Select(r => Guid.Parse(Str(r["id"])!)).ToArray();
        var names = list.ToDictionary(r => Str(r["id"])!, r => Str(r["name"]));
        var statuses = new Dictionary<string, string> { ["open"] = "باز", ["completed"] = "کامل‌شده", ["cancelled"] = "لغوشده" };
        string? Decision(string? d) => d switch { "keep" => "نگه‌داشتن", "remove" => "حذف", _ => null };
        var lines = await db.Rows("""
            select i.review_id, i.principal_type, i.snapshot, i.decision, i.note, i.decided_at, d.display_name as decided_by_name, i.applied_at,
                   (i.assignment_id is null or exists(select 1 from iam.role_assignments ra where ra.id = i.assignment_id)) as still_present
            from iam.access_review_items i left join iam.users d on d.id = i.decided_by
            where i.review_id = any(@ids)
            order by i.review_id, i.principal_type, i.snapshot->>'levelName', coalesce(i.snapshot->'principal'->>'name', i.snapshot->>'displayName')
            """, new { ids }, ct);
        var reviewRows = list.Select(r => new object?[]
        {
            Str(r["name"]), Str(r["kind"]) == "group" ? "اعضای گروه" : "دسترسی‌های مورد", Str(r["groupName"]) ?? Str(r["securableTitle"]),
            Str(r["reviewerName"]), Str(r["createdByName"]), Time(r["createdAt"]), Time(r["dueAt"]), Name(statuses, Str(r["status"])), Time(r["completedAt"]),
            Num(r["items"]), Num(r["decided"]), Num(r["removals"]), Decision(Str(r["defaultDecision"])) ?? "—", Flag(r["autoApply"]),
        }).ToList();
        var lineRows = lines.Select(l =>
        {
            var s = l["snapshot"];
            var group = s?["principal"] is null; // a group review's line is a member; a securable review's line a grant
            return new object?[]
            {
                names.GetValueOrDefault(Str(l["reviewId"]) ?? ""),
                Name(PrincipalTypes, group ? "user" : Str(s?["principal"]?["type"])),
                group ? Str(s?["displayName"]) : Str(s?["principal"]?["name"]),
                group ? Str(s?["username"]) : Str(s?["principal"]?["detail"]),
                group ? null : Str(s?["levelName"]),
                group ? null : Num(s?["people"]),
                Decision(Str(l["decision"])) ?? "بی‌تصمیم", Str(l["note"]), Str(l["decidedByName"]), Time(l["decidedAt"]), Time(l["appliedAt"]),
                Flag(l["stillPresent"]),
            };
        }).ToList();
        var about = await About(who, id is null ? "بازبینی‌های دسترسی" : $"بازبینی «{names.Values.FirstOrDefault()}»", at, ct,
            ("وضعیت", id is not null ? "—" : status is null ? "همه" : Name(statuses, status)), ("بازبینی‌ها", reviewRows.Count), ("تصمیم‌ها", lineRows.Count));
        await audit.Write(who, "access_review.exported", id is null ? null : "access_review", id?.ToString(),
            new { status, reviews = reviewRows.Count, lines = lineRows.Count }, ct: ct);
        return TableExport.Xlsx("access-reviews", [
            new("بازبینی‌ها", ["بازبینی", "نوع", "مورد یا گروه", "بازبین", "سازنده", "ساخته‌شده در", "مهلت", "وضعیت", "پایان", "ردیف‌ها", "تصمیم‌گرفته",
                "حذف", "تصمیم پیش‌فرض", "اعمال خودکار"], reviewRows),
            new("تصمیم‌ها", ["بازبینی", "نوع گیرنده", "گیرنده", "شناسه/توضیح", "سطح دسترسی", "تعداد افراد", "تصمیم", "یادداشت", "تصمیم‌گیرنده",
                "زمان تصمیم", "زمان اعمال", "دسترسی هنوز هست"], lineRows),
        ], about, at);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        static Task Demand(UserContext who, AccessService access, CancellationToken ct) => access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
        static IResult File(TableExport.Result f) => Results.File(f.Content, f.Type, f.Name);
        var g = api.Group("/admin", "identity");
        g.MapGet("/access/principal/export", async (string? type, Guid? id, UserContext who, AccessService access, EntitlementExport export, CancellationToken ct) =>
        {
            await Demand(who, access, ct);
            var (t, i) = AccessReportService.Subject(type, id);
            return File(await export.Principal(who, t, i, ct));
        }).RequireRateLimiting(HeavyWork.Files);
        g.MapGet("/access/oversharing/export", async (int? largeGroup, int? uniqueLimit, UserContext who, AccessService access, EntitlementExport export, CancellationToken ct) =>
        {
            await Demand(who, access, ct);
            return File(await export.Oversharing(who, largeGroup ?? 100, uniqueLimit ?? 50, ct));
        }).RequireRateLimiting(HeavyWork.Files);
        g.MapGet("/access/unique/export", async (Guid? workspaceId, UserContext who, AccessService access, EntitlementExport export, CancellationToken ct) =>
        {
            await Demand(who, access, ct);
            return File(await export.Unique(who, workspaceId, ct));
        }).RequireRateLimiting(HeavyWork.Files);
        g.MapGet("/sod/violations/export", async (UserContext who, AccessService access, EntitlementExport export, CancellationToken ct) =>
        {
            await Demand(who, access, ct);
            return File(await export.SodViolations(who, ct));
        }).RequireRateLimiting(HeavyWork.Files);
        g.MapGet("/access-reviews/export", async (Guid? id, string? status, UserContext who, AccessService access, EntitlementExport export, CancellationToken ct) =>
        {
            await Demand(who, access, ct);
            return File(await export.Reviews(who, id, status, ct));
        }).RequireRateLimiting(HeavyWork.Files);
    }
}
