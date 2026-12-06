using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// The inquiries of one save or check of a record through the API: <see cref="RecordStore.SaveCore"/> asks for those that are
/// due and have no outcome yet (<see cref="InquiriesDue"/>, its transaction rolls back), the caller makes them outside any
/// transaction (<see cref="RecordStore"/>.Inquire: no connection is held while a service answers, and each call is audited
/// whatever the save does next) and tries again with their outcomes.
/// </summary>
internal sealed class InquiryRun(string mode)
{
    /// <summary>save | validate (the audit record says which)</summary>
    public string Mode { get; } = mode;
    /// <summary>The stored version of the record the outcomes were made for (0 for a new record): a record changed
    /// meanwhile is asked about again.</summary>
    public int? Version { get; set; }
    /// <summary>Each inquiry's outcome with the values it was made with (<see cref="InquiryDue.Sent"/>): an outcome answers
    /// for those values only.</summary>
    public Dictionary<string, (string Sent, InquiryAnswer Answer)> Outcomes { get; } = new(StringComparer.Ordinal);
}

/// <summary>An inquiry a save needs, the record's values it is made with and, as text, the values of the fields it reads
/// (sends, or compares its answer with).</summary>
internal sealed record InquiryDue(InquiryDef Def, IReadOnlyDictionary<string, JsonNode?> Values, string Sent);

/// <summary>Thrown by <see cref="RecordStore.SaveCore"/> when inquiries are due (see <see cref="InquiryRun"/>).</summary>
internal sealed class InquiriesDue(IReadOnlyList<InquiryDue> due, int version) : Exception("inquiries are due")
{
    public IReadOnlyList<InquiryDue> Due { get; } = due;
    public int Version { get; } = version;
}

public sealed partial class RecordStore
{
    /// <summary>The message of a failed inquiry that blocks saving.</summary>
    public static string InquiryFailed(string label) => $"استعلام «{label}» انجام نشد؛ کمی بعد دوباره تلاش کنید.";

    private async Task<ConditionContext> ConditionContextOf(UserContext who, CancellationToken ct) =>
        who.User is { } u ? (await access.Principals(u.Id, ct)).Context(who.Ip) : new ConditionContext();

