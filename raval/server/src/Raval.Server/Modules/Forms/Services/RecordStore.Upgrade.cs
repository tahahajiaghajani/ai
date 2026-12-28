using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>A pair of a move's mapping: the value of field <paramref name="From"/> of a record's older version — a field the
/// current version no longer has (removed or renamed) — goes into field <paramref name="To"/>, one the current version added.</summary>
public sealed record FieldMove(string? From, string? To);

/// <summary>
/// <c>POST /api/forms/{id}/records/{rid}/upgrade</c> (<see cref="RecordStore.Upgrade"/>): <paramref name="Mapping"/> carries
/// values of fields the current version no longer has into fields it added; <paramref name="Values"/> gives fields the
/// current version added (to the record's version) a value, as an edit would; <paramref name="Version"/> is the record's
/// version the person saw and <paramref name="FormVersion"/> the form's current version they saw (409 when either changed).
/// </summary>
public sealed record UpgradeInput(List<FieldMove>? Mapping = null, JsonObject? Values = null, int? Version = null, int? FormVersion = null);

/// <summary>A move of a record to the current version that <see cref="RecordStore.SaveCore"/> makes: decided for the record's
/// version <paramref name="From"/> and the current version <paramref name="To"/> (both checked again under the record's lock).
/// <paramref name="Edit"/>: the person's edit saved on the current version (otherwise the move alone, history action
/// «upgrade»). <paramref name="Optional"/>: a move the form's settings make on an edit — when it may not be made for the
/// person, the record is saved under its own version, as before.</summary>
internal sealed record RecordMove(int From, int To, IReadOnlyList<FieldMove> Mapping, bool Edit, bool Optional = false);

/// <summary>A record's data as the current version holds it (<see cref="RecordStore.PrepareMove"/>).</summary>
internal sealed record MovedRecord(int From, int To, ParsedSchema FromSchema, JsonObject Data, bool Edit);

/// <summary>
/// Moving records to the current version of their form (docs/spec/MODULES.md §1, «Record versions»). A record keeps the
/// version it was saved under; a move gives it the current one, so the fields, rules and calculations people fill the
/// form by now apply to it: values of fields both versions have are kept (normalized when the type changed within the same
/// kind of value; a table keeps the cells it still has), a mapping carries values of fields the current version no longer
/// has into fields it added, fields it added get their fixed default (a default expression is decided on create only), and
/// the rest is no longer in the record — every value stays in its history, under the action «upgrade» with
/// <see cref="VersionKey"/> { from, to }. The record is then checked by the current version (submitted ones; drafts are
/// not) like any save, through <see cref="SaveCore"/>: field access, read-only rules, unique values, references, the
/// record's lock and optimistic version, history, audit and automation. A move never shows a value to more people than its
/// version did, nor more of it: when the current version no longer marks a field sensitive, masks it less (the last four
/// characters of a value masked whole) or no longer hides it from someone, only a person who designs the form
/// (ManageLists) and reads the value moves such a record, and a sensitive value never goes into another field that would
/// show more of it. Records of a process case keep their version (the case's tasks name it).
/// </summary>
public sealed partial class RecordStore
{
    /// <summary>The history key of a move: { from, to } form versions.</summary>
    public const string VersionKey = "$formVersion";
    public const string VersionLabel = "نسخهٔ فرم";
    public const int MaxMapping = 100;
    private const string NotMoved = "این رکورد به نسخهٔ فعلی فرم منتقل نشد.";
    public const string InCase = "این رکورد به یک پرونده متصل است؛ کارهای پرونده با نسخهٔ خود فرم پیش می‌روند و رکورد به نسخهٔ تازه منتقل نمی‌شود.";

    internal static ApiException StaleVersion() => new(409, "form_version_changed",
        "نسخهٔ فرم یا خود این رکورد در این فاصله تغییر کرده است؛ صفحه را دوباره بارگذاری کنید.");

    // ================================================================== deciding a move

    /// <summary>What the person moving a record may read and change: field access by the rules of the record's version and the
    /// current one (<paramref name="FromAccess"/>) and by the current one alone (<paramref name="ToAccess"/>), ViewSensitive and
    /// ManageLists on the record.</summary>
    internal sealed record Mover(IReadOnlyDictionary<string, string> FromAccess, IReadOnlyDictionary<string, string> ToAccess, bool CanSensitive,
        bool CanManage);

    private async Task<Mover> MoverOf(UserContext who, FormRow form, RecordRow row, ParsedSchema from, ParsedSchema to, CancellationToken ct)
    {
        var perms = who.IsSystem ? Perms.All : await security.RecordPerms(who, form, row.SecurableId, ct);
        return new Mover(await security.FieldAccess(who, from, to, ct), await security.FieldAccess(who, to, ct),
            who.IsSystem || perms.Has(Perm.ViewSensitive), who.IsSystem || perms.Has(Perm.ManageLists));
    }

