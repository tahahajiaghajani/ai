using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>A record chosen on the records page, with the version the person saw (null: the version it has when the change
/// reaches it).</summary>
public sealed record BulkRecordRef(Guid Id, int? Version = null);

/// <summary>A query of the records page (as <c>POST /records/query</c> takes it): a saved view, filter, search, RQL, status,
/// «mine», sort and a board's column (<see cref="GroupQuery.Values"/>).</summary>
public sealed record BulkQuery(Guid? ViewId = null, JsonNode? Filter = null, string? Q = null, string? Rql = null, string? Sort = null,
    string? Status = null, bool? Mine = null, string? GroupBy = null, GroupQuery? Group = null)
{
    public ListQuery ToList(Guid[]? ids = null) => new(Filter, Q, Sort, 1, null, ViewId, Status, GroupBy, false, Mine == true, Rql, Group, null, ids);
}

/// <summary>
/// <c>POST /api/forms/{id}/records/bulk</c>: <paramref name="Action"/> (set | comment | watch | unwatch | delete | upgrade) on
/// the records chosen one by one (<paramref name="Records"/>) or on every record a query matches (<paramref name="Query"/>) —
/// one or the other. set: <paramref name="Set"/> as the PATCH of one record takes it ({ field: value, …, $status }, or
/// { $owner } alone); comment: <paramref name="Comment"/>; upgrade (move to the current version of the form, as
/// RecordStore.Upgrade moves one): <paramref name="Mapping"/> and <paramref name="Values"/> for fields the current version added.
/// </summary>
public sealed record BulkInput(string? Action, List<BulkRecordRef>? Records = null, BulkQuery? Query = null, JsonObject? Set = null, string? Comment = null,
    List<FieldMove>? Mapping = null, JsonObject? Values = null);

/// <summary><c>POST /api/forms/{id}/records/export</c>: the records of a query of the records page, or only the chosen ones
/// among them (<paramref name="Ids"/>).</summary>
public sealed record BulkExportInput(string? Format, BulkQuery? Query = null, List<Guid>? Ids = null);

/// <summary>
/// Bulk changes to records (docs/spec/WORK.md §F): set fields, the status or the owner, add a comment, watch, unwatch,
/// delete or move to the current version of the form — on records chosen one by one or on all records matching a query (resolved when the operation starts, through
/// the list's own security predicate, so it holds only records the person can read). The operation is a row of
/// forms.bulk_ops with one row per record (forms.bulk_items); the <see cref="BulkJob"/> applies the change to the records
/// one after another, as the person who started it (with the address they started it from), through the paths a single
/// change takes — <see cref="RecordPatch"/> (validation of the whole record, field access, process steps, the form's
/// rules, row-level permissions, optimistic concurrency on the version the person saw, history, audit and automation once
/// per record), <see cref="RecordStore.Delete"/>, <see cref="RecordStore.AddComment"/>, <see cref="Collaboration.Watch"/> and
/// <see cref="RecordStore.Upgrade"/> (a record already on the current version is reported unchanged)
/// — and stores the result of each record, with a Persian reason when it failed. A record the person may not read fails
/// with the same reason as one that does not exist, and the report names only the records they can read now. Watchers
/// hear of the operation once, with what followed it on its records (Collaboration.Bulk, sent by the watchers' digest
/// <see cref="Collaboration.SendDue"/> once its records are quiet), instead of once per record; the person who started it
/// gets one notification when it ends. Only they can see its progress and report, and cancel it: the job stops before
/// its next record, the remaining ones are reported as not done.
/// </summary>
public sealed class BulkOps(Db db, FormStore forms, RecordStore records, RecordPatch patch, RecordQuery query, RecordSecurity security,
    Collaboration collab, JobQueue queue, AuditService audit, ILogger<BulkOps> log)
{
    public const string Kind = "forms.bulk";
    /// <summary>Records one operation reaches at most: a larger selection is refused (never cut short silently).</summary>
    public const int MaxRecords = 5_000;
    /// <summary>Records one run of the job changes at most — and for about <see cref="StepTime"/> — so the engine lane is never
    /// held long; the job continues itself.</summary>
    public const int Batch = 50;
    public static readonly TimeSpan StepTime = TimeSpan.FromSeconds(5);
    /// <summary>Operations one person may have under way at a time.</summary>
    public const int MaxOpen = 3;
    /// <summary>Finished operations and their reports are kept this long.</summary>
    public const int KeepDays = 30;
    public const int MaxComment = 4000;

    public static readonly string[] Actions = ["set", "comment", "watch", "unwatch", "delete", "upgrade"];

    public const string NotReadable = "رکورد پیدا نشد یا به آن دسترسی ندارید.";
    public const string Changed = "این رکورد پس از انتخاب شما تغییر کرده است؛ تغییر گروهی روی آن انجام نشد.";
    public const string CancelledItem = "عملیات لغو شد؛ این رکورد تغییر نکرد.";
    public const string Unknown = "کار گروهی هنگام تغییر این رکورد متوقف شد و نتیجه معلوم نیست؛ رکورد را باز کنید و بررسی کنید.";
    public const string Unexpected = "خطای پیش‌بینی‌نشده؛ این رکورد تغییر نکرد.";
    public const string PersonGone = "حساب کسی که این عملیات را آغاز کرد دیگر فعال نیست؛ بقیهٔ رکوردها تغییر نکردند.";
    public const string FormGone = "فرم حذف شده است؛ بقیهٔ رکوردها تغییر نکردند.";
    public const string Stalled = "کار گروهی متوقف شد؛ رکوردهای باقی‌مانده تغییر نکردند.";
    public const string StalledItem = "کار گروهی پیش از رسیدن به این رکورد متوقف شد؛ این رکورد تغییر نکرد.";
    public const string NewerVersion = "پس از آغاز این عملیات نسخهٔ تازه‌تری از فرم منتشر شد؛ این رکورد منتقل نشد.";

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture)).Replace(",", "٬");

    // ================================================================== rows

    public sealed class BulkRow
    {
        public Guid Id { get; set; }
        public Guid FormId { get; set; }
        public string Action { get; set; } = "";
        public JsonObject Params { get; set; } = [];
        public JsonObject Selection { get; set; } = [];
        public string Status { get; set; } = "";
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Succeeded { get; set; }
        public int Unchanged { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public bool CancelRequested { get; set; }
        public Guid CreatedBy { get; set; }
        public string? Ip { get; set; }
        public string? UserAgent { get; set; }
        public Guid? JobId { get; set; }
        public string? JobStatus { get; set; }
        public string? Error { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
    }

    private const string OpCols = """
        o.id, o.form_id, o.action, o.params, o.selection, o.status, o.total, o.processed, o.succeeded, o.unchanged, o.failed, o.skipped,
        o.cancel_requested, o.created_by, o.ip, o.user_agent, o.job_id, j.status as job_status, o.error, o.created_at, o.started_at, o.finished_at
        from forms.bulk_ops o left join core.jobs j on j.id = o.job_id
        """;

    private sealed class ItemRow
    {
        public int Seq { get; set; }
        public Guid RecordId { get; set; }
        public int? Expected { get; set; }
        public string Status { get; set; } = "";
        public string? Message { get; set; }
        public int? Version { get; set; }
        public DateTime? At { get; set; }
    }

    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    /// <summary>The outcome of one record: done (with the history row or comment of its change), unchanged (it already had the
    /// values) or failed with a Persian reason.</summary>
    private sealed record Outcome(string Status, string? Message = null, int? Version = null, long? History = null, Guid? Comment = null);

    // ================================================================== start

    public async Task<JsonObject> Start(UserContext who, FormRow form, BulkInput input, CancellationToken ct = default)
    {
        var me = who.Require().Id;
        var action = input.Action?.Trim() ?? "";
        if (!Actions.Contains(action)) throw ApiException.BadRequest("عملیات گروهی شناخته نیست.");
        // an archived workspace's records take no change: refused before any record is chosen (each record's own change asks
        // again in its transaction); watching is the person's own, not a change of the records
        if (action is not ("watch" or "unwatch")) await forms.RequireWritable(form, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var parameters = new JsonObject();
        if (action == "set") parameters["set"] = await CheckSet(who, current, input.Set, ct);
        if (action == "comment") parameters["body"] = CheckComment(input.Comment);
        if (action == "upgrade")
        {
            // the version the records move to, decided now: a version published meanwhile stops the rest (NewerVersion)
            parameters["to"] = form.CurrentVersion ?? throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
            parameters["mapping"] = new JsonArray((await records.CheckMapping(who, form, current, input.Mapping, ct))
                .Select(m => (JsonNode?)new JsonObject { ["from"] = m.From, ["to"] = m.To }).ToArray());
            if (input.Values is { Count: > 0 } values)
            {
                if (values.Any(v => v.Key.StartsWith('$'))) throw ApiException.BadRequest("وضعیت و مالک با انتقال به نسخهٔ تازه تغییر نمی‌کنند.");
                parameters["values"] = await CheckSet(who, current, values, ct);
            }
        }

        var byId = input.Records is { Count: > 0 };
        if (byId == (input.Query is not null))
            throw ApiException.BadRequest(byId ? "رکوردها یا یکی‌یکی انتخاب می‌شوند یا با جستجو؛ هر دو با هم نه." : "هیچ رکوردی انتخاب نشده است.");
        List<(Guid Id, int? Version)> chosen;
        var selection = new JsonObject();
        if (byId)
        {
            if (input.Records!.Count > MaxRecords * 2) throw TooMany();
            chosen = input.Records.DistinctBy(r => r.Id).Select(r => (r.Id, r.Version)).ToList();
            if (chosen.Count > MaxRecords) throw TooMany();
            selection["kind"] = "ids";
        }
        else
        {
            // the list's own query: what the person can read and sees under this view, filter, search and RQL
            var b = await query.Build(who, form, input.Query!.ToList(), ct);
            b.Args.Add("cap", MaxRecords + 1);
            var rows = (await db.Query<(Guid Id, int Version)>($"""
                select r.id, r.version from forms.records r {RecordStore.NamedJoins} where {b.Where} order by {b.OrderBy} limit @cap
                """, b.Args, ct)).ToList();
            if (rows.Count > MaxRecords) throw TooMany();
            if (rows.Count == 0) throw ApiException.BadRequest("هیچ رکوردی با این جستجو پیدا نشد.");
            chosen = rows.Select(r => (r.Id, (int?)r.Version)).ToList();
            selection["kind"] = "query";
            if (input.Query!.ViewId is { } viewId) selection["viewId"] = viewId.ToString();
        }

        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            // one start at a time per person, counted inside the transaction that adds it: starts sent together (a double
            // click, a script) each see the ones before them, so no more than MaxOpen are ever under way — every operation
            // not finished counts, as it is shown (one whose job stopped is finished within a minute by forms.bulk.sweep)
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "forms.bulk.start:" + me }, ct));
            var open = await c.ExecuteScalarAsync<long>(tx.Cmd(
                "select count(*) from forms.bulk_ops where created_by = @me and status in ('queued', 'running')", new { me }, ct));
            if (open >= MaxOpen)
                throw ApiException.TooMany($"{Fa(MaxOpen)} عملیات گروهی شما هنوز در جریان است؛ پس از پایان یکی از آن‌ها دوباره امتحان کنید.", 30);
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.bulk_ops (id, form_id, action, params, selection, total, created_by, ip, user_agent)
                values (@id, @formId, @action, @parameters, @selection, @total, @me, @ip, @ua)
                """, new
            {
                id, formId = form.Id, action, parameters = new Jsonb(parameters), selection = new Jsonb(selection), total = chosen.Count, me,
                ip = who.Ip, ua = who.UserAgent is { Length: > 300 } ua ? ua[..300] : who.UserAgent,
            }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.bulk_items (bulk_id, seq, record_id, expected)
                select @id, t.seq, t.record_id, t.expected from unnest(@seqs::int[], @ids::uuid[], @versions::int[]) as t(seq, record_id, expected)
                """, new
            {
                id, seqs = Enumerable.Range(1, chosen.Count).ToArray(), ids = chosen.Select(x => x.Id).ToArray(),
                versions = chosen.Select(x => x.Version).ToArray(),
            }, ct));
            var job = await queue.Enqueue(Lanes.Engine, Kind, new JsonObject { ["bulkId"] = id.ToString() },
                new EnqueueOptions(OwnerId: me, MaxAttempts: 10, Admit: true), tx, ct);
            await c.ExecuteAsync(tx.Cmd("update forms.bulk_ops set job_id = @job where id = @id", new { job, id }, ct));
            await audit.Write(who, "records.bulk_started", "form", form.Id.ToString(), new
            {
                form = form.Key, bulk = id, action, fields = Keys(parameters), total = chosen.Count, selection = J.Str(selection, "kind"),
            }, form.WorkspaceId, tx, ct);
        }, ct);
        return await Get(who, form, id, ct);
    }

    private static ApiException TooMany() =>
        ApiException.BadRequest($"عملیات گروهی روی بیش از {Fa(MaxRecords)} رکورد انجام نمی‌شود؛ با فیلتر محدودتری دوباره امتحان کنید.");

    private static ApiException Invalid(string key, string message) =>
        ApiException.Validation(new Dictionary<string, string[]> { [key] = [message] }, message);

    /// <summary>The keys a set changes, in its order (an upgrade: the fields its mapping and values fill).</summary>
    private static string[] Keys(JsonObject parameters) =>
        parameters["set"] is JsonObject set ? set.Select(x => x.Key).ToArray()
        : parameters["to"] is not null ? [.. Mapping(parameters).Select(m => m.To!), .. (parameters["values"] as JsonObject ?? []).Select(x => x.Key)]
        : [];

    /// <summary>An upgrade's mapping, as stored with the operation.</summary>
    private static List<FieldMove> Mapping(JsonObject parameters) =>
        (parameters["mapping"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new FieldMove(J.Str(m, "from"), J.Str(m, "to"))).ToList();

    /// <summary>
    /// What a set may change, decided before any record is touched — the rules of <see cref="RecordPatch"/> that hold for
    /// every record alike: field keys of the form, no system or automatic fields, no tables or files, no field hidden or
    /// read-only for the person, no masked value, values of the field's type, the owner alone and an active person. What
    /// depends on the record (its version's rules, its process step, its permissions) is decided for each record.
    /// </summary>
    private async Task<JsonObject> CheckSet(UserContext who, ParsedSchema current, JsonObject? set, CancellationToken ct)
    {
        if (set is null || set.Count == 0) throw ApiException.BadRequest("تغییری فرستاده نشده است.");
        if (set.Count > 50) throw ApiException.BadRequest("در یک تغییر حداکثر ۵۰ فیلد عوض می‌شود.");
        if (set.ContainsKey("$owner"))
        {
            if (set.Count > 1) throw ApiException.BadRequest("مالک رکورد جدا از فیلدهای دیگر تغییر می‌کند.");
            var value = set["$owner"];
            Guid? owner = value is JsonObject o ? (Guid.TryParse(J.Str(o, "id"), out var g) ? g : null) : Guid.TryParse(J.Text(value), out var g2) ? g2 : null;
            if (owner is null) throw Invalid("$owner", "مالک تازه را انتخاب کنید؛ رکورد بی‌مالک نمی‌ماند.");
            if (!await db.Scalar<bool>("select exists (select 1 from iam.users where id = @owner and status = 'active' and deleted_at is null)", new { owner }, ct))
                throw Invalid("$owner", "کاربری که مالک می‌شود پیدا نشد یا فعال نیست.");
            return new JsonObject { ["$owner"] = owner.Value.ToString() };
        }
        var access = await security.FieldAccess(who, current, null, ct);
        var clean = new JsonObject();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (key, value) in set)
        {
            if (key == "$status")
            {
                var status = J.Text(value);
                if (status is null || !SystemFields.StatusLabels.ContainsKey(status)) throw Invalid(key, "وضعیت درست نیست.");
                clean[key] = status;
                continue;
            }
            if (SystemFields.ByKey.TryGetValue(key, out var system)) throw ApiException.BadRequest($"«{system.Label}» را سامانه پر می‌کند و تغییر نمی‌کند.");
            var f = current.Field(key) ?? throw ApiException.BadRequest($"فیلد «{key}» در این فرم نیست.");
            if (FieldTypes.Computed.Contains(f.Type) || f.Type == "hidden") throw ApiException.BadRequest($"«{f.Label}» خودکار پر می‌شود و تغییر نمی‌کند.");
            if (f.Type == "grid" || FieldTypes.Files.Contains(f.Type))
                throw ApiException.BadRequest($"«{f.Label}» با تغییر گروهی عوض نمی‌شود؛ رکوردها را یکی‌یکی ویرایش کنید.");
            if (access.GetValueOrDefault(key) is "hidden" or "readonly") throw ApiException.Forbidden($"«{f.Label}» برای شما قابل ویرایش نیست.");
            if (RecordSecurity.LooksMasked(value)) throw Invalid(key, $"«{f.Label}» را دوباره وارد کنید.");
            var normalized = ValueNormalizer.Normalize(f, value);
            if (!FormValidator.Empty(normalized) && FormValidator.CheckType(f, normalized!) is { } error) errors[key] = [$"«{f.Label}»: {error}"];
            else if (FieldTypes.Principals.Contains(f.Type) && !FormValidator.Empty(normalized))
            {
                // people, groups and units by the names the directory gives them (as the save takes them): the operation
                // describes its values with them, and one that does not exist is refused before any record is touched
                if (await Named(f, normalized!, ct) is { } named) { clean[key] = named; continue; }
                errors[key] = [$"مورد انتخاب‌شده در «{f.Label}» پیدا نشد."];
            }
            clean[key] = value?.DeepClone();
        }
        if (errors.Count > 0) throw ApiException.Validation(errors, errors.Count == 1 ? errors.First().Value[0] : "مقدارهای واردشده درست نیستند.");
        return clean;
    }

    /// <summary>A person, group or unit value (normalized; a list for «users») with the names the directory has, or null when
    /// one of them does not exist (or is deleted).</summary>
    private async Task<JsonNode?> Named(FieldDef f, JsonNode value, CancellationToken ct)
    {
        var list = value is JsonArray a ? a.OfType<JsonObject>().ToList() : value is JsonObject o ? [o] : [];
        if (list.Count == 0 || (value is JsonArray all && all.Count != list.Count)) return null;
        var ids = list.Select(p => Guid.TryParse(J.Str(p, "id"), out var g) ? g : Guid.Empty).ToArray();
        if (ids.Contains(Guid.Empty)) return null;
        var sql = f.Type switch
        {
            "group" => "select id, name from iam.groups where id = any(@ids) and deleted_at is null",
            "orgUnit" => "select id, name from iam.org_units where id = any(@ids) and deleted_at is null",
            _ => "select id, display_name from iam.users where id = any(@ids) and deleted_at is null",
        };
        var names = (await db.Query<(Guid Id, string Name)>(sql, new { ids = ids.Distinct().ToArray() }, ct)).ToDictionary(x => x.Id, x => x.Name);
        if (ids.Any(id => !names.ContainsKey(id))) return null;
        var named = list.Select((p, i) => (JsonNode?)new JsonObject { ["type"] = J.Str(p, "type"), ["id"] = ids[i].ToString(), ["name"] = names[ids[i]] }).ToArray();
        return f.Type == "users" ? new JsonArray(named) : named[0];
    }

    /// <summary>A comment for every record: the rules of one comment, and nobody named with @ — a bulk comment does not
    /// notify people by name once per record.</summary>
    private static string CheckComment(string? comment)
    {
        var body = (comment ?? "").Trim();
        if (body.Length == 0) throw Invalid("comment", "متن نظر خالی است.");
        if (body.Length > MaxComment) throw Invalid("comment", "نظر حداکثر ۴۰۰۰ نویسه است.");
        if (Collaboration.ParseMentions(body).Count > 0)
            throw Invalid("comment", "در نظر گروهی نمی‌توان کسی را با @ نام برد؛ برای نام بردن، نظر را روی خود رکورد بنویسید.");
        return body;
    }

    // ================================================================== read

    private async Task<BulkRow> Own(UserContext who, FormRow form, Guid bulkId, CancellationToken ct) =>
        await db.One<BulkRow>($"select {OpCols} where o.id = @bulkId and o.form_id = @formId and o.created_by = @me",
            new { bulkId, formId = form.Id, me = who.Require().Id }, ct)
        ?? throw ApiException.NotFound("عملیات گروهی پیدا نشد.");

    /// <summary>An operation's progress and outcome (only for the person who started it).</summary>
    public async Task<JsonObject> Get(UserContext who, FormRow form, Guid bulkId, CancellationToken ct = default) =>
        await Json(await Own(who, form, bulkId, ct), form, ct);

    /// <summary>The person's latest operations on the form.</summary>
    public async Task<List<JsonObject>> Mine(UserContext who, FormRow form, CancellationToken ct = default)
    {
        var rows = await db.Query<BulkRow>($"select {OpCols} where o.form_id = @formId and o.created_by = @me order by o.created_at desc, o.id desc limit 20",
            new { formId = form.Id, me = who.Require().Id }, ct);
        var list = new List<JsonObject>();
        foreach (var o in rows) list.Add(await Json(o, form, ct));
        return list;
    }

    private async Task<JsonObject> Json(BulkRow o, FormRow form, CancellationToken ct)
    {
        // the operation as it stands: one whose job stopped is under way until it is finished as stopped
        // (forms.bulk.sweep), since until then a job given back to the queue carries it on
        var current = (await forms.Current(form, ct)).Parsed;
        return new JsonObject
        {
            ["id"] = o.Id,
            ["formId"] = o.FormId,
            ["action"] = o.Action,
            ["status"] = o.Status,
            ["error"] = o.Error,
            ["total"] = o.Total,
            ["processed"] = o.Processed,
            ["succeeded"] = o.Succeeded,
            ["unchanged"] = o.Unchanged,
            ["failed"] = o.Failed,
            ["skipped"] = o.Skipped,
            ["cancelRequested"] = o.CancelRequested,
            ["selection"] = J.Str(o.Selection, "kind"),
            ["changes"] = await Describe(o, current, ct),
            ["comment"] = o.Action == "comment" ? J.Str(o.Params, "body") : null,
            ["createdAt"] = o.CreatedAt,
            ["startedAt"] = o.StartedAt,
            ["finishedAt"] = o.FinishedAt,
        };
    }

    /// <summary>What a set changes, as the person who started it reads it: field labels and the values they gave (an upgrade:
    /// the version, the fields its mapping fills and from which, and the values given).</summary>
    private async Task<JsonArray> Describe(BulkRow o, ParsedSchema current, CancellationToken ct)
    {
        var list = new JsonArray();
        if (o.Action == "upgrade") return await DescribeUpgrade(o, current, ct);
        if (o.Action != "set" || o.Params["set"] is not JsonObject set) return list;
        foreach (var (key, value) in set)
        {
            string label, text;
            switch (key)
            {
                case "$status":
                    label = "وضعیت";
                    text = SystemFields.StatusLabels.GetValueOrDefault(J.Text(value) ?? "", J.Text(value) ?? "");
                    break;
                case "$owner":
                    label = "مالک";
                    text = Guid.TryParse(J.Text(value), out var owner)
                        ? await db.Scalar<string?>("select display_name from iam.users where id = @owner", new { owner }, ct) ?? "" : "";
                    break;
                default:
                    var f = current.Field(key);
                    label = f?.Label ?? key;
                    text = f is null ? J.Text(value) ?? "" : ValueText.Shown(f, ValueNormalizer.Normalize(f, value));
                    break;
            }
            list.Add(new JsonObject { ["key"] = key, ["label"] = label, ["value"] = text.Length == 0 ? "خالی" : text });
        }
        return list;
    }

    private async Task<JsonArray> DescribeUpgrade(BulkRow o, ParsedSchema current, CancellationToken ct)
    {
        var list = new JsonArray { new JsonObject { ["key"] = RecordStore.VersionKey, ["label"] = RecordStore.VersionLabel, ["value"] = Fa(J.Int(o.Params, "to") ?? 0) } };
        var form = await forms.Get(o.FormId, ct);
        foreach (var m in Mapping(o.Params))
        {
            // the label of the field in the latest older version that has it
            string? from = null;
            for (var v = (form?.CurrentVersion ?? 1) - 1; v >= 1 && from is null && form is not null; v--)
                from = (await forms.Version(form.Id, v, ct))?.Parsed.Field(m.From!)?.Label;
            list.Add(new JsonObject { ["key"] = m.To, ["label"] = current.Field(m.To!)?.Label ?? m.To, ["value"] = $"از «{from ?? m.From}»" });
        }
        foreach (var (key, value) in o.Params["values"] as JsonObject ?? [])
        {
            var f = current.Field(key);
            var text = f is null ? J.Text(value) ?? "" : ValueText.Shown(f, ValueNormalizer.Normalize(f, value));
            list.Add(new JsonObject { ["key"] = key, ["label"] = f?.Label ?? key, ["value"] = text.Length == 0 ? "خالی" : text });
        }
        return list;
    }

    /// <summary>
    /// The report: a page of the operation's records in its order (only those with <paramref name="status"/> when given:
    /// done, unchanged, failed, skipped or pending), each with its result. The number and title only of records the person
    /// can read now — of the others, nothing but that they could not be changed.
    /// </summary>
    public async Task<JsonObject> Items(UserContext who, FormRow form, Guid bulkId, string? status, int page, int pageSize, CancellationToken ct = default)
    {
        await Own(who, form, bulkId, ct);
        var size = Math.Clamp(pageSize, 1, 200);
        page = Math.Max(1, page);
        string[] statuses = status switch
        {
            "done" or "unchanged" or "failed" or "skipped" => [status],
            "pending" => ["pending", "running"],
            _ => [],
        };
        var args = new { bulkId, statuses, size, offset = (page - 1) * size };
        const string where = "bulk_id = @bulkId and (cardinality(@statuses::text[]) = 0 or status = any(@statuses))";
        var rows = (await db.Query<ItemRow>($"select seq, record_id, expected, status, message, version, at from forms.bulk_items where {where} order by seq limit @size offset @offset",
            args, ct)).ToList();
        var total = await db.Scalar<long>($"select count(*) from forms.bulk_items where {where}", args, ct);
        var known = new Dictionary<Guid, (string? Number, string? Title, bool Deleted)>();
        if (rows.Count > 0)
        {
            var current = (await forms.Current(form, ct)).Parsed;
            foreach (var deleted in new[] { false, true })
            {
                var q = new DynamicParameters();
                q.Add("ids", rows.Select(r => r.RecordId).ToArray());
                q.Add("formId", form.Id);
                var pred = await security.Predicate(who, form, current, deleted ? Perm.DeleteItems : Perm.ViewItems, q, ct);
                foreach (var r in await db.Query<(Guid Id, string? Number, string? Title)>($"""
                    select r.id, r.number, r.title from forms.records r {RecordSecurity.Join}
                    where r.id = any(@ids) and r.form_id = @formId and r.deleted_at is {(deleted ? "not null" : "null")} and {pred}
                    """, q, ct))
                    known[r.Id] = (r.Number, r.Title, deleted);
            }
        }
        var items = rows.Select(r =>
        {
            var readable = known.TryGetValue(r.RecordId, out var k);
            return (JsonNode?)new JsonObject
            {
                ["seq"] = r.Seq,
                ["recordId"] = r.RecordId,
                ["status"] = r.Status == "running" ? "pending" : r.Status,
                ["message"] = r.Message,
                ["version"] = r.Version,
                ["at"] = r.At,
                ["readable"] = readable,
                ["number"] = readable ? k.Number : null,
                ["title"] = readable ? k.Title : null,
                ["deleted"] = readable && k.Deleted,
            };
        }).ToArray();
        return new JsonObject { ["items"] = new JsonArray(items), ["total"] = total, ["page"] = page, ["pageSize"] = size };
    }

    // ================================================================== cancel

    /// <summary>
    /// Stops an operation: the job stops before its next record and the remaining records are reported as not done. An
    /// operation whose job is not running — still waiting in the queue (taken off it here), or stopped — is finished here.
    /// </summary>
    public async Task<JsonObject> Cancel(UserContext who, FormRow form, Guid bulkId, Notifier notifier, CancellationToken ct = default)
    {
        var op = await Own(who, form, bulkId, ct);
        if (op.Status is "queued" or "running")
        {
            await db.Exec("update forms.bulk_ops set cancel_requested = true where id = @bulkId and status in ('queued', 'running')", new { bulkId }, ct);
            var stopped = op.JobId is not { } jobId || op.JobStatus is null or "failed" or "dead" or "cancelled" or "done"
                          || (op.JobStatus == "queued" && await queue.Cancel(jobId, ct) == 1);
            if (stopped) await Finish(who, form, op, "cancelled", CancelledItem, null, notifier, ct);
        }
        return await Get(who, form, bulkId, ct);
    }

    // ================================================================== the job

    private async Task<UserContext?> Person(BulkRow op, CancellationToken ct)
    {
        var u = await db.One<PersonRow>("""
            select id, username::text as username, display_name, org_unit_id, is_system_admin, status, deleted_at from iam.users where id = @id
            """, new { id = op.CreatedBy }, ct);
        if (u is null || u.DeletedAt is not null || u.Status != "active") return null;
        // the session id marks the operation in the audit trail; conditions of role assignments read the address it came from
        var who = UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "bulk:" + op.Id), op.Ip);
        who.UserAgent = op.UserAgent;
        return who;
    }

    /// <summary>
    /// One run of the job: up to <see cref="Batch"/> records (for about <see cref="StepTime"/>), each applied and its result
    /// stored before the next one; a cancellation is seen before every record. Returns whether records are left.
    /// </summary>
    public async Task<bool> Step(Guid bulkId, Notifier notifier, CancellationToken ct = default)
    {
        var op = await db.One<BulkRow>($"select {OpCols} where o.id = @bulkId", new { bulkId }, ct);
        if (op is null || op.Status is not ("queued" or "running")) return false;
        var form = await forms.Get(op.FormId, ct);
        var who = await Person(op, ct);
        if (form is null || who is null)
        {
            await Finish(who ?? UserContext.System(), form, op, "failed", form is null ? FormGone : PersonGone, form is null ? FormGone : PersonGone, notifier, ct);
            return false;
        }
        if (op.Status == "queued")
            await db.Exec("update forms.bulk_ops set status = 'running', started_at = coalesce(started_at, now()) where id = @bulkId and status = 'queued'", new { bulkId }, ct);
        // a record being changed when a run stopped (the server went down): whether the change was saved is not known
        await Settle(bulkId, ["running"], "failed", Unknown, ct);
        var watch = Stopwatch.StartNew();
        for (var n = 0; n < Batch && (n == 0 || watch.Elapsed < StepTime); n++)
        {
            ct.ThrowIfCancellationRequested();
            var state = (await db.Query<(string Status, bool CancelRequested)>("select status, cancel_requested from forms.bulk_ops where id = @bulkId",
                new { bulkId }, ct)).FirstOrDefault();
            // finished meanwhile (by the sweep of stopped operations, when its job was taken for stopped): not one more record
            if (state.Status is not ("queued" or "running")) return false;
            if (state.CancelRequested)
            {
                await Finish(who, form, op, "cancelled", CancelledItem, null, notifier, ct);
                return false;
            }
            // the next record still pending — checked again on the row itself, so one a finish settled meanwhile (skipped) is
            // never taken up
            var item = await db.One<ItemRow>("""
                update forms.bulk_items set status = 'running', at = now()
                where bulk_id = @bulkId and status = 'pending'
                  and seq = (select seq from forms.bulk_items where bulk_id = @bulkId and status = 'pending' order by seq limit 1)
                returning seq, record_id, expected, status
                """, new { bulkId }, ct);
            if (item is null)
            {
                await Finish(who, form, op, "done", null, null, notifier, ct);
                return false;
            }
            var outcome = await Apply(who, form, op, item, notifier, ct);
            await db.Exec("""
                with u as (
                  update forms.bulk_items set status = @status, message = @message, version = @version, at = now()
                  where bulk_id = @bulkId and seq = @seq and status = 'running' returning status
                )
                update forms.bulk_ops o set processed = o.processed + 1,
                  succeeded = o.succeeded + (u.status = 'done')::int, unchanged = o.unchanged + (u.status = 'unchanged')::int,
                  failed = o.failed + (u.status = 'failed')::int
                from u where o.id = @bulkId
                """, new { bulkId, seq = item.Seq, status = outcome.Status, message = outcome.Message, version = outcome.Version }, ct);
            await TakeNotice(bulkId, item, outcome, who.Id, ct);
        }
        return true;
    }

    /// <summary>
    /// After a record's result is stored: the change's own event is taken out of the debounced notifications and the
    /// watchers to tell in the operation's one notification are stored with the result, with the record's history the
    /// change is told up to (later changes of it are kept for that notification) — in one transaction, both or neither.
    /// When that fails (or stops before it ends) the change stays with the debounced notifications, so its watchers hear
    /// of it either way.
    /// </summary>
    private async Task TakeNotice(Guid bulkId, ItemRow item, Outcome outcome, Guid actor, CancellationToken ct)
    {
        if (outcome.Status != "done" || (outcome.History is null && outcome.Comment is null)) return;
        try
        {
            await db.Tx(async (c, tx) =>
            {
                if (await collab.TakeForBulk(tx, bulkId, item.RecordId, outcome.History, outcome.Comment, actor, ct) is not { } taken) return;
                if (await c.ExecuteAsync(tx.Cmd("""
                        update forms.bulk_items set watchers = @watchers, history_id = @upTo where bulk_id = @bulkId and seq = @seq and status = 'done'
                        """, new { bulkId, seq = item.Seq, watchers = taken.Watchers, upTo = taken.HistoryId }, ct)) != 1)
                    throw new InvalidOperationException("the record's result is not stored as done");
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "bulk {Bulk}: watchers of record {Record} left to the debounced notifications", bulkId, item.RecordId);
        }
    }

    /// <summary>Records still in <paramref name="from"/> get <paramref name="to"/> with a reason, counted.</summary>
    private Task<int> Settle(Guid bulkId, string[] from, string to, string message, CancellationToken ct) => db.Exec("""
        with u as (
          update forms.bulk_items set status = @to, message = @message, at = now() where bulk_id = @bulkId and status = any(@from) returning 1
        ), n as (select count(*)::int as c from u)
        update forms.bulk_ops o set processed = o.processed + n.c,
          failed = o.failed + case when @to = 'failed' then n.c else 0 end, skipped = o.skipped + case when @to = 'skipped' then n.c else 0 end
        from n where o.id = @bulkId and n.c > 0
        """, new { bulkId, from, to, message }, ct);

    /// <summary>One record, as a single change of it goes (as the person, through the module's own paths).</summary>
    private async Task<Outcome> Apply(UserContext who, FormRow form, BulkRow op, ItemRow item, Notifier notifier, CancellationToken ct)
    {
        var rid = item.RecordId;
        var expected = item.Expected;
        long? history = null;
        Guid? comment = null;
        int? version = null;
        try
        {
            switch (op.Action)
            {
                case "set":
                {
                    var seen = expected ?? (await records.Find(form.Id, rid, ct: ct))?.Version ?? 0;
                    expected = seen;
                    var answer = await patch.Apply(who, form, rid, new RecordPatchInput((JsonObject)op.Params["set"]!.DeepClone(), seen), ct);
                    // the record already had these values: no new version, no history
                    if (J.Bool(answer, "readable") && J.Int(answer, "version") == seen) return new Outcome("unchanged", null, seen);
                    version = seen + 1;
                    history = await HistoryId(rid, version.Value, who.Id, ct);
                    break;
                }
                case "delete":
                    version = await records.Delete(who, form, rid, ct, expected);
                    history = await HistoryId(rid, version.Value, who.Id, ct);
                    break;
                case "comment":
                    // a public comment that names nobody (CheckComment): the operation's one notice tells the watchers
                    comment = await records.AddComment(who, form, rid, new CommentInput(J.Str(op.Params, "body") ?? ""), ct,
                        (tx, w) => collab.Commented(tx, who, form, w, notifier, ct));
                    break;
                case "watch" or "unwatch":
                    await collab.Watch(who, form, rid, op.Action == "watch", ct);
                    break;
                case "upgrade":
                {
                    // the record as it is now, whatever changed since it was chosen: a move keeps its values
                    var answer = await records.Upgrade(who, form, rid,
                        new UpgradeInput(Mapping(op.Params), op.Params["values"]?.DeepClone() as JsonObject, null, J.Int(op.Params, "to")), ct);
                    if (!J.Bool(answer, "moved")) return new Outcome("unchanged", null, J.Int(answer, "version"));
                    version = J.Int(answer, "version");
                    history = version is { } v ? await HistoryId(rid, v, who.Id, ct) : null;
                    break;
                }
                default:
                    return new Outcome("failed", "عملیات گروهی شناخته نیست.");
            }
        }
        catch (ApiException e)
        {
            return new Outcome("failed", Reason(e));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "bulk {Bulk}: record {Record} failed", op.Id, rid);
            // the change may have been saved before what failed: its history row tells
            if (op.Action is not ("set" or "delete") || expected is not { } ev || await HistoryId(rid, ev + 1, who.Id, ct) is not { } h)
                return new Outcome("failed", Unexpected);
            history = h;
            version = ev + 1;
        }
        return new Outcome("done", null, version, history, comment);
    }

    private Task<long?> HistoryId(Guid recordId, int version, Guid by, CancellationToken ct) =>
        db.Scalar<long?>("select max(id) from forms.record_history where record_id = @recordId and version = @version and changed_by = @by",
            new { recordId, version, by }, ct);

    /// <summary>Why a record failed, in Persian: one reason for a record that does not exist and one the person may not read
    /// (no existence leak), one for a record changed since they chose it, the field messages of a refused save.</summary>
    public static string Reason(ApiException e) => e.Status switch
    {
        404 => NotReadable,
        409 when e.Code == "form_version_changed" => NewerVersion,
        409 when e.Code == "in_case" => e.Message,
        409 => Changed,
        422 when e.Errors is { Count: > 0 } errors => string.Join(" ", errors.Values.SelectMany(v => v).Distinct().Take(3)) is { Length: > 0 } text
            ? text.Length > 500 ? text[..499] + "…" : text : e.Message,
        _ => e.Message,
    };

    /// <summary>
    /// Ends an operation, once (whoever moves it out of queued/running): the records left are reported as not done, the
    /// outcome is audited by <paramref name="who"/> (the system when it ends without the person), and the person who started
    /// it, unless they cancelled it themselves or are no longer active, gets one notification with the outcome and the way
    /// to the report. The watchers get theirs from the digest, once the operation's records are quiet, whoever ends it. With <paramref name="stoppedJob"/> (the state of
    /// its job, for the audit) it ends the operation only while that job is still stopped: a job the queue's operator gave
    /// back meanwhile («تلاش دوباره») carries the operation on instead. Returns whether it ended it.
    /// </summary>
    private async Task<bool> Finish(UserContext who, FormRow? form, BulkRow op, string status, string? reason, string? error, Notifier notifier,
        CancellationToken ct, string? stoppedJob = null)
    {
        var finished = await db.Tx(async (c, tx) =>
        {
            var won = await c.ExecuteScalarAsync<bool?>(tx.Cmd("""
                update forms.bulk_ops o set status = @status, error = @error, finished_at = now(), started_at = coalesce(started_at, now())
                where o.id = @id and o.status in ('queued', 'running')
                  and (not @stopped or not exists (select 1 from core.jobs j where j.id = o.job_id and j.status in ('queued', 'running')))
                returning true
                """, new { id = op.Id, status, error, stopped = stoppedJob is not null }, ct));
            if (won != true) return false;
            // the records still waiting first, then the one being changed: a run that takes up a record meanwhile finds it
            // settled (Step checks the row it takes), and one it took before is of unknown outcome
            await Settle(op.Id, ["pending"], "skipped", reason ?? CancelledItem, ct);
            await Settle(op.Id, ["running"], "failed", Unknown, ct);
            var o = await c.QueryFirstAsync<BulkRow>(tx.Cmd($"select {OpCols} where o.id = @id", new { id = op.Id }, ct));
            var auditAction = status switch { "done" => "records.bulk_finished", "cancelled" => "records.bulk_cancelled", _ => "records.bulk_failed" };
            await audit.Write(who, auditAction, "form", op.FormId.ToString(), new
            {
                form = form?.Key, bulk = op.Id, action = op.Action, o.Total, o.Succeeded, o.Unchanged, o.Failed, o.Skipped, error, job = stoppedJob,
            }, form?.WorkspaceId, tx, ct);
            if (form is null) return true;
            // the watchers' notifications follow from the digest once the records are quiet (Collaboration.Bulk), whoever ends
            // it; the person hears how it ended, unless it ended without them (their account disabled meanwhile)
            var active = await c.ExecuteScalarAsync<bool>(tx.Cmd(
                "select exists (select 1 from iam.users where id = @id and status = 'active' and deleted_at is null)", new { id = op.CreatedBy }, ct));
            if (status != "cancelled" && active)
                await notifier.Add(tx, new NotificationInput(op.CreatedBy, "forms.bulk",
                    status == "done" ? $"عملیات گروهی روی «{form.Title}» پایان یافت" : $"عملیات گروهی روی «{form.Title}» متوقف شد",
                    OutcomeText(o, error), $"/forms/{form.Id}/records?bulk={op.Id}", new { formId = form.Id, bulkId = op.Id }), ct);
            return true;
        }, ct);
        if (finished)
            try { await notifier.Flush(); }
            catch (Exception e) { log.LogDebug(e, "bulk: live push failed"); }
        return finished;
    }

    /// <summary>
    /// Finishes the operations whose job ended without finishing them — the queue's operator cancelled it (Admin → صف →
    /// لغو) or stopped it while it ran, its attempts ran out, it failed or it is gone — as stopped (cancelled when the
    /// person had asked for that): the records left are reported as not done, the stop is audited (with the job's state),
    /// the watchers hear of what was changed and the person who started it is told. Until then the operation is under way;
    /// a job given back to the queue before this runs carries it on. Run every minute by <see cref="BulkSweepJob"/>; returns
    /// how many it finished.
    /// </summary>
    public async Task<int> FinishStopped(Notifier notifier, CancellationToken ct = default)
    {
        var stopped = (await db.Query<BulkRow>($"""
            select {OpCols} where o.status in ('queued', 'running') and (j.id is null or j.status not in ('queued', 'running'))
            order by o.created_at, o.id limit 100
            """, ct: ct)).ToList();
        var n = 0;
        foreach (var op in stopped)
        {
            var form = await forms.Get(op.FormId, ct);
            var (status, reason, error) = form is null ? ("failed", FormGone, FormGone)
                : op.CancelRequested ? ("cancelled", CancelledItem, (string?)null)
                : ("failed", StalledItem, Stalled);
            try
            {
                if (await Finish(UserContext.System(), form, op, status, reason, error, notifier, ct, op.JobStatus ?? "missing")) n++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "bulk {Bulk}: could not finish the stopped operation", op.Id);
            }
        }
        return n;
    }

    /// <summary>«۴۸ رکورد انجام شد، ۲ ناموفق.»</summary>
    private static string OutcomeText(BulkRow o, string? error)
    {
        var parts = new List<string> { $"{Fa(o.Succeeded)} رکورد انجام شد" };
        if (o.Unchanged > 0) parts.Add($"{Fa(o.Unchanged)} بدون تغییر");
        if (o.Failed > 0) parts.Add($"{Fa(o.Failed)} ناموفق");
        if (o.Skipped > 0) parts.Add($"{Fa(o.Skipped)} انجام نشد");
        return string.Join("، ", parts) + "." + (error is null ? "" : " " + error);
    }
}