    /// <summary>The fields a condition names (people's and the environment's refs left out).</summary>
    private static IEnumerable<string> ConditionFields(JsonNode? condition)
    {
        var names = new List<string>();
        Condition.Validate(condition, name => { names.Add(name); return true; });
        return names.Where(n => !n.StartsWith("user.", StringComparison.Ordinal) && !n.StartsWith("env.", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal);
    }

    /// <summary>The SQL of a field as uniqueness compares it (people, units and lookups by their id or value).</summary>
    private static string UniqueSql(FieldDef f) =>
        f.Type is "user" or "group" or "orgUnit" or "lookup" ? RecordSecurity.FieldSql(f, "r.data").Sql : $"(r.data->>{RecordSecurity.Lit(f.Key)})";

    private static string UniqueMessage(FieldDef f, IReadOnlyList<FieldDef> partners)
    {
        if (f.UniqueMessage is { } own) return own;
        if (partners.Count == 0) return $"«{f.Label}» تکراری است؛ این مقدار پیش‌تر ثبت شده است.";
        var labels = new[] { f }.Concat(partners).Select(x => $"«{x.Label}»").ToList();
        return $"ترکیب {string.Join("، ", labels.Take(labels.Count - 1))} و {labels[^1]} تکراری است؛ این ترکیب پیش‌تر ثبت شده است.";
    }

    /// <summary>This record as a row of forms.records for the SQL of a condition (<see cref="ConditionSql"/>): its data, its
    /// status and the columns system fields read, as they will be once it is saved.</summary>
    private static string SelfRow(DynamicParameters args, string p, UserContext who, RecordRow? existing, JsonObject data, string status)
    {
        args.Add(p + "data", new Jsonb(data));
        args.Add(p + "status", status);
        args.Add(p + "number", existing?.Number);
        args.Add(p + "title", existing?.Title);
        args.Add(p + "created", existing?.CreatedAt ?? DateTime.UtcNow);
        args.Add(p + "createdBy", existing is null ? who.User?.Id : existing.CreatedBy);
        args.Add(p + "owner", existing is null ? who.User?.Id : existing.OwnerId);
        args.Add(p + "unit", existing is null ? who.User?.OrgUnitId : existing.OrgUnitId);
        args.Add(p + "by", who.User?.Id);
        return $"(select @{p}data::jsonb as data, @{p}status::text as status, @{p}number::text as number, @{p}title::text as title, " +
               $"@{p}created::timestamptz as created_at, now() as updated_at, @{p}createdBy::uuid as created_by, @{p}owner::uuid as owner_id, " +
               $"@{p}unit::uuid as org_unit_id, @{p}by::uuid as updated_by)";
    }

    /// <summary>
    /// Uniqueness in the record's version: a field marked unique — with <see cref="FieldDef.UniqueWith"/>, the combination of
    /// its value and theirs (an empty one is a value of the combination too) — repeats on no other live record (not a draft) of
    /// the form; with <see cref="FieldDef.UniqueWhere"/> only among the records the condition holds for, and only when it holds
    /// for this one — decided by the same SQL over this record's values, so both sides read it alike. Each value (combination)
    /// is checked under an advisory lock: two saves of it at once run one after the other.
    /// </summary>
    /// <param name="skipSensitive">no answer for a uniqueness that reads a field sensitive in the record's version or in
    /// <paramref name="current"/> (a check without saving is no silent oracle on values the person may not read)</param>
    private async Task CheckUnique(NpgsqlTransaction tx, UserContext who, Guid formId, RecordRow? existing, ParsedSchema schema, JsonObject data, string status,
        Dictionary<string, string[]> errors, CancellationToken ct, bool skipSensitive = false, ParsedSchema? current = null)
    {
        ConditionContext? ctx = null;
        var n = 0;
        foreach (var f in schema.Fields.Where(f => f.Unique && !f.IsList))
        {
            var text = KeyText(f, data[f.Key]);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var partners = (f.UniqueWith ?? []).Select(schema.Field).OfType<FieldDef>()
                .Where(p => p != f && !p.IsList && FieldTypes.Scalar.Contains(p.Type)).ToList();
            var where = f.UniqueWhere;
            if (skipSensitive)
            {
                var involved = new List<FieldDef> { f };
                involved.AddRange(partners);
                if (where is not null) involved.AddRange(ConditionFields(where).Select(schema.Field).OfType<FieldDef>());
                if (involved.Any(x => RecordSecurity.SensitiveDef(x, current?.Field(x.Key)) is not null)) continue;
            }
            var u = $"u{n++}";
            var args = new DynamicParameters();
            args.Add("formId", formId);
            args.Add("id", existing?.Id ?? Guid.Empty);
            args.Add(u, text);
            var match = new StringBuilder($"core.fa_normalize({UniqueSql(f)}) = core.fa_normalize(@{u}::text)");
            var lockKey = new StringBuilder($"{formId}:{f.Key}:{PersianText.Normalize(text)}");
            for (var p = 0; p < partners.Count; p++)
            {
                var partnerText = KeyText(partners[p], data[partners[p].Key]);
                args.Add($"{u}p{p}", partnerText);
                match.Append($" and coalesce(core.fa_normalize({UniqueSql(partners[p])}), '') = coalesce(core.fa_normalize(@{u}p{p}::text), '')");
                lockKey.Append('|').Append(partners[p].Key).Append('=').Append(partnerText is null ? "" : PersianText.Normalize(partnerText));
            }
            var self = "";
            if (where is not null)
            {
                ctx ??= await ConditionContextOf(who, ct);
                var cond = new ConditionSql(name => RecordSecurity.Resolve(schema, name, allowSensitive: true), ctx, args, $"{u}w")
                    .Compile(RecordSecurity.NormalizeCondition(where, schema));
                match.Append($" and {cond}");
                self = $"coalesce((select {cond} from {SelfRow(args, $"{u}s", who, existing, data, status)} r), false) and ";
            }
            await tx.Connection!.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = lockKey.ToString() }, ct));
            var dup = await tx.Connection!.ExecuteScalarAsync<bool>(tx.Cmd($"""
                select {self}exists(select 1 from forms.records r where r.form_id = @formId and r.id <> @id and r.deleted_at is null
                  and r.status <> 'draft' and {match})
                """, args, ct));
            if (dup) errors[f.Key] = [UniqueMessage(f, partners)];
        }
    }

    /// <summary>
    /// The named checks of the record's version (<see cref="FormSettingsDef.Checks"/>): an RQL count each over the live
    /// records (not drafts) of another form (or of this one, the record itself left out) that match its condition and hold this
    /// record's values in its match fields. The count is the form's rule, as uniqueness is, so it reads every record — it is
    /// not a list of what the person may read; what it answers is only the check's message, never a count or a record, and
    /// it never reads a field that is sensitive (in any version) or hidden from anyone in the counted form (the linter
    /// refuses them; a check that comes to need one, or whose form is gone, refuses saving with a message that names it).
    /// </summary>
    private async Task RunChecks(NpgsqlTransaction tx, UserContext who, FormRow form, RecordRow? existing, ParsedSchema schema, ParsedSchema current,
        JsonObject data, SaveMode mode, Dictionary<string, string[]> errors, CancellationToken ct, bool skipSensitive = false)
    {
        var checks = schema.Settings.Checks;
        if (checks.Count == 0) return;
        ConditionContext? ctx = null;
        for (var i = 0; i < checks.Count; i++)
        {
            var check = checks[i];
            var at = check.Field is { } shown && schema.Field(shown) is not null ? shown : "_";
            void Fail(string why) => errors.TryAdd(at, [$"بررسی «{check.Label}» انجام نشد: {why}"]);

            // the values the count is keyed on: a check whose match has no value yet does not run
            var pairs = new List<(CheckMatchDef Pair, JsonNode Value)>();
            var runs = true;
            foreach (var pair in check.Match)
            {
                var own = schema.Field(pair.Value);
                // a check does not answer for sensitive values the person may not read (no silent oracle on them)
                if (own is null || (skipSensitive && RecordSecurity.SensitiveDef(own, current.Field(own.Key)) is not null)) { runs = false; break; }
                var value = RecordSecurity.ConditionValue(own, data[own.Key]);
                if (FormValidator.Empty(value)) { runs = false; break; }
                pairs.Add((pair, value!));
            }
            if (!runs) continue;

            // the counted form, read by its current version as its list reads it
            var target = check.Form is null || check.Form == form.Key ? form : await forms.GetByKey(check.Form, ct);
            if (target is null || target.CurrentVersion is null) { Fail($"فرم «{check.Form}» پیدا نشد یا منتشر نشده است."); continue; }
            var targetSchema = target.Id == form.Id ? current : (await forms.Current(target, ct)).Parsed;
            var closed = new HashSet<string>(await security.SensitiveInAnyVersion(target, targetSchema, ct), StringComparer.Ordinal);
            closed.UnionWith(targetSchema.Fields.Where(f => f.Access is { HiddenFor.Count: > 0 }).Select(f => f.Key));
            var fields = RecordQuery.RqlFields(targetSchema, canSensitive: false, closed);

            var all = new JsonArray();
            if (check.Where is { } text)
            {
                var parsed = await Rql.ParseResolved(db, access, UserContext.System(), text, fields, DateTime.UtcNow, ct);
                if (!parsed.Ok) { Fail(parsed.Errors[0].Message); continue; }
                if (parsed.Condition is { } where) all.Add(where.DeepClone());
            }
            var usable = true;
            foreach (var (pair, value) in pairs)
            {
                if (fields.FirstOrDefault(f => f.Key == pair.Field) is not { Filterable: true })
                {
                    Fail($"فیلد «{pair.Field}» در فرم «{target.Title}» برای بررسی در دسترس نیست.");
                    usable = false;
                    break;
                }
                all.Add(new JsonObject { ["field"] = pair.Field, ["op"] = value is JsonArray ? "in" : "eq", ["value"] = value.DeepClone() });
            }
            if (!usable) continue;

            ctx ??= await ConditionContextOf(who, ct);
            var args = new DynamicParameters();
            var condition = new ConditionSql(name => RecordSecurity.Resolve(targetSchema, name, allowSensitive: false), ctx, args, $"ck{i}_")
                .Compile(RecordSecurity.NormalizeCondition(new JsonObject { ["all"] = all }, targetSchema));
            var most = check.Most;
            var least = check.Min;
            args.Add("tf", target.Id);
            args.Add("self", existing?.Id ?? Guid.Empty);
            // only as many as the limits need: more than the most, or the least
            args.Add("cap", Math.Max(1, Math.Max((most ?? 0) + 1, least ?? 0)));
            if (mode != SaveMode.Check)
            {
                // two saves keyed on the same values run one after the other (the second counts the first)
                var key = $"check:{target.Id}:{check.Key}:" + string.Join("|", pairs.Select(p => p.Value is JsonArray a
                    ? string.Join(",", a.Select(J.Text).OfType<string>().Select(PersianText.Normalize).Order(StringComparer.Ordinal))
                    : PersianText.Normalize(J.Text(p.Value) ?? "")));
                await tx.Connection!.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@key, 0))", new { key }, ct));
            }
            var found = await tx.Connection!.ExecuteScalarAsync<long>(tx.Cmd($"""
                select count(*) from (select 1 from forms.records r where r.form_id = @tf and r.deleted_at is null and r.status <> 'draft'
                  and r.id <> @self and {condition} limit @cap) x
                """, args, ct));
            if ((most is { } mx && found > mx) || (least is { } mn && found < mn)) errors.TryAdd(at, [check.Message]);
        }
    }

    /// <summary>
    /// The inquiries of the record's version (<see cref="FormSettingsDef.Inquiries"/>) a save through the API makes: one is due
    /// when the record is submitted for the first time or a field it reads (sends, or compares its answer with in OkIf)
    /// changed, and every field it sends holds a value (a check without saving does not make one that reads a value
    /// sensitive for the person). Due inquiries without an outcome for this version of the record and these values are asked
    /// for (<see cref="InquiriesDue"/>); the outcomes refuse the save with the inquiry's message (a refusal), or when the
    /// service failed and the inquiry blocks on errors.
    /// </summary>
    private static void ApplyInquiries(InquiryRun run, RecordRow? existing, ParsedSchema schema, ParsedSchema current, JsonObject stored, JsonObject data,
        Dictionary<string, string[]> errors, bool skipSensitive)
    {
        var due = new List<InquiryDue>();
        foreach (var def in schema.Settings.Inquiries)
        {
            var sends = def.Sends.Select(schema.Field).ToList();
            if (sends.Any(f => f is null || FormValidator.Empty(data[f.Key]))) continue;
            var compared = string.IsNullOrWhiteSpace(def.OkIf) ? Enumerable.Empty<FieldDef>() : ExprRunner.Compile(def.OkIf).Identifiers.Select(schema.Field).OfType<FieldDef>();
            var reads = sends.OfType<FieldDef>().Concat(compared).Distinct().ToList();
            var fresh = existing is null || existing.Status == "draft" || reads.Any(f => !JsonNode.DeepEquals(stored[f.Key], data[f.Key]));
            if (!fresh) continue;
            if (skipSensitive && reads.Any(f => RecordSecurity.SensitiveDef(f, current.Field(f.Key)) is not null)) continue;
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var (k, v) in data) values[k] = v?.DeepClone();
            due.Add(new InquiryDue(def, values, string.Join('\u001f', reads.Select(f => $"{f.Key}={data[f.Key]?.ToJsonString()}"))));
        }
        if (due.Count == 0) return;
        var version = existing?.Version ?? 0;
        bool Known(InquiryDue d) => run.Version == version && run.Outcomes.TryGetValue(d.Def.Key, out var o) && o.Sent == d.Sent;
        if (due.Any(d => !Known(d))) throw new InquiriesDue(due.Where(d => !Known(d)).ToList(), version);
        foreach (var d in due)
        {
            var at = d.Def.Field is { } shown && schema.Field(shown) is not null ? shown : "_";
            switch (run.Outcomes[d.Def.Key].Answer.Outcome)
            {
                case InquiryOutcome.Refused:
                    errors.TryAdd(at, [d.Def.Message]);
                    break;
                case InquiryOutcome.Failed when d.Def.BlockOnError:
                    errors.TryAdd(at, [InquiryFailed(d.Def.Label)]);
                    break;
            }
        }
    }

    /// <summary>Runs <paramref name="attempt"/> (a save or check in a transaction of its own), and when inquiries are due makes
    /// them outside it and tries again — a record changed meanwhile is asked about again, twice at most.</summary>
    private async Task<T> WithInquiries<T>(UserContext who, FormRow form, Guid? recordId, InquiryRun run, Func<Task<T>> attempt, CancellationToken ct)
    {
        for (var round = 0; ; round++)
        {
            try { return await attempt(); }
            catch (InquiriesDue due)
            {
                if (round >= 2) throw ApiException.Conflict("این رکورد در این فاصله تغییر کرد؛ صفحه را دوباره بارگذاری کنید و دوباره ثبت کنید.", "version_conflict");
                await Inquire(who, form, recordId, run, due, ct);
            }
        }
    }

    /// <summary>Makes the due inquiries (at once, each within its own time limit) and audits each call — who asked, which
    /// inquiry of which form or record, how it ended and in how long; never the values sent or received.</summary>
    private async Task Inquire(UserContext who, FormRow form, Guid? recordId, InquiryRun run, InquiriesDue due, CancellationToken ct)
    {
        var service = inquiries.FirstOrDefault();
        if (run.Version != due.Version) run.Outcomes.Clear();
        run.Version = due.Version;
        var answers = await Task.WhenAll(due.Due.Select(d => Ask(service, who, form, recordId, d, run.Mode, ct)));
        for (var i = 0; i < due.Due.Count; i++) run.Outcomes[due.Due[i].Def.Key] = (due.Due[i].Sent, answers[i]);
    }

    private async Task<InquiryAnswer> Ask(IFormInquiries? service, UserContext who, FormRow form, Guid? recordId, InquiryDue d, string mode, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var answer = new InquiryAnswer(InquiryOutcome.Failed, Code: "unavailable");
        try
        {
            if (service is not null)
                answer = await service.Run(new InquiryCall(d.Def.Key, d.Def.Label, d.Def.Connection, d.Def.Method, d.Def.Path, d.Def.Body, d.Def.OkIf,
                    d.Def.TimeoutSeconds, d.Values, who.User?.Id), ct);
            return answer;
        }
        catch (OperationCanceledException)
        {
            answer = new InquiryAnswer(InquiryOutcome.Failed, Code: "cancelled");
            throw;
        }
        catch (Exception e)
        {
            answer = new InquiryAnswer(InquiryOutcome.Failed, Code: e.GetType().Name);
            return answer;
        }
        finally
        {
            await audit.Write(who, "record.inquiry", recordId is null ? "form" : "record", (recordId ?? form.Id).ToString(), new
            {
                form = form.Key,
                inquiry = d.Def.Key,
                label = d.Def.Label,
                connection = d.Def.Connection,
                mode,
                outcome = answer.Outcome switch { InquiryOutcome.Passed => "passed", InquiryOutcome.Refused => "refused", _ => "failed" },
                status = answer.Status,
                code = answer.Code,
                ms = watch.ElapsedMilliseconds,
                fields = d.Def.Sends,
            }, form.WorkspaceId, ct: CancellationToken.None);
        }
    }
}