    /// <summary>A record's data as the current version holds it, and why it may not move (field key → Persian reasons).</summary>
    internal sealed class MovePlan
    {
        public JsonObject Data { get; } = [];
        public Dictionary<string, List<string>> Refusals { get; } = new(StringComparer.Ordinal);
        /// <summary>Fields of the record's version whose value the current version has no place for (kept in the history).</summary>
        public List<FieldDef> Dropped { get; } = [];
        /// <summary>Values carried into another field by the mapping.</summary>
        public List<(FieldDef From, FieldDef To)> Mapped { get; } = [];

        public void Refuse(string key, string message)
        {
            if (!Refusals.TryGetValue(key, out var list)) Refusals[key] = list = [];
            if (!list.Contains(message)) list.Add(message);
        }

        public Dictionary<string, string[]> Errors() => Refusals.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>What kind of value a field holds: a value carries over only into a field of the same kind (a text into a number
    /// is normalized and checked; a text into a file, a person into a table or a system value into a person's field is not).</summary>
    public static string Family(string type) => type switch
    {
        "grid" => "grid",
        "lookup" => "lookup",
        "hidden" => "hidden",
        _ when FieldTypes.Files.Contains(type) => "files",
        _ when FieldTypes.Principals.Contains(type) => "people",
        _ => "value",
    };

    /// <summary>
    /// The data of a record saved under <paramref name="from"/> as <paramref name="to"/> (the current version) holds it, for
    /// <paramref name="mover"/>: values of fields both versions have; values the <paramref name="mapping"/> carries from a field
    /// of the record's version the current one no longer has into one it added (pairs that do not fit this record's version
    /// are passed over); fixed defaults of fields the current version added. A field hidden for the mover is decided without
    /// its value — a pair taking it, or a version that would show it to someone its version hid it from, refuses the move
    /// whether it holds anything or not — so neither the refusals nor a move tell them whether it is empty. Pure: the caller
    /// decides with the record locked.
    /// </summary>
    internal static MovePlan Plan(JsonObject data, ParsedSchema from, ParsedSchema to, IReadOnlyList<FieldMove> mapping, Mover mover)
    {
        var plan = new MovePlan();
        var pairs = new Dictionary<string, FieldDef>(StringComparer.Ordinal);
        foreach (var m in mapping)
        {
            if (m.From is not { } s || m.To is not { } t || from.Field(s) is not { } was || to.Field(s) is not null) continue;
            if (to.Field(t) is not { } f || from.Field(t) is not null) continue;
            if (!pairs.TryAdd(t, was)) plan.Refuse(t, $"برای «{f.Label}» بیش از یک فیلد انتخاب شده است.");
        }
        var carried = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in to.Fields)
        {
            var mapped = pairs.TryGetValue(f.Key, out var was);
            if (!mapped) was = from.Field(f.Key);
            if (was is null)
            {
                // a field the current version added: its fixed default (a default expression is decided once, on create)
                if (!FieldTypes.Computed.Contains(f.Type) && f.Default is not null && ValueNormalizer.Normalize(f, f.Default) is { } d && !FormValidator.Empty(d))
                    plan.Data[f.Key] = d;
                continue;
            }
            if (mover.FromAccess.GetValueOrDefault(was.Key) == "hidden"
                && (mapped ? MappingProblem(was, f, mover) : (ShowsMore(was, f) || Unhides(was, f) ? LiftedFor(f) : null)) is { } blind)
            {
                plan.Refuse(mapped ? f.Key : was.Key, blind);
                continue;
            }
            var value = data[was.Key];
            if (FormValidator.Empty(value)) continue;
            if (mapped && MappingProblem(was, f, mover) is { } problem)
            {
                plan.Refuse(f.Key, problem);
                continue;
            }
            // another kind of value: it stays in the history (Dropped below)
            if (Carry(was, f, value!) is not { } moved) continue;
            if (Lifted(was, f, value!, moved, mapped, mover) is { } lifted)
            {
                plan.Refuse(mapped ? f.Key : was.Key, lifted);
                continue;
            }
            plan.Data[f.Key] = moved;
            carried.Add(was.Key);
            if (mapped) plan.Mapped.Add((was, f));
        }
        foreach (var (k, v) in data)
            if (!carried.Contains(k) && !FormValidator.Empty(v) && from.Field(k) is { } gone) plan.Dropped.Add(gone);
        return plan;
    }

    /// <summary>Why a pair of the mapping does not take <paramref name="was"/> into <paramref name="f"/> for this person: a
    /// field the system fills, another kind of value, a field they may not change or a value they may not read.</summary>
    private static string? MappingProblem(FieldDef was, FieldDef f, Mover mover)
    {
        if (FieldTypes.Computed.Contains(f.Type) || f.Type == "hidden") return $"«{f.Label}» را سامانه پر می‌کند و مقداری به آن منتقل نمی‌شود.";
        if (was.Type == "hidden") return $"مقدار «{was.Label}» را سامانه نگه می‌دارد و به فیلد دیگری منتقل نمی‌شود.";
        if (Family(was.Type) != Family(f.Type)) return $"مقدار «{was.Label}» در «{f.Label}» جا نمی‌گیرد.";
        if (mover.ToAccess.GetValueOrDefault(f.Key) is "hidden" or "readonly") return $"«{f.Label}» برای شما قابل ویرایش نیست.";
        if (mover.FromAccess.GetValueOrDefault(was.Key) == "hidden") return $"«{was.Label}» برای شما پنهان است.";
        return null;
    }