/// <summary>
/// «forms.bulk» (lane engine): a bulk change (<see cref="BulkOps"/>), a few records per run; it continues itself at once
/// until its records are done or it is cancelled.
/// </summary>
public sealed class BulkJob(BulkOps bulk, Notifier notifier, ILogger<BulkJob> log) : IJobHandler
{
    public const string KindName = BulkOps.Kind;
    public string Kind => KindName;
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var more = await bulk.Step(job.Get<Guid>("bulkId"), notifier, ct);
        try { await notifier.Flush(); }
        catch (Exception e) { log.LogDebug(e, "bulk: live push failed"); }
        return more ? JobOutcome.Continue(TimeSpan.Zero) : JobOutcome.Done();
    }
}

/// <summary>«forms.bulk.sweep» (every minute, lane engine): operations whose job ended without finishing them are finished as
/// stopped (<see cref="BulkOps.FinishStopped"/>).</summary>
public sealed class BulkSweepJob(BulkOps bulk, Notifier notifier) : IJobHandler
{
    public const string KindName = "forms.bulk.sweep";
    public string Kind => KindName;
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct) =>
        JobOutcome.Done(new JsonObject { ["finished"] = await bulk.FinishStopped(notifier, ct) });
}

/// <summary>«forms.bulk.cleanup» (daily, lane system): finished operations and their reports older than <see cref="BulkOps.KeepDays"/>.</summary>
public sealed class BulkCleanupJob(Db db) : IJobHandler
{
    public const string KindName = "forms.bulk.cleanup";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var removed = await db.Exec("delete from forms.bulk_ops where finished_at < now() - make_interval(days => @days)", new { days = BulkOps.KeepDays }, ct);
        return JobOutcome.Done(new JsonObject { ["removed"] = removed });
    }
}