    /// <summary>A value of <paramref name="was"/> as <paramref name="f"/> holds it: the same value, normalized for a new type of
    /// the same kind; a table keeps the cells the current version still has. Null when the kinds differ.</summary>
    private static JsonNode? Carry(FieldDef was, FieldDef f, JsonNode value)
    {
        if (Family(was.Type) != Family(f.Type)) return null;
        if (f.Type != "grid") return was.Type == f.Type ? value.DeepClone() : ValueNormalizer.Normalize(f, value);
        if (value is not JsonArray rows) return null;
        var cells = (f.Components ?? []).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var olds = (was.Components ?? []).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var copy = new JsonObject();
            foreach (var (k, v) in row)
            {
                if (FormValidator.Empty(v) || !cells.TryGetValue(k, out var c) || !olds.TryGetValue(k, out var w) || Family(w.Type) != Family(c.Type)) continue;
                copy[k] = w.Type == c.Type ? v!.DeepClone() : ValueNormalizer.Normalize(c, v);
            }
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// Why this person may not carry a value of <paramref name="was"/> into <paramref name="f"/> as <paramref name="moved"/>
    /// (null: they may) — the current version would show it, or more of it, to people the record's version hid it from: it is
    /// not sensitive there or its mask shows more (the last four characters of a value masked whole), a cell of the table
    /// likewise, or it is no longer hidden from someone. Only a person who designs the form and reads the value decides
    /// that; a sensitive value never goes into another field (<paramref name="mapped"/>) that shows more of it.
    /// </summary>
    internal static string? Lifted(FieldDef was, FieldDef f, JsonNode value, JsonNode moved, bool mapped, Mover mover)
    {
        var unmasked = RecordSecurity.Shows(f, moved) > RecordSecurity.Shows(was, value) || UnmaskedCells(was, f, value);
        var shown = Unhides(was, f);
        if (!unmasked && !shown) return null;
        if (unmasked && mapped) return MasksLess(was);
        var reads = mover.FromAccess.GetValueOrDefault(was.Key) != "hidden"
                    && (mover.CanSensitive || (!was.Sensitive && !(was.Components ?? []).Any(c => c.Sensitive)));
        if (mover.CanManage && reads) return null;
        return LiftedFor(f);
    }

    private static string LiftedFor(FieldDef f) =>
        $"نسخهٔ فعلی «{f.Label}» را به کسانی نشان می‌دهد که نسخهٔ این رکورد از آنان پنهان می‌کرد؛ این رکورد را طراح فرم منتقل می‌کند که مقدارش را می‌بیند.";

    /// <summary>Whether <paramref name="f"/> no longer hides the field from someone <paramref name="was"/> hid it from.</summary>
    private static bool Unhides(FieldDef was, FieldDef f) =>
        (was.Access?.HiddenFor ?? []).Any(p => !(f.Access?.HiddenFor ?? []).Any(q => q.Type == p.Type && q.Id == p.Id));

    /// <summary>Why a value of a sensitive field does not go into another field: that field would show more of it.</summary>
    private static string MasksLess(FieldDef was) => $"«{was.Label}» حساس است و مقدارش فقط به فیلدی منتقل می‌شود که آن را دست‌کم به همان اندازه بپوشاند.";

    /// <summary>Whether a filled sensitive cell of the table would show more of its value under <paramref name="f"/> than under
    /// <paramref name="was"/>: a cell the move carries (both tables have it, with the same kind of value) that is not
    /// sensitive there or is masked less.</summary>
    private static bool UnmaskedCells(FieldDef was, FieldDef f, JsonNode value)
    {
        if (was.Type != "grid" || f.Type != "grid" || value is not JsonArray rows) return false;
        var olds = (was.Components ?? []).Where(c => c.Sensitive).ToDictionary(c => c.Key, StringComparer.Ordinal);
        if (olds.Count == 0) return false;
        var cells = (f.Components ?? []).ToDictionary(c => c.Key, StringComparer.Ordinal);
        foreach (var row in rows.OfType<JsonObject>())
            foreach (var (k, v) in row)
                if (!FormValidator.Empty(v) && olds.TryGetValue(k, out var w) && cells.TryGetValue(k, out var c) && Family(w.Type) == Family(c.Type)
                    && RecordSecurity.Shows(c, w.Type == c.Type ? v : ValueNormalizer.Normalize(c, v)) > RecordSecurity.Shows(w, v))
                    return true;
        return false;
    }

    /// <summary>A field the dialogs mark sensitive: it is, or a column of the table is.</summary>
    private static bool SensitiveIn(FieldDef f) => f.Sensitive || (f.Components ?? []).Any(c => c.Sensitive);

    /// <summary>Whether a field masks whole what may be plain text (the mask «all»; a table: a column masked so): a value of it
    /// goes only into a field that does too (<see cref="ShowsMore"/>; the dialogs' fields carry it as maskAll).</summary>
    private static bool MasksWhole(FieldDef f)
    {
        static bool Whole(FieldDef c) => c.Sensitive && c.Mask == "all" && Family(c.Type) is "value" or "lookup";
        return Whole(f) || (f.Type == "grid" && (f.Components ?? []).Any(Whole));
    }

    /// <summary>Whether <paramref name="f"/> may show people without ViewSensitive more of a value of <paramref name="was"/> than
    /// <paramref name="was"/> does, whatever the value (a mapping checked before any record): it is not sensitive where
    /// <paramref name="was"/> is, or masks less what may be plain text (the last four characters of a value masked whole);
    /// for a table, each sensitive cell it carries.</summary>
    internal static bool ShowsMore(FieldDef was, FieldDef f)
    {
        static bool Weaker(FieldDef w, FieldDef c) =>
            w.Sensitive && (!c.Sensitive || (w.Mask == "all" && c.Mask != "all" && Family(w.Type) is "value" or "lookup"));
        if (Weaker(was, f)) return true;
        if (was.Type != "grid" || f.Type != "grid") return false;
        var cells = (f.Components ?? []).ToDictionary(c => c.Key, StringComparer.Ordinal);
        return (was.Components ?? []).Any(w => cells.TryGetValue(w.Key, out var c) && Family(w.Type) == Family(c.Type) && Weaker(w, c));
    }

    /// <summary>
    /// The move <see cref="SaveCore"/> makes, with the record locked: the record's data as the current version holds it, or
    /// null when there is nothing to move (or an optional move may not be made for this person). The record must still have
    /// the version the move was decided for and the form the same current version (409 otherwise); a value carried into
    /// another field takes that field's read-only rules on the record. Refused with 422 and the reasons per field — reached
    /// only once <see cref="SaveCore"/> has found the person may edit the record (a 403 tells nothing of the move).
    /// </summary>
    internal async Task<MovedRecord?> PrepareMove(NpgsqlTransaction tx, UserContext who, FormRow form, RecordRow existing, RecordMove move,
        RecordSaveOptions options, CancellationToken ct)
    {
        if (existing.FormVersion != move.From || form.CurrentVersion != move.To) throw StaleVersion();
        if (move.From >= move.To) return null;
        if (existing.ProcessInstanceId is not null) return move.Optional ? null : throw new ApiException(409, "in_case", InCase);
        var from = (await forms.Version(form.Id, move.From, ct, tx))?.Parsed ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        var to = (await forms.Version(form.Id, move.To, ct, tx))?.Parsed ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        var mover = await MoverOf(who, form, existing, from, to, ct);
        var plan = Plan(existing.Data, from, to, move.Mapping, mover);
        if (plan.Refusals.Count == 0 && plan.Mapped.Count > 0)
        {
            var states = RecordSecurity.MergeStates(options.FieldStates, mover.ToAccess);
            var context = FormValidator.NeedsPerson(to) ? await ExprContext.Load(tx.Connection!, tx, who, ct) : ExprContext.Anonymous();
            var scope = FormValidator.Scope(to, validator.ApplyCalcs(to, plan.Data, context), context);
            foreach (var (was, f) in plan.Mapped)
                if (to.ByKey.TryGetValue(f.Key, out var entry) && validator.Mode(entry, scope, states).ReadOnly)
                    plan.Refuse(f.Key, $"«{f.Label}» در این رکورد فقط‌خواندنی است؛ مقدار «{was.Label}» به آن منتقل نمی‌شود.");
        }
        if (plan.Refusals.Count > 0) return move.Optional ? null : throw ApiException.Validation(plan.Errors(), NotMoved);
        return new MovedRecord(move.From, move.To, from, plan.Data, move.Edit);
    }

    /// <summary>
    /// Whether a full edit (PUT) of <paramref name="row"/> saves it under the current version. <paramref name="asked"/> is the
    /// version the page edited it on: the current one moves it (the person chose to edit it there), the record's own keeps
    /// it; any other is a stale page (409). Without it, the form's settings decide (<see cref="FormSettingsDef.EditsMove"/>:
    /// lists by default; and drafts, <see cref="FormSettingsDef.UpgradeDrafts"/>) — a move they make is optional: the record
    /// keeps its version when it may not move for this person.
    /// </summary>
    internal static RecordMove? EditMove(FormRow form, RecordRow row, int? asked)
    {
        if (form.CurrentVersion is not { } to || row.FormVersion >= to)
            return asked is { } a && a != row.FormVersion ? throw StaleVersion() : null;
        if (asked == to) return new RecordMove(row.FormVersion, to, [], Edit: true);
        if (asked == row.FormVersion) return null;
        if (asked is not null) throw StaleVersion();
        var s = form.LiveSettings;
        return s.EditsMove(form.Kind) || (row.Status == "draft" && s.UpgradeDrafts)
            ? new RecordMove(row.FormVersion, to, [], Edit: true, Optional: true)
            : null;
    }

    // ================================================================== the API

    /// <summary>
    /// Moves one record to the current version of its form, as the person (EditItems on the record, as an edit, decided
    /// before the move is; a record of an archived workspace is not changed). <see cref="UpgradeInput.Values"/> are taken only for fields the current version
    /// added to the record's version and no pair of the mapping fills. Returns { moved, version, formVersion }: moved false
    /// when the record already has the current version.
    /// </summary>
    public async Task<JsonObject> Upgrade(UserContext who, FormRow form, Guid recordId, UpgradeInput input, CancellationToken ct = default)
    {
        who.Require();
        var (row, from, _) = await Readable(who, form, recordId, ct: ct);
        var to = form.CurrentVersion ?? throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
        if (input.FormVersion is { } asked && asked != to) throw StaleVersion();
        if (row.FormVersion >= to) return new JsonObject { ["moved"] = false, ["version"] = row.Version, ["formVersion"] = row.FormVersion };
        var mapping = CleanMapping(input.Mapping);
        var current = (await forms.Version(form.Id, to, ct))?.Parsed ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        var data = new JsonObject();
        foreach (var (k, v) in input.Values ?? [])
            if (current.Field(k) is not null && from.Field(k) is null && !mapping.Any(m => m.To == k && m.From is { } s && from.Field(s) is not null && current.Field(s) is null))
                data[k] = v?.DeepClone();
        var saved = await db.Tx((c, tx) => SaveCore(tx, who, form.Id, row.FormVersion, row.Id, data,
            new RecordSaveOptions(Status: row.Status, ExpectedVersion: input.Version), SaveMode.Write, ct, new RecordMove(row.FormVersion, to, mapping, Edit: false)), ct);
        return new JsonObject { ["moved"] = true, ["version"] = saved.Version, ["formVersion"] = to, ["number"] = saved.Number };
    }

    /// <summary>A mapping as sent: trimmed pairs, at most <see cref="MaxMapping"/>, each field at most once on either side.</summary>
    internal static List<FieldMove> CleanMapping(List<FieldMove>? mapping)
    {
        if (mapping is null || mapping.Count == 0) return [];
        if (mapping.Count > MaxMapping) throw ApiException.BadRequest("نگاشت فیلدها بیش از اندازه است.");
        var list = new List<FieldMove>();
        var froms = new HashSet<string>(StringComparer.Ordinal);
        var tos = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in mapping)
        {
            var s = m.From?.Trim();
            var t = m.To?.Trim();
            if (string.IsNullOrEmpty(s) || string.IsNullOrEmpty(t)) throw ApiException.BadRequest("در نگاشت فیلدها، هر دو سو را انتخاب کنید.");
            if (s == t) throw ApiException.BadRequest("فیلدی به خودش نگاشت نمی‌شود.");
            if (!froms.Add(s)) throw ApiException.BadRequest("هر فیلد نسخهٔ پیشین فقط به یک فیلد نگاشت می‌شود.");
            if (!tos.Add(t)) throw ApiException.BadRequest("هر فیلد نسخهٔ فعلی فقط از یک فیلد پر می‌شود.");
            list.Add(new FieldMove(s, t));
        }
        return list;
    }

    /// <summary>
    /// A mapping checked against the form before any record is moved (a bulk move): each pair takes a field one of the older
    /// versions has and the current one does not, into a field of the current version of the same kind of value that the
    /// person may change (not one the system fills); a field sensitive in a version goes only into one that masks it at
    /// least as much (<see cref="ShowsMore"/>). What depends on each record (its version, its values, the read-only rules)
    /// is decided when it moves.
    /// </summary>
    public async Task<List<FieldMove>> CheckMapping(UserContext who, FormRow form, ParsedSchema current, List<FieldMove>? mapping, CancellationToken ct = default)
    {
        var list = CleanMapping(mapping);
        if (list.Count == 0) return list;
        var older = await OlderFields(form, current, ct);
        var access = await security.FieldAccess(who, current, ct);
        foreach (var m in list)
        {
            if (current.Field(m.To!) is not { } f) throw ApiException.BadRequest($"فیلد «{m.To}» در نسخهٔ فعلی فرم نیست.");
            if (current.Field(m.From!) is { } kept) throw ApiException.BadRequest($"«{kept.Label}» در نسخهٔ فعلی هم هست و مقدارش در همان فیلد می‌ماند.");
            if (!older.TryGetValue(m.From!, out var defs)) throw ApiException.BadRequest($"فیلد «{m.From}» در نسخه‌های پیشین فرم نیست.");
            var was = defs[^1];
            if (MappingProblem(was, f, new Mover(new Dictionary<string, string>(), access, true, true)) is { } problem) throw ApiException.BadRequest(problem);
            if (defs.Any(d => ShowsMore(d, f))) throw ApiException.BadRequest(MasksLess(was));
        }
        return list;
    }

    /// <summary>The fields older versions of the form have and <paramref name="current"/> does not: key → their definitions,
    /// oldest version first.</summary>
    private async Task<Dictionary<string, List<FieldDef>>> OlderFields(FormRow form, ParsedSchema current, CancellationToken ct, IEnumerable<int>? versions = null)
    {
        var result = new Dictionary<string, List<FieldDef>>(StringComparer.Ordinal);
        if (form.CurrentVersion is not { } to) return result;
        foreach (var v in (versions ?? Enumerable.Range(1, Math.Max(0, to - 1))).Where(v => v < to).Distinct().Order())
        {
            if (await forms.Version(form.Id, v, ct) is not { } older) continue;
            foreach (var f in older.Parsed.Fields)
                if (current.Field(f.Key) is null)
                {
                    if (!result.TryGetValue(f.Key, out var list)) result[f.Key] = list = [];
                    list.Add(f);
                }
        }
        return result;
    }

    /// <summary>
    /// One record as the current version would hold it, for its page: the current version's schema, the data moved and as
    /// the person may read it (masked and trimmed by the rules of both versions), the fields whose values it would no longer
    /// hold and those the current version added (fields hidden for the person left out), why it would not move for them,
    /// and what the current version asks of it (a submitted record; to fill in when editing it there) — but nothing its rules
    /// find in a field that reads a value hidden or masked for the person (<see cref="ReadingUnread"/>).
    /// </summary>
    public async Task<JsonObject> UpgradePreview(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        who.Require();
        var (row, from, _) = await Readable(who, form, recordId, ct: ct);
        if (form.CurrentVersion is not { } to || row.FormVersion >= to)
            return new JsonObject { ["from"] = row.FormVersion, ["to"] = row.FormVersion, ["upToDate"] = true };
        var (raw, current) = await forms.Version(form.Id, to, ct) ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        var mover = await MoverOf(who, form, row, from, current, ct);
        var plan = Plan(row.Data, from, current, [], mover);
        var hidden = mover.FromAccess.Concat(mover.ToAccess).Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var access = new Dictionary<string, string>(mover.ToAccess, StringComparer.Ordinal);
        foreach (var k in hidden) access[k] = "hidden";
        var masked = new List<string>();
        var shown = new VersionsReader([current, from], access).ForReader(plan.Data, mover.CanSensitive, masked);

        var errors = new JsonObject();
        if (row.Status != "draft")
        {
            var context = FormValidator.NeedsPerson(current) ? await db.Use(c => ExprContext.Load(c, null, who, ct), ct) : ExprContext.Anonymous();
            var states = RecordSecurity.MergeStates(null, mover.ToAccess);
            // what the rules find in a field that reads a value the person does not read (hidden for them, or masked) would
            // tell them something of that value: such fields are left out, as the hidden ones are
            var blind = ReadingUnread(current, hidden.Concat(masked));
            foreach (var (k, v) in validator.Validate(current, validator.ApplyCalcs(current, plan.Data, context), states, masked.ToHashSet(StringComparer.Ordinal), context))
                if (!blind.Contains(k.Split('.', 2)[0])) errors[k] = new JsonArray(v.Select(x => (JsonNode?)x).ToArray());
        }
        var refused = new JsonObject();
        foreach (var (k, v) in plan.Refusals)
        {
            // the reasons about fields hidden for the person, together under "$hidden"
            var key = hidden.Contains(k) ? "$hidden" : k;
            var list = refused[key] as JsonArray ?? (JsonArray)(refused[key] = new JsonArray());
            foreach (var x in v) list.Add((JsonNode?)x);
        }
        var canEdit = form.WorkspaceArchivedAt is null && row.ProcessInstanceId is null && await security.CanEdit(who, form, current, row, ct: ct);
        JsonArray Fields(IEnumerable<FieldDef> fields) => new(fields.Where(f => !hidden.Contains(f.Key)).DistinctBy(f => f.Key)
            .Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["type"] = f.Type, ["family"] = Family(f.Type),
                ["sensitive"] = SensitiveIn(f), ["maskAll"] = MasksWhole(f) }).ToArray());
        return new JsonObject
        {
            ["from"] = row.FormVersion,
            ["to"] = to,
            // the workflow's who, conditions and actions are its designers' (WorkflowDef.ForReaders), as on the record page
            ["schema"] = mover.CanManage ? raw.DeepClone() : WorkflowDef.ForReaders(raw).DeepClone(),
            ["data"] = shown,
            ["masked"] = new JsonArray(masked.Select(m => (JsonNode?)m).ToArray()),
            ["fieldAccess"] = StatesJson(access),
            ["dropped"] = Fields(plan.Dropped),
            ["added"] = Fields(current.Fields.Where(f => from.Field(f.Key) is null && !FieldTypes.Computed.Contains(f.Type) && f.Type != "hidden")),
            ["refused"] = refused,
            ["errors"] = errors,
            ["canMove"] = canEdit && plan.Refusals.Count == 0,
            ["inCase"] = row.ProcessInstanceId is not null,
        };
    }

    /// <summary>
    /// The fields of <paramref name="schema"/> whose rules read a value the person does not read (<paramref name="unread"/>:
    /// hidden for them, or masked) — a condition, calculation or validation of the field or of a column of it, a condition of
    /// a container around it, through other such fields' calculations too — with those values' fields themselves: what the
    /// rules find in them tells something of a value the person does not see.
    /// </summary>
    internal static HashSet<string> ReadingUnread(ParsedSchema schema, IEnumerable<string> unread)
    {
        var found = new HashSet<string>(unread, StringComparer.Ordinal);
        static IEnumerable<string?> Rules(FieldDef f) =>
            new[] { f.VisibleIf, f.RequiredIf, f.ReadOnlyIf, f.Calc, f.Validation?.Expr }.Concat((f.Components ?? []).SelectMany(Rules));
        bool Reads(string? source) => !string.IsNullOrWhiteSpace(source) && ExprRunner.Compile(source).Identifiers.Any(found.Contains);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var e in schema.Entries)
                if (!found.Contains(e.Field.Key) && (Rules(e.Field).Any(Reads) || e.ContainerConditions.Any(Reads)))
                    changed = found.Add(e.Field.Key);
        }
        return found;
    }

    /// <summary>
    /// What moving the form's records to its current version involves, for a bulk move: how many of the records the person
    /// can read have each older version (counted by the database), the fields of those versions the current one no longer
    /// has (mapping sources) and the fields the current version added to them (mapping targets, and values to give) — fields
    /// hidden for the person left out; each with its kind of value, whether the person may give it a value and whether a
    /// submitted record must have one.
    /// </summary>
    public async Task<JsonObject> UpgradePlan(UserContext who, FormRow form, CancellationToken ct = default)
    {
        who.Require();
        var (_, current, to) = await forms.Current(form, ct);
        var result = new JsonObject { ["current"] = to, ["versions"] = new JsonArray(), ["dropped"] = new JsonArray(), ["added"] = new JsonArray() };
        if (to is not { } now) return result;
        var args = new DynamicParameters();
        args.Add("formId", form.Id);
        args.Add("now", now);
        var pred = await security.Predicate(who, form, current, Perm.ViewItems, args, ct);
        var counts = (await db.Query<(int Version, long Count)>($"""
            select r.form_version, count(*) from forms.records r {RecordSecurity.Join}
            where r.form_id = @formId and r.deleted_at is null and r.form_version < @now and {pred}
            group by r.form_version order by r.form_version
            """, args, ct)).ToList();
        result["versions"] = new JsonArray(counts.Select(x => (JsonNode?)new JsonObject { ["version"] = x.Version, ["count"] = x.Count }).ToArray());
        if (counts.Count == 0) return result;
        var toAccess = await security.FieldAccess(who, current, ct);
        var dropped = new Dictionary<string, (FieldDef Field, List<int> Versions, bool Sensitive, bool MaskAll)>(StringComparer.Ordinal);
        var added = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var (version, _) in counts)
        {
            if (await forms.Version(form.Id, version, ct) is not { } older) continue;
            var fromAccess = await security.FieldAccess(who, older.Parsed, current, ct);
            foreach (var f in older.Parsed.Fields)
            {
                if (current.Field(f.Key) is not null || fromAccess.GetValueOrDefault(f.Key) == "hidden") continue;
                // the latest version's definition, with every version that has the field; sensitive or masked whole when any of
                // them is, as CheckMapping decides
                dropped[f.Key] = dropped.TryGetValue(f.Key, out var d)
                    ? (f, [.. d.Versions, version], d.Sensitive || SensitiveIn(f), d.MaskAll || MasksWhole(f))
                    : (f, [version], SensitiveIn(f), MasksWhole(f));
            }
            foreach (var f in current.Fields)
                if (older.Parsed.Field(f.Key) is null)
                {
                    if (!added.TryGetValue(f.Key, out var list)) added[f.Key] = list = [];
                    list.Add(version);
                }
        }
        JsonArray Versions(IEnumerable<int> v) => new(v.Select(x => (JsonNode?)x).ToArray());
        result["dropped"] = new JsonArray(dropped.Values.Select(d => (JsonNode?)new JsonObject
        {
            ["key"] = d.Field.Key, ["label"] = d.Field.Label, ["type"] = d.Field.Type, ["family"] = Family(d.Field.Type),
            ["sensitive"] = d.Sensitive, ["maskAll"] = d.MaskAll, ["versions"] = Versions(d.Versions),
        }).ToArray());
        result["added"] = new JsonArray(current.Fields
            .Where(f => added.ContainsKey(f.Key) && toAccess.GetValueOrDefault(f.Key) != "hidden" && f.Type != "hidden")
            .Select(f => (JsonNode?)new JsonObject
            {
                ["key"] = f.Key, ["label"] = f.Label, ["type"] = f.Type, ["family"] = Family(f.Type),
                ["sensitive"] = SensitiveIn(f), ["maskAll"] = MasksWhole(f),
                ["computed"] = FieldTypes.Computed.Contains(f.Type),
                ["editable"] = !FieldTypes.Computed.Contains(f.Type) && toAccess.GetValueOrDefault(f.Key) != "readonly",
                ["required"] = f.Required,
                ["default"] = f.Default is null || FieldTypes.Computed.Contains(f.Type) ? null : ValueNormalizer.Normalize(f, f.Default)?.DeepClone(),
                ["versions"] = Versions(added[f.Key]),
            }).ToArray());
        return result;
    }

    /// <summary>The record page's note on a record of an older version (null on the current one): the versions, whether the
    /// person may move it (<see cref="Upgrade"/>), and whether their edit saves it under the current version
    /// (<see cref="EditMove"/>, by the form's settings) — the page then edits it on the current version's form.</summary>
    internal async Task<JsonObject?> UpgradeInfo(UserContext who, FormRow form, RecordRow row, ParsedSchema from, bool canEdit, CancellationToken ct)
    {
        if (form.CurrentVersion is not { } to || row.FormVersion >= to) return null;
        var info = new JsonObject { ["from"] = row.FormVersion, ["to"] = to, ["canMove"] = false, ["onEdit"] = false };
        if (!canEdit || row.DeletedAt is not null || row.ProcessInstanceId is not null) return info;
        info["canMove"] = true;
        if (EditMove(form, row, null) is null || await forms.Version(form.Id, to, ct) is not { } current) return info;
        info["onEdit"] = Plan(row.Data, from, current.Parsed, [], await MoverOf(who, form, row, from, current.Parsed, ct)).Refusals.Count == 0;
        return info;
    }

    // ================================================================== reading across versions

    /// <summary>
    /// How data written under several versions of a form reads for a person — the rows of a record's history (its version,
    /// the current one and the versions it was moved from) or a record about to move: a key hidden for the person by any of
    /// them is left out (<paramref name="access"/>, merged: hidden wins), and a value (or a table's cell) sensitive in any of
    /// them is masked without ViewSensitive by the strongest mask of them (<see cref="RecordSecurity.StrongestMask"/>: a
    /// version that masks less never shows more of a value an older one masked whole).
    /// </summary>
    internal sealed class VersionsReader(IReadOnlyList<ParsedSchema> schemas, IReadOnlyDictionary<string, string> access)
    {
        public bool Hidden(string key) => access.GetValueOrDefault(key) == "hidden";

        public FieldDef? Field(string key) => schemas.Select(s => s.Field(key)).FirstOrDefault(f => f is not null);

        public JsonObject ForReader(JsonObject data, bool canSensitive, List<string> masked)
        {
            var o = (JsonObject)data.DeepClone();
            foreach (var (k, v) in access) if (v == "hidden") o.Remove(k);
            if (canSensitive) return o;
            foreach (var key in o.Select(x => x.Key).ToList())
            {
                var defs = schemas.Select(s => s.Field(key)).OfType<FieldDef>().ToList();
                if (RecordSecurity.StrongestMask(defs) is { } sensitive && !FormValidator.Empty(o[key]))
                {
                    o[key] = RecordSecurity.Mask(sensitive, o[key]);
                    masked.Add(key);
                    continue;
                }
                if (o[key] is not JsonArray rows) continue;
                var cells = new Dictionary<string, FieldDef>(StringComparer.Ordinal);
                foreach (var grid in defs.Where(f => f.Type == "grid"))
                    foreach (var c in grid.Components ?? [])
                        if (RecordSecurity.StrongestMask([cells.GetValueOrDefault(c.Key), c]) is { } strongest) cells[c.Key] = strongest;
                if (cells.Count == 0) continue;
                var any = false;
                foreach (var row in rows.OfType<JsonObject>())
                    foreach (var (cell, c) in cells)
                        if (!FormValidator.Empty(row[cell])) { row[cell] = RecordSecurity.Mask(c, row[cell]); any = true; }
                if (any) masked.Add(key);
            }
            return o;
        }
    }

    /// <summary>The rules a record's history is read by: its version's and the current one's (<paramref name="fieldAccess"/>),
    /// and those of every version it was moved from or to (the <see cref="VersionKey"/> changes of <paramref name="items"/>),
    /// so a value of a field an older version marked sensitive or hid from the person stays so in the rows written then.</summary>
    private async Task<VersionsReader> HistoryReader(UserContext who, FormRow form, RecordRow row, ParsedSchema schema, ParsedSchema current,
        Dictionary<string, string> fieldAccess, IEnumerable<JsonObject> items, CancellationToken ct)
    {
        var versions = new SortedSet<int>();
        foreach (var h in items)
            if (h["changes"] is JsonObject changes && changes[VersionKey] is JsonObject moved)
                foreach (var side in new[] { "from", "to" })
                    if (J.Int(moved, side) is { } v && v != row.FormVersion && v != form.CurrentVersion) versions.Add(v);
        var schemas = new List<ParsedSchema> { schema, current };
        if (versions.Count == 0) return new VersionsReader(schemas, fieldAccess);
        var access = new Dictionary<string, string>(fieldAccess, StringComparer.Ordinal);
        foreach (var v in versions.Reverse())
        {
            if (await forms.Version(form.Id, v, ct) is not { } older) continue;
            schemas.Add(older.Parsed);
            foreach (var (k, a) in await security.FieldAccess(who, older.Parsed, ct))
                if (a == "hidden" || !access.ContainsKey(k)) access[k] = a;
        }
        return new VersionsReader(schemas, access);
    }
}
