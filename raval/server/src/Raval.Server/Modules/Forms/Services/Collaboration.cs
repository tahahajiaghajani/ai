using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using Raval.Modules.Identity;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Forms.Services;

public sealed record LinkInput(string? Kind, Guid TargetId);

/// <summary>An @username in a text: <see cref="Start"/> is the index of «@», <see cref="End"/> is exclusive.</summary>
public sealed record MentionToken(string Username, int Start, int End);

/// <summary>An @«name» in a text (a group or an org unit): <see cref="Start"/> is the index of «@», <see cref="End"/> is
/// exclusive, <see cref="Name"/> is what stands between « and », trimmed.</summary>
public sealed record GroupMentionToken(string Name, int Start, int End);

public sealed record DigestResult(int Records, int Notifications, bool More);

/// <summary>
/// Collaboration on records (docs/spec/WORK.md §D): watchers, @mentions in comments, links between records of any
/// forms, and the debounced notifications watchers get. Security trimming everywhere: a person is notified, suggested
/// or shown only what they may read —
/// <list type="bullet">
/// <item><b>Watchers</b>: explicit choices (forms.record_watchers) plus the creator, the owner, people who commented on
/// the record page and the people in «مسئول» user fields; whoever unwatched stays out. Every history row and comment
/// lands in forms.watch_events (triggers, so every writer counts: the API, the process engine, imports, automation);
/// <see cref="SendDue"/> sends one notification per record and watcher once the record has been quiet for
/// <see cref="Debounce"/> (at the latest <see cref="MaxWait"/> after its first unsent event), only to watchers who can
/// still read the record, with values masked and hidden fields left out as on their record page; who changed what, and
/// values overwritten since, only to those who may read the record's history.</item>
/// <item><b>Mentions</b>: every @username of a comment must be a person who can read the comment (the record; for an
/// internal comment, through its permissions), or the comment is refused with a message naming only what was typed;
/// an @«name» names a group or an org unit, whose members who can read the comment are notified. The suggestions list
/// only such people, and only to people who may comment on this record.</item>
/// <item><b>Internal comments</b> (<see cref="RecordSecurity.InternalPredicate"/>): told — in the digest, by a mention,
/// as the reason someone watches — only to people who read the record through its permissions.</item>
/// <item><b>Links</b>: relates / blocks / duplicates / parent-child, created with edit permission on the record and
/// read permission on the other one, never by the person an open step of the case of either record is about; the other
/// end is described only to people who can read it.</item>
/// </list>
/// </summary>
public sealed partial class Collaboration(Db db, FormStore forms, RecordSecurity security, RecordStore records, AccessService access, AuditService audit,
    PrincipalDirectory directory, ILogger<Collaboration> log)
{
    /// <summary>A record's watchers hear of it once it has been quiet this long (three quick edits, one notification).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromMinutes(2);

    /// <summary>…and at the latest this long after its first unsent event, however busy it stays.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    public const int MaxMentions = 20;
    /// <summary>Groups and units one comment may name; one of more active people than <see cref="MaxGroupMembers"/> is
    /// refused (a smaller one can be named instead).</summary>
    public const int MaxGroupMentions = 5, MaxGroupMembers = 500;
    /// <summary>People suggested after «@»; matching people are read this many at a time, and at most
    /// <see cref="SuggestionChecks"/> of them are checked for read access.</summary>
    private const int MaxSuggestions = 8, SuggestionScan = 40, SuggestionChecks = 400;
    /// <summary>Watchers a record's page lists — the first by name of those who can read it — and the checks of who can
    /// read it the list makes at most (watchers who cannot are passed over, not counted). Notifications have no limit.</summary>
    private const int MaxListed = 100, MaxChecked = 500;

    // ================================================================== readers

    /// <summary>A person as a UserContext for permission checks outside their own request (watchers, mentions). Decisions
    /// load the person's principals by id, so a disabled account reads nothing.</summary>
    private static UserContext Reader(Guid userId, string name) =>
        UserContext.For(new SessionUser(userId, "", name, null, false, true, false, "collab"));

    /// <summary>Whether the person can open the record's page: the form's structure and the record (ViewItems; DeleteItems
    /// once it is in the recycle bin) — the same predicate as every list (inside <paramref name="tx"/>, on the record as
    /// that transaction left it); with <paramref name="internalComments"/> also its internal comments (reading it through
    /// its permissions).</summary>
    private async Task<bool> CanRead(UserContext who, FormRow form, ParsedSchema current, Guid recordId, bool deleted, CancellationToken ct,
        NpgsqlTransaction? tx = null, bool internalComments = false) =>
        (await forms.Perms(who, form, ct)).Has(Perm.BrowseStructure)
        && await security.Can(who, form, current, recordId, deleted ? Perm.DeleteItems : Perm.ViewItems, tx, ct)
        && (!internalComments || await security.CanReadInternal(who, form, current, recordId, tx, ct));

    /// <summary>
    /// Who might read a record, in SQL over iam.users <c>u</c>: the principals an allow assignment of its ACL names with
    /// the permission (users; members of groups and of the groups nested in them; people of units, with their sub-units
    /// when the assignment says so; holders of business roles), its owner and system administrators. A superset of its
    /// readers — the assignments' conditions, validity, row filters and denies are left to the check of each person — so
    /// that check runs only for people who might pass it, and nobody who cannot is counted against a limit.
    /// </summary>
    private sealed record ReaderScope(Guid[] Users, Guid[] Groups, Guid[] Units, Guid[] Subtrees, Guid[] Roles)
    {
        public const string Sql = """
            (u.is_system_admin or u.id = any(@scopeUsers) or u.org_unit_id = any(@scopeUnits)
             or exists (select 1 from iam.org_units ou where ou.id = u.org_unit_id and ou.path && @scopeSubtrees)
             or exists (select 1 from iam.group_members gm where gm.user_id = u.id and gm.group_id = any(@scopeGroups))
             or exists (select 1 from iam.user_roles ur where ur.user_id = u.id and ur.role_id = any(@scopeRoles)))
            """;

        public void AddTo(DynamicParameters args)
        {
            args.Add("scopeUsers", Users);
            args.Add("scopeGroups", Groups);
            args.Add("scopeUnits", Units);
            args.Add("scopeSubtrees", Subtrees);
            args.Add("scopeRoles", Roles);
        }
    }

    /// <summary>The <see cref="ReaderScope"/> of a record for <paramref name="perm"/> (ViewItems, DeleteItems in the recycle
    /// bin); null when its ACL cannot be narrowed that way (an assignment to everyone, or to a dynamic group, whose members
    /// are computed).</summary>
    private async Task<ReaderScope?> ScopeOf(NpgsqlTransaction? tx, FormRow form, RecordRow row, Perm perm, CancellationToken ct)
    {
        // the ACL that decides (RecordSecurity.Predicate): the record's own with unique permissions, otherwise the form's
        var own = row.SecurableId is { } sid ? await access.Securable(sid, ct) : null;
        var acl = own is { Inherits: false } ? own.AclId : (await access.Securable(form.SecurableId, ct))?.AclId;
        if (acl is null) return null;
        List<Guid> users = [], groups = [], units = [], subtrees = [], roles = [];
        if (row.OwnerId is { } owner) users.Add(owner);
        foreach (var a in await access.Acl(acl.Value, ct))
        {
            if (a.Effect != "allow" || !((Perm)a.Permissions).Has(perm)) continue;
            if (a.PrincipalType == "everyone") return null;
            if (a.PrincipalId is not { } id) continue;
            switch (a.PrincipalType)
            {
                case "user": users.Add(id); break;
                case "group": groups.Add(id); break;
                case "org_unit": (a.IncludeDescendants ? subtrees : units).Add(id); break;
                case "role": roles.Add(id); break;
            }
        }
        if (groups.Count > 0)
        {
            const string nested = """
                with recursive g(id) as (select unnest(@groups::uuid[]) union select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
                select g.id, coalesce(x.kind = 'dynamic', false) as dynamic from g left join iam.groups x on x.id = g.id
                """;
            var args = new { groups = groups.ToArray() };
            var all = (tx is not null
                ? await tx.Connection!.QueryAsync<(Guid Id, bool Dynamic)>(tx.Cmd(nested, args, ct))
                : await db.Query<(Guid Id, bool Dynamic)>(nested, args, ct)).ToList();
            if (all.Any(g => g.Dynamic)) return null;
            groups = all.Select(g => g.Id).ToList();
        }
        return new ReaderScope([.. users], [.. groups], [.. units], [.. subtrees], [.. roles]);
    }

    /// <summary>Of <paramref name="people"/>, those who might read the record (<see cref="ReaderScope"/>); null: anyone might.</summary>
    private async Task<HashSet<Guid>?> PossibleReaders(NpgsqlTransaction? tx, FormRow form, RecordRow row, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        if (await ScopeOf(tx, form, row, row.DeletedAt is null ? Perm.ViewItems : Perm.DeleteItems, ct) is not { } scope) return null;
        if (people.Count == 0) return [];
        var args = new DynamicParameters(new { ids = people.ToArray() });
        scope.AddTo(args);
        var sql = $"select u.id from iam.users u where u.id = any(@ids) and {ReaderScope.Sql}";
        return (tx is not null ? await tx.Connection!.QueryAsync<Guid>(tx.Cmd(sql, args, ct)) : await db.Query<Guid>(sql, args, ct)).ToHashSet();
    }

    private static ApiException Invalid(string key, string message) =>
        ApiException.Validation(new Dictionary<string, string[]> { [key] = [message] });

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>How the record is named in notifications: its title (built without sensitive or hidden values) or number.</summary>
    private static string Name(RecordRow row, FormRow form) =>
        !string.IsNullOrWhiteSpace(row.Title) ? row.Title! : row.Number is { Length: > 0 } n ? "\u2066" + n + "\u2069" : form.Title;

    private static string Clip(string s, int max)
    {
        s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= max ? s : s[..max].TrimEnd() + "…";
    }

    // ================================================================== watchers

    public const string Manual = "manual", Commenter = "commenter", Responsible = "responsible", Creator = "creator", Owner = "owner",
        Former = "former";

    public sealed record Watcher(Guid Id, string Name, List<(string Reason, string? Field)> Reasons);

    private sealed class WatchRow
    {
        public Guid UserId { get; set; }
        public bool Watching { get; set; }
        public string Reason { get; set; } = "";
        public string? FieldKey { get; set; }
    }

    /// <summary>«مسئول» user fields of the record's version or of the current one (the record's definition first).</summary>
    public static List<FieldDef> ResponsibleFields(ParsedSchema schema, ParsedSchema current)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<FieldDef>();
        foreach (var f in schema.Fields.Concat(current.Fields))
            if (f.Responsible && f.Type is "user" or "users" && seen.Add(f.Key)) list.Add(schema.Field(f.Key) ?? f);
        return list;
    }

    /// <summary>People in a user / users value.</summary>
    public static IEnumerable<Guid> UserIds(JsonNode? v) => v switch
    {
        JsonObject o when Guid.TryParse(J.Str(o, "id"), out var id) => [id],
        JsonArray a => a.OfType<JsonObject>().Select(x => Guid.TryParse(J.Str(x, "id"), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty),
        _ => [],
    };

    /// <summary>
    /// Who watches the record and why: explicit choices, the creator, the owner and the people now in «مسئول» fields
    /// (people once put into one and since taken out watch on as former assignees), minus whoever unwatched; active
    /// people only, all of them, by name — whether they may still read the record is for the caller to check.
    /// </summary>
    private async Task<List<Watcher>> EffectiveWatchers(NpgsqlTransaction? tx, RecordRow row, ParsedSchema schema, ParsedSchema current, CancellationToken ct)
    {
        const string sql = "select user_id, watching, reason, field_key from forms.record_watchers where record_id = @id";
        var explicitRows = (tx is not null
            ? await tx.Connection!.QueryAsync<WatchRow>(tx.Cmd(sql, new { id = row.Id }, ct))
            : await db.Query<WatchRow>(sql, new { id = row.Id }, ct)).ToList();
        var reasons = new Dictionary<Guid, List<(string, string?)>>();
        void Add(Guid user, string reason, string? field)
        {
            if (!reasons.TryGetValue(user, out var list)) reasons[user] = list = [];
            if (!list.Contains((reason, field))) list.Add((reason, field));
        }
        var inFields = ResponsibleFields(schema, current).ToDictionary(f => f.Key, f => UserIds(row.Data[f.Key]).ToHashSet(), StringComparer.Ordinal);
        foreach (var w in explicitRows.Where(w => w.Watching))
        {
            if (w.Reason != "assignee") Add(w.UserId, w.Reason is Commenter ? Commenter : Manual, null);
            // «مسئول» while they are in the field (below), a former assignee once taken out of it
            else if (w.FieldKey is null || !inFields.TryGetValue(w.FieldKey, out var now) || !now.Contains(w.UserId)) Add(w.UserId, Former, w.FieldKey);
        }
        if (row.CreatedBy is { } creator) Add(creator, Creator, null);
        if (row.OwnerId is { } owner) Add(owner, Owner, null);
        foreach (var (key, users) in inFields)
            foreach (var u in users) Add(u, Responsible, key);
        foreach (var w in explicitRows.Where(w => !w.Watching)) reasons.Remove(w.UserId);
        if (reasons.Count == 0) return [];
        const string people = """
            select id, display_name from iam.users where id = any(@ids) and status = 'active' and deleted_at is null
            order by display_name, id
            """;
        var args = new { ids = reasons.Keys.ToArray() };
        var active = tx is not null
            ? await tx.Connection!.QueryAsync<(Guid Id, string Name)>(tx.Cmd(people, args, ct))
            : await db.Query<(Guid Id, string Name)>(people, args, ct);
        return active.Select(p => new Watcher(p.Id, p.Name, reasons[p.Id])).ToList();
    }

    /// <summary>Whether a field's value is something this person sees on the record page (not hidden for them; not masked).</summary>
    private static Func<string, bool> FieldVisible(ParsedSchema schema, ParsedSchema current, bool canSensitive, IReadOnlyDictionary<string, string> access) =>
        key => access.GetValueOrDefault(key) != "hidden"
               && (canSensitive || (schema.Field(key)?.Sensitive != true && current.Field(key)?.Sensitive != true));

    /// <summary>
    /// What a person may know of why others watch a record: who is in a «مسئول» field whose value they see, who was in
    /// one before (the record's history: ViewVersions, or owning the record), and who chose to watch (colleagues at all:
    /// ViewDirectory). Having commented is said of people whose comment the person can read: to people who may not read
    /// the internal comments (<see cref="PublicCommenters"/>), only of those who wrote a public one. <see cref="Shown"/>
    /// gives a watcher's reasons as far as the person may know them.
    /// </summary>
    private sealed record Knowledge(Guid? Me, Func<string, bool> Visible, bool History, bool Directory, IReadOnlySet<Guid>? PublicCommenters)
    {
        public List<string> Shown(Watcher w) => w.Reasons.Select(r => r.Reason switch
        {
            Responsible => r.Field is null || Visible(r.Field) ? Responsible : null,
            // having been in a «مسئول» field is a past value of it: said to those who may read the history (and see the
            // field); to anyone else it is a choice to watch like any other
            Former => History && r.Field is not null && Visible(r.Field) ? Former : Directory || w.Id == Me ? Manual : null,
            // one's own choice to watch is no secret to oneself
            Manual => Directory || w.Id == Me ? Manual : null,
            // an internal comment is no reason the person may be told: they do not know of it
            Commenter => PublicCommenters is null || PublicCommenters.Contains(w.Id) || w.Id == Me ? Commenter : Directory ? Manual : null,
            _ => r.Reason,
        }).OfType<string>().Distinct().ToList();
    }

    private async Task<Knowledge> KnowledgeOf(UserContext who, FormRow form, RecordRow row, ParsedSchema schema, ParsedSchema current, CancellationToken ct)
    {
        var me = who.User?.Id;
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        var visible = FieldVisible(schema, current, who.IsSystem || perms.Has(Perm.ViewSensitive), await security.FieldAccess(who, schema, current, ct));
        IReadOnlySet<Guid>? commenters = await security.CanReadInternal(who, form, current, row.Id, ct: ct) ? null
            : (await db.Query<Guid>("select distinct author_id from forms.record_comments where record_id = @id and deleted_at is null and visibility = 'public'",
                new { id = row.Id }, ct)).ToHashSet();
        return new Knowledge(me, visible, who.IsSystem || perms.Has(Perm.ViewVersions) || (me is not null && row.OwnerId == me),
            (await access.Global(who, ct)).Has(Perm.ViewDirectory), commenters);
    }

    /// <summary>
    /// The watchers of a record, for its page: the person's own state, and every watcher who can still read the record,
    /// with the reasons the person may know (<see cref="Knowledge"/>) — being in a «مسئول» field whose value is hidden or
    /// masked for them is not shown (nor a watcher whose only reason that is), so the list never reveals such a value,
    /// nor having been in one to those who may not read the history; people who only chose to watch are named to those
    /// who may browse colleagues (ViewDirectory), everyone else in the list is on the page anyway (writer, owner,
    /// commenters, people in visible fields). The list holds the first <see cref="MaxListed"/> such watchers by name
    /// (<c>more</c>: there may be others); whether the person watches is told whatever the list holds.
    /// </summary>
    public async Task<JsonObject> Watchers(UserContext who, FormRow form, Guid recordId, CancellationToken ct)
    {
        var me = who.Require().Id;
        var (row, schema, _) = await records.Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var knowledge = await KnowledgeOf(who, form, row, schema, current, ct);
        var watchers = await EffectiveWatchers(null, row, schema, current, ct);
        // their own state, whatever the list holds
        List<string>? mine = watchers.FirstOrDefault(w => w.Id == me) is { } self ? knowledge.Shown(self) : null;
        var (listed, more) = await Known(null, knowledge, form, current, row, watchers, MaxListed, MaxChecked, ct);
        var list = new JsonArray(listed.Select(x => (JsonNode?)new JsonObject
        {
            ["userId"] = x.Watcher.Id,
            ["name"] = x.Watcher.Name,
            ["reasons"] = new JsonArray(x.Reasons.Select(r => (JsonNode?)r).ToArray()),
            ["me"] = x.Watcher.Id == me,
        }).ToArray());
        return new JsonObject
        {
            ["watching"] = mine is not null,
            ["reasons"] = new JsonArray((mine ?? []).Select(r => (JsonNode?)r).ToArray()),
            ["canWatch"] = row.DeletedAt is null,
            ["count"] = list.Count,
            ["more"] = more,
            ["watchers"] = list,
        };
    }

    /// <summary>
    /// The watchers a person may be told of, in name order: those who can read the record (the person themselves always
    /// can), each with the reasons the person may know — none known, not told. Stops after <paramref name="max"/> of them
    /// or <paramref name="checks"/> checks of who can read it (then More: there may be others); people the record's ACL
    /// cannot give the permission at all (<see cref="PossibleReaders"/>) are passed over unchecked.
    /// </summary>
    private async Task<(List<(Watcher Watcher, List<string> Reasons)> List, bool More)> Known(NpgsqlTransaction? tx, Knowledge knowledge, FormRow form,
        ParsedSchema current, RecordRow row, List<Watcher> watchers, int max, int checks, CancellationToken ct)
    {
        var list = new List<(Watcher, List<string>)>();
        var possible = await PossibleReaders(tx, form, row, watchers.Select(w => w.Id).ToList(), ct);
        foreach (var w in watchers)
        {
            var reasons = knowledge.Shown(w);
            if (reasons.Count == 0) continue;
            if (w.Id != knowledge.Me)
            {
                if (possible is not null && !possible.Contains(w.Id)) continue;
                if (checks-- <= 0) return (list, true);
                if (!await CanRead(Reader(w.Id, w.Name), form, current, row.Id, row.DeletedAt is not null, ct, tx)) continue;
            }
            if (list.Count >= max) return (list, true);
            list.Add((w, reasons));
        }
        return (list, false);
    }

    /// <summary>
    /// The record's watchers as automation's notify action reaches them («دنبال‌کنندگان رکورد», WORK.md §C): every
    /// watcher who can read the record, as far as <paramref name="who"/> — the rule's identity — may know them (the list
    /// of the record page, without its limit), so a rule never notifies, nor names in its dry run, a watcher its identity
    /// could not see listed. Inside <paramref name="tx"/>: the record as the run has left it so far.
    /// </summary>
    public async Task<List<(Guid Id, string Name)>> ReadableWatchers(NpgsqlTransaction tx, UserContext who, FormRow form, Guid recordId, CancellationToken ct)
    {
        var row = await tx.Connection!.QueryFirstOrDefaultAsync<RecordRow>(tx.Cmd($"select {RecordStore.Cols} from forms.records r where r.id = @recordId and r.form_id = @formId",
            new { recordId, formId = form.Id }, ct));
        if (row is null) return [];
        var current = (await forms.Current(form, ct)).Parsed;
        var schema = (await forms.Version(form.Id, row.FormVersion, ct, tx))?.Parsed ?? current;
        var knowledge = await KnowledgeOf(who, form, row, schema, current, ct);
        var (list, _) = await Known(tx, knowledge, form, current, row, await EffectiveWatchers(tx, row, schema, current, ct), int.MaxValue, int.MaxValue, ct);
        return list.Select(x => (x.Watcher.Id, x.Watcher.Name)).ToList();
    }

    /// <summary>Watch (<paramref name="on"/>) or unwatch a record the person can read. Unwatching also stops automatic watching.</summary>
    public async Task Watch(UserContext who, FormRow form, Guid recordId, bool on, CancellationToken ct)
    {
        var me = who.Require().Id;
        await records.Readable(who, form, recordId, ct: ct);
        await db.Exec("""
            insert into forms.record_watchers (record_id, user_id, watching, reason) values (@recordId, @me, @on, @reason)
            on conflict (record_id, user_id) do update set watching = excluded.watching, reason = excluded.reason, field_key = null, updated_at = now()
            """, new { recordId, me, on, reason = on ? Manual : "unwatched" }, ct);
    }

    // ================================================================== mentions

    private static bool AsciiLetterOrDigit(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
    private static bool UsernameChar(char c) => AsciiLetterOrDigit(c) || c is '.' or '_' or '@' or '-';

    /// <summary>
    /// The @usernames of a text (same rules as web/src/modules/forms/collab/mentions.ts, cases in
    /// tests/Raval.Tests/Forms/mention-cases.json): «@» at the start or after a character that cannot be part of a
    /// username (so «ali@bank.ir» is no mention), then a username (Latin letters, digits, «. _ @ -», starting with a
    /// letter or digit); a trailing «.», «-» or «@» is punctuation, not part of it; 2 to 64 characters. The text of an
    /// @«name» (<see cref="ParseGroupMentions"/>) names no person.
    /// </summary>
    public static List<MentionToken> ParseMentions(string? text)
    {
        var list = new List<MentionToken>();
        if (string.IsNullOrEmpty(text)) return list;
        for (var i = 0; i < text.Length; i++)
        {
            if (GroupAt(text, i) is { } group) { i = group.End - 1; continue; }
            if (text[i] != '@' || (i > 0 && UsernameChar(text[i - 1]))) continue;
            var j = i + 1;
            if (j >= text.Length || !AsciiLetterOrDigit(text[j])) continue;
            while (j < text.Length && UsernameChar(text[j])) j++;
            var end = j;
            while (end > i + 1 && text[end - 1] is '.' or '-' or '@') end--;
            var name = text[(i + 1)..end];
            if (name.Length is >= 2 and <= 64) list.Add(new MentionToken(name, i, end));
            i = j - 1;
        }
        return list;
    }

    public const int MaxGroupNameLength = 100;

    /// <summary>The @«name» starting at <paramref name="i"/>, if one does: «@» at the start or after a character that cannot
    /// be part of a username, then «, a name of 1 to 100 characters (trimmed) without « » or a line break, then ».</summary>
    private static GroupMentionToken? GroupAt(string text, int i)
    {
        if (text[i] != '@' || (i > 0 && UsernameChar(text[i - 1])) || i + 1 >= text.Length || text[i + 1] != '«') return null;
        var j = i + 2;
        while (j < text.Length && text[j] is not ('»' or '«' or '\n' or '\r')) j++;
        if (j >= text.Length || text[j] != '»') return null;
        var name = text[(i + 2)..j].Trim();
        return name.Length is >= 1 and <= MaxGroupNameLength ? new GroupMentionToken(name, i, j + 1) : null;
    }

    /// <summary>The @«name»s of a text — groups and org units, as the comment box inserts them (same rules as
    /// web/src/modules/forms/collab/mentions.ts, cases in tests/Raval.Tests/Forms/mention-cases.json → groupCases).</summary>
    public static List<GroupMentionToken> ParseGroupMentions(string? text)
    {
        var list = new List<GroupMentionToken>();
        if (string.IsNullOrEmpty(text)) return list;
        for (var i = 0; i < text.Length; i++)
            if (GroupAt(text, i) is { } t)
            {
                list.Add(t);
                i = t.End - 1;
            }
        return list;
    }

    /// <summary>A comment's text for notifications and e-mails, which are plain text: the marks of the markdown the record
    /// page renders (web collab/markdown.ts, same rules: a mark of bold or italics neither follows nor precedes a letter or
    /// digit, so «snake_case» and «۲*۳*۴» stay as written) — bold, italics, code, fences — taken away, a link as
    /// «text (address)»; lists stay as typed.</summary>
    public static string Plain(string text)
    {
        text = Regex.Replace(text, @"^[ \t]*```[^\n]*\n?", "", RegexOptions.Multiline);
        text = Regex.Replace(text, @"\[([^\]\n]+)\]\(((?i:https?)://[^\s)]+)\)", "$1 ($2)");
        text = Regex.Replace(text, @"`([^`\n]+)`", "$1");
        text = Regex.Replace(text, @"(?<![\p{L}\p{N}*_])(\*\*|__)(?=\S)(.+?)(?<=\S)\1(?![\p{L}\p{N}*_])", "$2");
        text = Regex.Replace(text, @"(?<![\p{L}\p{N}*_])([*_])(?=[^\s*_])([^*_\n]*?[^\s*_])\1(?![\p{L}\p{N}*_])", "$2");
        return text;
    }

    private sealed class Candidate
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string Name { get; set; } = "";
        public int Rank { get; set; }
    }

    /// <summary>
    /// People to suggest after «@» in the comment box: active people (by name or username) who can read the record —
    /// those the record page already shows in the conversation (its writer, its owner, people who commented) first.
    /// Only for people who may comment on this record (so it says nothing about records the person cannot read) and
    /// who may search colleagues at all (ViewDirectory, as every people picker). Matching people are read page after
    /// page — those the record's ACL cannot give read access at all left out in SQL (<see cref="ReaderScope"/>) — and
    /// checked one by one until <see cref="MaxSuggestions"/> readers are found or <see cref="SuggestionChecks"/> people
    /// were checked, so readers are found however many people with matching names come before them. For an internal
    /// comment (<paramref name="internalComment"/>, written by people who may) only people who may read it are suggested,
    /// and a comment counts for the order only when the person asking may read it.
    /// </summary>
    public async Task<List<JsonObject>> MentionSuggestions(UserContext who, FormRow form, Guid recordId, string? q, bool internalComment, CancellationToken ct)
    {
        var me = who.Require().Id;
        var (row, _, _) = await records.Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        if (!await security.CanComment(who, form, current, row, ct: ct)) throw ApiException.Forbidden("اجازهٔ نوشتن نظر را ندارید.");
        if (!(await access.Global(who, ct)).Has(Perm.ViewDirectory)) throw ApiException.Forbidden("جستجوی همکاران برای شما باز نیست؛ نام کاربری را کامل بنویسید.");
        var staff = await security.CanReadInternal(who, form, current, recordId, ct: ct);
        if (internalComment && !staff) throw ApiException.Forbidden("نظر داخلی را کسانی می‌نویسند که این رکورد را با دسترسی خود می‌بینند.");
        var text = (q ?? "").Trim().TrimStart('@');
        var term = text.Length == 0 ? null : "%" + PersianText.Normalize(text) + "%";
        var scope = await ScopeOf(null, form, row, Perm.ViewItems, ct);
        var result = new List<JsonObject>();
        Candidate? last = null;
        for (var checks = 0; result.Count < MaxSuggestions && checks < SuggestionChecks;)
        {
            // the next page after the last person read (rank: the conversation first; then name, username, id)
            var args = new DynamicParameters(new
            {
                me, term, n = SuggestionScan, creator = row.CreatedBy, owner = row.OwnerId, recordId, staff,
                first = last is null, rank = last?.Rank ?? 0, name = last?.Name ?? "", username = last?.Username ?? "", id = last?.Id ?? Guid.Empty,
            });
            scope?.AddTo(args);
            var page = (await db.Query<Candidate>($"""
                select x.id, x.username, x.name, x.rank from (
                  select u.id, u.username::text as username, u.display_name as name,
                         case when u.id = @creator or u.id = @owner
                                or exists (select 1 from forms.record_comments c where c.record_id = @recordId and c.author_id = u.id and c.deleted_at is null
                                             and (@staff or c.visibility = 'public'))
                              then 0 else 1 end as rank
                  from iam.users u
                  where u.status = 'active' and u.deleted_at is null and u.id <> @me
                    and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text) like @term)
                    {(scope is null ? "" : "and " + ReaderScope.Sql)}
                ) x
                where @first or (x.rank, x.name, x.username, x.id) > (@rank, @name, @username, @id)
                order by x.rank, x.name, x.username, x.id
                limit @n
                """, args, ct)).ToList();
            foreach (var c in page)
            {
                if (result.Count >= MaxSuggestions || checks++ >= SuggestionChecks) break;
                if (await CanRead(Reader(c.Id, c.Name), form, current, recordId, false, ct, internalComments: internalComment))
                    result.Add(new JsonObject { ["id"] = c.Id, ["username"] = c.Username, ["name"] = c.Name });
            }
            if (page.Count < SuggestionScan) break;
            last = page[^1];
        }
        return result;
    }

    /// <summary>
    /// Groups and org units to suggest after «@» in the comment box (inserted as @«name»): those whose name — a unit's
    /// code too — holds the text, for people who may comment on the record and browse colleagues (ViewDirectory), as for
    /// people. Which of their members may read the comment is decided when it is sent: only they are notified.
    /// </summary>
    public async Task<List<JsonObject>> GroupSuggestions(UserContext who, FormRow form, Guid recordId, string? q, CancellationToken ct)
    {
        who.Require();
        var (row, _, _) = await records.Readable(who, form, recordId, ct: ct);
        if (!await security.CanComment(who, form, (await forms.Current(form, ct)).Parsed, row, ct: ct)) throw ApiException.Forbidden("اجازهٔ نوشتن نظر را ندارید.");
        if (!(await access.Global(who, ct)).Has(Perm.ViewDirectory)) throw ApiException.Forbidden("جستجوی گروه‌ها و واحدها برای شما باز نیست.");
        var text = (q ?? "").Trim().TrimStart('@').Trim('«', '»', ' ');
        var term = text.Length == 0 ? null : "%" + PersianText.Normalize(text) + "%";
        // detail: the unit a unit belongs to (two units may share a name); units of one name come in the order of what
        // tells them apart, not of their ids (two made within a millisecond have ids in no particular order)
        return await db.Rows("""
            select x.type, x.id, x.name, x.detail from (
              select 'group' as type, g.id, g.name, null::text as detail from iam.groups g
              where g.deleted_at is null and (@term::text is null or core.fa_normalize(g.name) like @term)
              union all
              select 'org_unit', ou.id, ou.name, p.name from iam.org_units ou left join iam.org_units p on p.id = ou.parent_id
              where ou.deleted_at is null and (@term::text is null or core.fa_normalize(ou.name || ' ' || coalesce(ou.code, '')) like @term)
            ) x
            order by x.name, x.type, x.detail, x.id
            limit @n
            """, new { term, n = MaxSuggestions }, ct);
    }

    private sealed record NamedGroup(string Type, Guid Id, string Label);

    /// <summary>The group or org unit an @«name» stands for: the one of that name the person picked from the suggestions,
    /// else the one the comment being edited named so already (<paramref name="named"/>, under the name it was written
    /// with — whatever the group or unit is called now, even if it is gone: what a comment named stays named), else the
    /// only group or unit of that name (a unit also by its code); refused when there is none, or several and none was
    /// picked.</summary>
    private static async Task<NamedGroup> ResolveGroup(NpgsqlTransaction tx, string label, IReadOnlyList<MentionPick> picks,
        IReadOnlyList<NamedGroup> named, CancellationToken ct)
    {
        var key = PersianText.Normalize(label);
        var kept = named.Where(n => PersianText.Normalize(n.Label) == key).Select(n => (n.Type, n.Id)).Distinct().ToList();
        var found = (await tx.Connection!.QueryAsync<(string Type, Guid Id)>(tx.Cmd("""
            select 'group', g.id from iam.groups g where g.deleted_at is null and core.fa_normalize(g.name) = core.fa_normalize(@label)
            union all
            select 'org_unit', ou.id from iam.org_units ou
            where ou.deleted_at is null and (core.fa_normalize(ou.name) = core.fa_normalize(@label) or lower(ou.code) = lower(@label))
            """, new { label }, ct))).ToList();
        var picked = kept.Union(found).Where(f => picks.Any(p => p.Type == f.Type && p.Id == f.Id)).ToList();
        var (type, id) = picked.Count == 1 ? picked[0] : kept.Count == 1 ? kept[0] : found.Count == 1 ? found[0] : default;
        if (type is null)
            throw Invalid("body", found.Count == 0
                ? $"گروه یا واحدی با نام «{label}» پیدا نشد."
                : $"چند گروه یا واحد «{label}» نام دارند؛ آن را از فهرست پیشنهادها برگزینید.");
        return new NamedGroup(type, id, label);
    }

    /// <summary>
    /// Collaboration's part of writing a comment or changing its text, inside its transaction (<see cref="RecordStore.AddComment"/>,
    /// <see cref="RecordStore.EditComment"/>):
    /// <list type="bullet">
    /// <item>every @username must be an active person who can read the comment — the record, and an internal comment
    /// through its permissions — else the comment is refused with a message that names only what was typed (the same for
    /// a missing account and one without access); in an edit, someone the comment named already stays named even if their
    /// account was disabled since;</item>
    /// <item>every @«name» must be a group or an org unit (<see cref="ResolveGroup"/>; a unit with its sub-units) of at most
    /// <see cref="MaxGroupMembers"/> active people, named by someone who may browse colleagues (ViewDirectory); its members
    /// who can read the comment are notified, and a group none of whose members can is refused;</item>
    /// <item>the people named and those members get a notification that opens the comment, and the writer watches the
    /// record from now on unless they unwatched it.</item>
    /// </list>
    /// After an edit only what the text names for the first time is checked and notified: nobody hears of one comment twice.
    /// What it named before stands as it was named — a group or unit by the name written then (renamed or removed since,
    /// <see cref="ResolveGroup"/>), a person whose account was disabled — so a renamed group never locks a comment's text.
    /// </summary>
    public async Task Commented(NpgsqlTransaction tx, UserContext who, FormRow form, CommentWrite w, Notifier notifier, CancellationToken ct)
    {
        var me = who.Require().Id;
        var c = tx.Connection!;
        var row = w.Row;
        var commentId = w.CommentId;
        var names = ParseMentions(w.Body).Select(t => t.Username).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count > MaxMentions) throw Invalid("body", $"در هر نظر حداکثر {Fa(MaxMentions)} نفر را می‌توان نام برد.");
        var labels = ParseGroupMentions(w.Body).Select(t => t.Name).Distinct(StringComparer.Ordinal).ToList();
        if (labels.Count > MaxGroupMentions) throw Invalid("body", $"در هر نظر حداکثر {Fa(MaxGroupMentions)} گروه یا واحد را می‌توان نام برد.");
        // an edit: who heard of the comment already (and whom it named), and the groups and units it named, under the names
        // it gave them
        var heard = w.Edit
            ? (await c.QueryAsync<(Guid UserId, bool Direct)>(tx.Cmd("select user_id, direct from forms.comment_mentions where comment_id = @commentId",
                new { commentId }, ct))).ToList()
            : [];
        var before = heard.Select(h => h.UserId).ToHashSet();
        var namedBefore = heard.Where(h => h.Direct).Select(h => h.UserId).ToArray();
        var groupsBefore = w.Edit
            ? (await c.QueryAsync<(string Type, Guid Id, string Name)>(tx.Cmd(
                "select principal_type, principal_id, name from forms.comment_group_mentions where comment_id = @commentId",
                new { commentId }, ct))).Select(g => new NamedGroup(g.Type, g.Id, g.Name)).ToList()
            : [];
        var current = (await forms.Current(form, ct)).Parsed;
        Task<bool> MayRead(Guid id, string name) => CanRead(Reader(id, name), form, current, row.Id, false, ct, internalComments: w.Internal);

        // ---- people
        var named = new List<(Guid Id, string Username, string Name)>();
        if (names.Count > 0)
        {
            // active people, and those the comment named before this edit (first, should a new account have their username)
            var found = (await c.QueryAsync<(Guid Id, string Username, string Name)>(tx.Cmd("""
                select id, username::text, display_name from iam.users
                where lower(username::text) = any(@names) and ((status = 'active' and deleted_at is null) or id = any(@namedBefore))
                order by (id = any(@namedBefore)) desc
                """, new { names = names.Select(n => n.ToLowerInvariant()).ToArray(), namedBefore }, ct))).ToList();
            var refused = new List<string>();
            foreach (var n in names)
            {
                var p = found.FirstOrDefault(f => string.Equals(f.Username, n, StringComparison.OrdinalIgnoreCase));
                // isolated left-to-right (LRI … PDI): in Persian text «@ali» would otherwise read «ali@»
                if (p.Id == Guid.Empty || (p.Id != me && !before.Contains(p.Id) && !await MayRead(p.Id, p.Name))) refused.Add("\u2066@" + n + "\u2069");
                else named.Add(p);
            }
            var who1 = w.Internal ? "همکاری با این نام کاربری که نظرهای داخلی این رکورد را ببیند" : "همکاری با این نام کاربری که به این رکورد دسترسی داشته باشد";
            var whoMany = w.Internal ? "همکارانی با این نام‌های کاربری که نظرهای داخلی این رکورد را ببینند" : "همکارانی با این نام‌های کاربری که به این رکورد دسترسی داشته باشند";
            var where = w.Internal ? "این نظر داخلی" : "این نظر";
            if (refused.Count == 1) throw Invalid("body", $"«{refused[0]}» را نمی‌توان در {where} نام برد: {who1} پیدا نشد.");
            if (refused.Count > 1) throw Invalid("body", $"«{string.Join("»، «", refused)}» را نمی‌توان در {where} نام برد: {whoMany} پیدا نشدند.");
        }

        // ---- groups and units
        var groups = new List<(NamedGroup Group, List<Guid> Readers)>();
        if (labels.Count > 0)
        {
            if (!(await access.Global(who, ct)).Has(Perm.ViewDirectory))
                throw Invalid("body", "نام بردن گروه‌ها و واحدها برای شما باز نیست؛ همکاران را با نام کاربری‌شان نام ببرید.");
            foreach (var label in labels)
            {
                var g = await ResolveGroup(tx, label, w.Picks, groupsBefore, ct);
                if (groups.Any(x => x.Group.Type == g.Type && x.Group.Id == g.Id)) continue;
                // named before this edit: its members were checked and told then
                if (groupsBefore.Any(x => x.Type == g.Type && x.Id == g.Id)) { groups.Add((g, [])); continue; }
                var members = g.Type == "group" ? await directory.GroupMembers(g.Id, ct) : await directory.UsersOf("org_unit", g.Id, null, includeDescendants: true, ct);
                if (members.Count > MaxGroupMembers)
                    throw Invalid("body", $"«{label}» بیش از {Fa(MaxGroupMembers)} عضو دارد؛ گروه یا واحد کوچک‌تری را نام ببرید.");
                members.Remove(me);
                var people = members.Count == 0 ? [] : (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd(
                    "select id, display_name from iam.users where id = any(@ids) and status = 'active' and deleted_at is null order by display_name, id",
                    new { ids = members.ToArray() }, ct))).ToList();
                var possible = await PossibleReaders(tx, form, row, people.Select(p => p.Id).ToList(), ct);
                var readers = new List<Guid>();
                foreach (var p in people)
                    if (before.Contains(p.Id) || ((possible is null || possible.Contains(p.Id)) && await MayRead(p.Id, p.Name))) readers.Add(p.Id);
                if (readers.Count == 0)
                    throw Invalid("body", w.Internal
                        ? $"هیچ‌یک از اعضای «{label}» نظرهای داخلی این رکورد را نمی‌بیند؛ آن را نام نبرید."
                        : $"هیچ‌یک از اعضای «{label}» به این رکورد دسترسی ندارد؛ آن را نام نبرید.");
                groups.Add((g, readers));
            }
        }

        // ---- what the comment names now: the people named keep (or get) their place in it; someone no longer named keeps
        // a row that is not direct (they heard of the comment), so naming them again later does not notify them twice
        var direct = named.Where(p => p.Id != me).Select(p => p.Id).Distinct().ToArray();
        if (w.Edit)
        {
            await c.ExecuteAsync(tx.Cmd("update forms.comment_mentions set direct = false where comment_id = @commentId and direct and not (user_id = any(@direct))",
                new { commentId, direct }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from forms.comment_group_mentions where comment_id = @commentId", new { commentId }, ct));
        }
        if (direct.Length > 0)
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.comment_mentions (comment_id, user_id, direct) select @commentId, unnest(@direct::uuid[]), true
                on conflict (comment_id, user_id) do update set direct = true
                """, new { commentId, direct }, ct));
        var groupReaders = groups.SelectMany(g => g.Readers).Distinct().ToArray();
        if (groupReaders.Length > 0)
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.comment_mentions (comment_id, user_id, direct) select @commentId, unnest(@groupReaders::uuid[]), false
                on conflict (comment_id, user_id) do nothing
                """, new { commentId, groupReaders }, ct));
        if (groups.Count > 0)
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.comment_group_mentions (comment_id, principal_type, principal_id, name)
                select @commentId, t.type, t.id, t.name from unnest(@types::text[], @ids::uuid[], @names::text[]) as t(type, id, name)
                on conflict do nothing
                """, new
                {
                    commentId, types = groups.Select(g => g.Group.Type).ToArray(), ids = groups.Select(g => g.Group.Id).ToArray(),
                    names = groups.Select(g => g.Group.Label).ToArray(),
                }, ct));
        // the writer watches the record from now on (an earlier «unwatch» stands)
        if (!w.Edit)
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_watchers (record_id, user_id, watching, reason) values (@recordId, @me, true, 'commenter')
                on conflict (record_id, user_id) do nothing
                """, new { recordId = row.Id, me }, ct));
        var link = $"/forms/{form.Id}/records/{row.Id}?comment={commentId}";
        var text = Clip(Plain(w.Body), 300);
        var told = new HashSet<Guid>(before) { me };
        foreach (var id in direct.Where(told.Add))
            await notifier.Add(tx, new NotificationInput(id, "forms.mention", $"{who.DisplayName} شما را در «{Name(row, form)}» نام برد", text, link,
                new { recordId = row.Id, formId = form.Id, commentId }), ct);
        foreach (var (g, readers) in groups)
            foreach (var id in readers.Where(told.Add))
                await notifier.Add(tx, new NotificationInput(id, "forms.mention", $"{who.DisplayName} «{g.Label}» را در «{Name(row, form)}» نام برد", text, link,
                    new { recordId = row.Id, formId = form.Id, commentId }), ct);
    }

    // ================================================================== links

    /// <summary>Link kinds as seen from one record, with the text that reads «this record … the other one».</summary>
    public static readonly IReadOnlyDictionary<string, string> LinkLabels = new Dictionary<string, string>
    {
        ["relates"] = "مرتبط با",
        ["blocks"] = "مسدودکنندهٔ",
        ["blocked_by"] = "مسدودشده با",
        ["duplicates"] = "تکراریِ",
        ["duplicated_by"] = "تکرارشده در",
        ["parent"] = "والدِ",
        ["child"] = "زیرمجموعهٔ",
    };

    /// <summary>The stored form (from, to, kind) of a link created on <paramref name="self"/> towards <paramref name="other"/>.</summary>
    public static (Guid From, Guid To, string Kind)? Stored(string? kind, Guid self, Guid other) => kind switch
    {
        "relates" => (self, other, "relates"),
        "blocks" => (self, other, "blocks"),
        "blocked_by" => (other, self, "blocks"),
        "duplicates" => (self, other, "duplicates"),
        "duplicated_by" => (other, self, "duplicates"),
        "parent" => (self, other, "parent"),
        "child" => (other, self, "parent"),
        _ => null,
    };

    /// <summary>A stored link as seen from one of its ends (the inverse kind on the «to» record).</summary>
    public static string Seen(string kind, bool fromSide) => (kind, fromSide) switch
    {
        ("blocks", false) => "blocked_by",
        ("duplicates", false) => "duplicated_by",
        ("parent", false) => "child",
        _ => kind,
    };

    private sealed class LinkRow
    {
        public Guid Id { get; set; }
        public Guid FromId { get; set; }
        public Guid ToId { get; set; }
        public string Kind { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string? CreatedByName { get; set; }
        public DateTime? RemovedAt { get; set; }
        public string? RemovedByName { get; set; }
    }

    private sealed class OtherRow
    {
        public Guid Id { get; set; }
        public Guid FormId { get; set; }
        public string FormTitle { get; set; } = "";
        public string? Number { get; set; }
        public string? Title { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    /// <summary>Of <paramref name="ids"/> (records of any forms), those the person can read, with what may be said of them.</summary>
    private async Task<Dictionary<Guid, OtherRow>> ReadableRecords(UserContext who, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, OtherRow>();
        if (ids.Count == 0) return result;
        var rows = await db.Query<OtherRow>("""
            select r.id, r.form_id, f.title as form_title, r.number, r.title, r.status, r.deleted_at
            from forms.records r join forms.forms f on f.id = r.form_id and f.deleted_at is null
            where r.id = any(@ids)
            """, new { ids = ids.ToArray() }, ct);
        foreach (var g in rows.GroupBy(r => r.FormId))
        {
            var form = await forms.Get(g.Key, ct);
            if (form is null || !(await forms.Perms(who, form, ct)).Has(Perm.BrowseStructure)) continue;
            var schema = (await forms.Current(form, ct)).Parsed;
            var args = new DynamicParameters();
            args.Add("ids", g.Select(r => r.Id).ToArray());
            var view = await security.Predicate(who, form, schema, Perm.ViewItems, args, ct);
            var bin = await security.Predicate(who, form, schema, Perm.DeleteItems, args, ct);
            var readable = (await db.Query<Guid>($"""
                select r.id from forms.records r {RecordSecurity.Join}
                where r.id = any(@ids) and ((r.deleted_at is null and {view}) or (r.deleted_at is not null and {bin}))
                """, args, ct)).ToHashSet();
            foreach (var r in g.Where(r => readable.Contains(r.Id))) result[r.Id] = r;
        }
        return result;
    }

    /// <summary>
    /// The links of a record (with <paramref name="removed"/> also those taken away, for the activity stream). The other
    /// end is described — form, number, title, status — only when the person can read it; otherwise the link is shown as
    /// «رکورد محرمانه» with nothing about that record (not even its id). <c>canRemove</c>: whether the person may take the
    /// link away here — editing this record (<c>canEdit</c>), reading the other end (as <see cref="RemoveLink"/> asks:
    /// false for every confidential link alike, so it tells nothing of that record), and the other end no record of a case
    /// an open step of which is about them (<see cref="ManagedByOthers"/>, asked of the ends they read only).
    /// </summary>
    public async Task<JsonObject> Links(UserContext who, FormRow form, Guid recordId, bool removed, CancellationToken ct)
    {
        var (row, _, _) = await records.Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        // a record of an archived workspace keeps its links as they are until the workspace is restored; they change as the
        // record page's edit (DemandEdit)
        var canEdit = form.WorkspaceArchivedAt is null && await security.CanEdit(who, form, current, row, ct: ct);
        var links = (await db.Query<LinkRow>("""
            select l.id, l.from_id, l.to_id, l.kind, l.created_at, cu.display_name as created_by_name, l.removed_at, ru.display_name as removed_by_name
            from forms.record_links l
            left join iam.users cu on cu.id = l.created_by
            left join iam.users ru on ru.id = l.removed_by
            where (l.from_id = @recordId or l.to_id = @recordId) and (@removed or l.removed_at is null)
            order by l.created_at, l.id
            """, new { recordId, removed }, ct)).ToList();
        var others = links.Select(l => l.FromId == recordId ? l.ToId : l.FromId).Distinct().ToList();
        var readable = await ReadableRecords(who, others, ct);
        // a link whose other end they do not read is not theirs to take away; of the others, those whose other end is a
        // record of a case about them stay as its managers leave them — asked of the readable ends only, so that a
        // confidential end's case tells nothing through the link
        var managed = canEdit ? await ManagedByOthers(who, readable.Keys.ToList(), ct) : new HashSet<Guid>();
        var items = new JsonArray();
        foreach (var l in links)
        {
            var fromSide = l.FromId == recordId;
            var kind = Seen(l.Kind, fromSide);
            var otherId = fromSide ? l.ToId : l.FromId;
            var other = readable.GetValueOrDefault(otherId);
            items.Add(new JsonObject
            {
                ["id"] = l.Id,
                ["kind"] = kind,
                ["label"] = LinkLabels.GetValueOrDefault(kind, kind),
                ["createdAt"] = l.CreatedAt,
                ["createdByName"] = l.CreatedByName,
                ["removedAt"] = l.RemovedAt,
                ["removedByName"] = l.RemovedByName,
                ["canRemove"] = canEdit && l.RemovedAt is null && other is not null && !managed.Contains(otherId),
                ["confidential"] = other is null,
                ["record"] = other is null ? null : new JsonObject
                {
                    ["id"] = other.Id,
                    ["formId"] = other.FormId,
                    ["formTitle"] = other.FormTitle,
                    ["number"] = other.Number,
                    ["title"] = other.Title,
                    ["status"] = other.Status,
                    ["deleted"] = other.DeletedAt is not null,
                },
            });
        }
        return new JsonObject { ["canEdit"] = canEdit, ["items"] = items };
    }

    /// <summary>
    /// A record's links change as the record page's edit (<see cref="RecordSecurity.CanEdit"/>): EditItems on it, and on a
    /// process case's record ManageLists as well — never by the person an open step of the case is about, who is told why
    /// (StepSubject: its managers link it). A link is part of both its records, so the other end is asked too
    /// (<see cref="DemandOtherEnd"/>).
    /// </summary>
    private async Task DemandEdit(UserContext who, FormRow form, RecordRow row, string message, CancellationToken ct)
    {
        var current = (await forms.Current(form, ct)).Parsed;
        if (await security.CanEdit(who, form, current, row, ct: ct)) return;
        if (await security.Can(who, form, current, row.Id, Perm.EditItems, ct: ct) && await security.AboutThem(who, row, ct)) throw StepSubject.Refusal();
        throw ApiException.Forbidden(message);
    }

    /// <summary>
    /// Refuses (<see cref="StepSubject.Refusal"/>) a link added to or taken from <paramref name="otherEnd"/> — the record at
    /// the far end of the one the request is sent to — when it is the record of a case an open step of which is about the
    /// person: the link changes that record as much as the one it is sent to, and while the step is open its managers
    /// link it (<see cref="RecordSecurity.AboutThem"/>), not the person from a record of theirs or a colleague's.
    /// </summary>
    private async Task DemandOtherEnd(UserContext who, Guid otherEnd, CancellationToken ct)
    {
        if ((await ManagedByOthers(who, [otherEnd], ct)).Count > 0) throw StepSubject.Refusal();
    }

    /// <summary>Of <paramref name="recordIds"/>, the records of a case an open step of which — or of a case of its call tree —
    /// is about the person (<see cref="RecordSecurity.CasesAboutThem"/>, one read for them all); none for the system.</summary>
    private async Task<IReadOnlySet<Guid>> ManagedByOthers(UserContext who, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        if (who.IsSystem || recordIds.Count == 0) return new HashSet<Guid>();
        var cases = (await db.Query<(Guid Id, Guid Instance)>("""
            select id, process_instance_id from forms.records where id = any(@ids) and process_instance_id is not null
            """, new { ids = recordIds.ToArray() }, ct)).ToList();
        if (cases.Count == 0) return new HashSet<Guid>();
        var about = await security.CasesAboutThem(who, cases.Select(c => c.Instance).ToList(), ct);
        return cases.Where(c => about.Contains(c.Instance)).Select(c => c.Id).ToHashSet();
    }

    /// <summary>Serialises link changes touching these records (duplicate and single-parent checks).</summary>
    private static async Task LockLinks(NpgsqlTransaction tx, IEnumerable<Guid> recordIds, CancellationToken ct)
    {
        foreach (var id in recordIds.Distinct().Order())
            await tx.Connection!.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "forms.links:" + id }, ct));
    }

    /// <summary>Links the record to another one: editing it here (<see cref="DemandEdit"/>), read permission there (a record
    /// the person cannot read is «not found», exactly like one that does not exist), and there no record of a case about
    /// them (<see cref="DemandOtherEnd"/>).</summary>
    public async Task<Guid> AddLink(UserContext who, FormRow form, Guid recordId, LinkInput input, CancellationToken ct)
    {
        who.Require();
        var (row, _, _) = await records.Readable(who, form, recordId, ct: ct);
        await DemandEdit(who, form, row, "برای پیوند دادن این رکورد اجازهٔ ویرایش آن لازم است.", ct);
        if (Stored(input.Kind, recordId, input.TargetId) is not { } link) throw Invalid("kind", "نوع پیوند درست نیست.");
        if (input.TargetId == recordId) throw Invalid("targetId", "رکورد را نمی‌توان به خودش پیوند داد.");
        var target = await db.One<(Guid FormId, DateTime? DeletedAt)>("select form_id, deleted_at from forms.records where id = @id", new { id = input.TargetId }, ct);
        var targetForm = target.FormId == Guid.Empty || target.DeletedAt is not null ? null : await forms.Get(target.FormId, ct);
        if (targetForm is null || !await CanRead(who, targetForm, (await forms.Current(targetForm, ct)).Parsed, input.TargetId, false, ct))
            throw ApiException.NotFound("رکورد مقصد پیدا نشد.");
        await DemandOtherEnd(who, input.TargetId, ct);
        // a link is part of both records: neither may be in an archived workspace
        await forms.RequireWritable(form);
        await forms.RequireWritable(targetForm);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, [form.WorkspaceId, targetForm.WorkspaceId], ct);
            await LockLinks(tx, [link.From, link.To], ct);
            var duplicate = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                select exists (select 1 from forms.record_links where removed_at is null and kind = @Kind
                  and ((from_id = @From and to_id = @To) or (kind = 'relates' and from_id = @To and to_id = @From)))
                """, new { link.From, link.To, link.Kind }, ct));
            if (duplicate) throw ApiException.Conflict("این پیوند پیش‌تر ثبت شده است.", "link_exists");
            if (link.Kind == "parent")
            {
                if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists (select 1 from forms.record_links where removed_at is null and kind = 'parent' and to_id = @To)", new { link.To }, ct)))
                    throw ApiException.Conflict("رکورد زیرمجموعه پیش‌تر والد دارد؛ هر رکورد یک والد دارد.", "parent_exists");
                if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists (select 1 from forms.record_links where removed_at is null and kind = 'parent' and from_id = @To and to_id = @From)", new { link.From, link.To }, ct)))
                    throw ApiException.Conflict("دو رکورد نمی‌توانند والد یکدیگر باشند.", "parent_cycle");
            }
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_links (id, from_id, to_id, kind, created_by) values (@id, @From, @To, @Kind, @by)
                """, new { id, link.From, link.To, link.Kind, by = who.Id }, ct));
            await audit.Write(who, "record.linked", "record", recordId.ToString(),
                new { form = form.Key, row.Number, link = id, kind = input.Kind, target = input.TargetId }, form.WorkspaceId, tx, ct);
        }, ct);
        return id;
    }

    /// <summary>The refusal of a link whose other end the person cannot read: one answer for every such link, whatever that
    /// record is (a case about them or a colleague's), so that it tells nothing of it.</summary>
    internal const string UnreadEndRefusal = "پیوند به رکوردی که اجازهٔ دیدن آن را ندارید برداشته نمی‌شود؛ آن را کسی برمی‌دارد که هر دو رکورد را می‌بیند.";

    /// <summary>Takes a link of the record away: editing the record (<see cref="DemandEdit"/>) and reading its other end, as
    /// a link is added (a link is part of both its records: one to a record they do not read is refused alike, with
    /// <see cref="UnreadEndRefusal"/>, before anything about that record is asked), and that end no record of a case about
    /// them (<see cref="DemandOtherEnd"/>). The link is kept as removed for the stream.</summary>
    public async Task RemoveLink(UserContext who, FormRow form, Guid recordId, Guid linkId, CancellationToken ct)
    {
        who.Require();
        var (row, _, _) = await records.Readable(who, form, recordId, ct: ct);
        await DemandEdit(who, form, row, "برای برداشتن پیوند اجازهٔ ویرایش این رکورد لازم است.", ct);
        // a link's ends never change: its other end is asked before the change, whose transaction reads the link again
        var otherEnd = await db.Scalar<Guid?>("""
            select case when from_id = @recordId then to_id else from_id end from forms.record_links
            where id = @linkId and removed_at is null and (from_id = @recordId or to_id = @recordId)
            """, new { linkId, recordId }, ct) ?? throw ApiException.NotFound("پیوند پیدا نشد.");
        // read as the links tab reads it (its canRemove): a confidential end is answered alike whatever it is
        if (!(await ReadableRecords(who, [otherEnd], ct)).ContainsKey(otherEnd)) throw ApiException.Forbidden(UnreadEndRefusal);
        await DemandOtherEnd(who, otherEnd, ct);
        await forms.RequireWritable(form);
        await db.Tx(async (c, tx) =>
        {
            var ends = await c.QueryFirstOrDefaultAsync<LinkRow>(tx.Cmd("""
                select id, from_id, to_id, kind, created_at from forms.record_links
                where id = @linkId and removed_at is null and (from_id = @recordId or to_id = @recordId)
                """, new { linkId, recordId }, ct)) ?? throw ApiException.NotFound("پیوند پیدا نشد.");
            // the other end's workspace too: a link is part of both records
            var spaces = await c.QueryAsync<Guid>(tx.Cmd("""
                select f.workspace_id from forms.records r join forms.forms f on f.id = r.form_id where r.id = any(@ids)
                """, new { ids = new[] { ends.FromId, ends.ToId } }, ct));
            await WorkspaceGuard.RequireWritable(tx, spaces.Append(form.WorkspaceId), ct);
            await LockLinks(tx, [ends.FromId, ends.ToId], ct);
            var kind = await c.ExecuteScalarAsync<string?>(tx.Cmd("""
                update forms.record_links set removed_at = now(), removed_by = @by where id = @linkId and removed_at is null returning kind
                """, new { linkId, by = who.Id }, ct)) ?? throw ApiException.NotFound("پیوند پیدا نشد.");
            await audit.Write(who, "record.unlinked", "record", recordId.ToString(), new { form = form.Key, row.Number, link = linkId, kind }, form.WorkspaceId, tx, ct);
        }, ct);
    }

    // ================================================================== watcher notifications (debounced per record)

    private sealed class EventRow
    {
        public long Id { get; set; }
        public long? HistoryId { get; set; }
        public Guid? CommentId { get; set; }
        public DateTime At { get; set; }
    }

    private sealed class HistoryRow
    {
        public long Id { get; set; }
        public string Action { get; set; } = "";
        public JsonObject Changes { get; set; } = [];
        public Guid? ChangedBy { get; set; }
        public string? ChangedByName { get; set; }
        public DateTime ChangedAt { get; set; }
    }

    private sealed class CommentRow
    {
        public Guid Id { get; set; }
        public Guid AuthorId { get; set; }
        public string? AuthorName { get; set; }
        public string Body { get; set; } = "";
        public string Visibility { get; set; } = "public";
        public DateTime CreatedAt { get; set; }
        /// <summary>the files it carries</summary>
        public int Files { get; set; }
    }

    /// <summary>
    /// Sends the notifications of records that are due at <paramref name="nowUtc"/> (default: the database's clock, which
    /// stamped the events): quiet for <see cref="Debounce"/>, or waiting <see cref="MaxWait"/> since their first unsent
    /// event (at most <paramref name="maxRecords"/> records).
    /// </summary>
    public async Task<DigestResult> SendDue(Notifier notifier, DateTime? nowUtc = null, int maxRecords = 200, CancellationToken ct = default)
    {
        var now = nowUtc ?? await db.Scalar<DateTime>("select now()", ct: ct);
        var due = (await db.Query<Guid>("""
            select record_id from forms.watch_events group by record_id
            having max(at) <= @quiet or min(at) <= @stale
            order by min(at) limit @n
            """, new { quiet = now - Debounce, stale = now - MaxWait, n = maxRecords + 1 }, ct)).ToList();
        int done = 0, sent = 0;
        foreach (var recordId in due.Take(maxRecords))
        {
            try
            {
                sent += await Digest(recordId, now, notifier, ct);
                done++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "watchers of record {Record}: notification failed", recordId);
            }
        }
        // bulk changes whose records are quiet now: after the records' own digests, which keep later changes for them
        var bulk = await SendBulkNotices(notifier, now, ct);
        return new DigestResult(done, sent + bulk.Sent, (due.Count > maxRecords && done > 0) || bulk.More);
    }

    /// <summary>One record: its unsent events (removed in the same transaction), then one notification per watcher.</summary>
    private async Task<int> Digest(Guid recordId, DateTime nowUtc, Notifier notifier, CancellationToken ct) => await db.Tx(async (c, tx) =>
    {
        if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select pg_try_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "forms.watch:" + recordId }, ct)))
            return 0; // another worker is on it
        var events = (await c.QueryAsync<EventRow>(tx.Cmd("select id, history_id, comment_id, at from forms.watch_events where record_id = @recordId order by id",
            new { recordId }, ct))).ToList();
        // gone (sent by another worker) or busy again since the due list was read
        if (events.Count == 0 || (events.Max(e => e.At) > nowUtc - Debounce && events.Min(e => e.At) > nowUtc - MaxWait)) return 0;
        await c.ExecuteAsync(tx.Cmd("delete from forms.watch_events where id = any(@ids)", new { ids = events.Select(e => e.Id).ToArray() }, ct));

        var row = await c.QueryFirstOrDefaultAsync<RecordRow>(tx.Cmd($"select {RecordStore.Cols} from forms.records r where r.id = @recordId", new { recordId }, ct));
        var form = row is null ? null : await forms.Get(row.FormId, ct, tx);
        if (row is null || form is null) return 0;
        var current = (await forms.Current(form, ct)).Parsed;
        var schema = (await forms.Version(form.Id, row.FormVersion, ct, tx))?.Parsed ?? current;
        // a draft is its writer's work in progress: its changes are announced once it is submitted (as automation does);
        // comments on it are still news for its watchers
        var historyIds = row.Status == "draft" ? [] : events.Where(e => e.HistoryId is not null).Select(e => e.HistoryId!.Value).ToArray();
        var history = (await c.QueryAsync<HistoryRow>(tx.Cmd("""
            select h.id, h.action, h.changes, h.changed_by, u.display_name as changed_by_name, h.changed_at
            from forms.record_history h left join iam.users u on u.id = h.changed_by
            where h.id = any(@ids) and h.record_id = @recordId order by h.id
            """, new { ids = historyIds, recordId }, ct))).ToList();
        var comments = (await c.QueryAsync<CommentRow>(tx.Cmd("""
            select x.id, x.author_id, u.display_name as author_name, x.body, x.visibility, x.created_at,
                   (select count(*) from forms.record_attachments a where a.comment_id = x.id and a.removed_at is null)::int as files
            from forms.record_comments x left join iam.users u on u.id = x.author_id
            where x.id = any(@ids) and x.record_id = @recordId and x.deleted_at is null order by x.created_at, x.id
            """, new { ids = events.Where(e => e.CommentId is not null).Select(e => e.CommentId!.Value).ToArray(), recordId }, ct))).ToList();
        if (history.Count == 0 && comments.Count == 0) return 0;

        await KeepAssignees(tx, row, schema, current, history, ct);
        // every watcher who can read the record is told, however many cannot (they are passed over, never counted)
        var watchers = await EffectiveWatchers(tx, row, schema, current, ct);
        // field changes that follow a bulk change of the record are told in that operation's one notification (Collaboration.Bulk)
        if (await HoldForBulk(tx, row, history, watchers, ct) && history.Count == 0 && comments.Count == 0) return 0;
        if (watchers.Count == 0) return 0;
        var possible = await PossibleReaders(tx, form, row, watchers.Select(w => w.Id).ToList(), ct);
        var mentioned = comments.Count == 0 ? [] : (await c.QueryAsync<(Guid CommentId, Guid UserId)>(tx.Cmd(
            "select comment_id, user_id from forms.comment_mentions where comment_id = any(@ids)", new { ids = comments.Select(x => x.Id).ToArray() }, ct))).ToHashSet();
        // the files attached to the record now (blob ids): of those attached or removed meanwhile, what still stands
        var liveFiles = !history.Any(h => h.Action is "attach" or "detach") ? new HashSet<string>()
            : (await c.QueryAsync<Guid>(tx.Cmd("select blob_id from forms.record_attachments where record_id = @recordId and comment_id is null and removed_at is null",
                new { recordId }, ct))).Select(b => b.ToString()).ToHashSet();
        var sent = 0;
        foreach (var w in watchers)
        {
            // their own changes and comments, and comments that named them (they heard of those at once), are not news to them
            var hs = history.Where(h => h.ChangedBy != w.Id).ToList();
            var cs = comments.Where(x => x.AuthorId != w.Id && !mentioned.Contains((x.Id, w.Id))).ToList();
            if (hs.Count == 0 && cs.Count == 0) continue;
            if (possible is not null && !possible.Contains(w.Id)) continue;
            var reader = Reader(w.Id, w.Name);
            if (!await CanRead(reader, form, current, row.Id, row.DeletedAt is not null, ct)) continue;
            // internal comments only to watchers who read the record through its permissions
            if (cs.Any(x => x.Visibility == "internal") && !await security.CanReadInternal(reader, form, current, row.Id, ct: ct))
            {
                cs = cs.Where(x => x.Visibility != "internal").ToList();
                if (hs.Count == 0 && cs.Count == 0) continue;
            }
            var perms = await security.RecordPerms(reader, form, row.SecurableId, ct);
            // the record's history is theirs to read as on its page (RecordStore.History): ViewVersions, or owning the record
            var reading = new Reading(perms.Has(Perm.ViewSensitive), await security.FieldAccess(reader, schema, current, ct),
                perms.Has(Perm.ViewVersions) || row.OwnerId == w.Id);
            if (Compose(form, row, schema, current, history, w.Id, cs, reading, liveFiles) is not { } n) continue;
            await notifier.Add(tx, new NotificationInput(w.Id, "forms.watch", n.Title, n.Body, n.Link, new { recordId = row.Id, formId = form.Id, events = n.Count }), ct);
            sent++;
        }
        return sent;
    }, ct);

    /// <summary>
    /// People put into (or taken out of) a «مسئول» field keep watching the record (unless they unwatched it): whoever was
    /// assigned hears of the change that reassigned them too. Being put into one is news that overrides an «unwatch» from
    /// before it (the record was not theirs then); an «unwatch» after it stands.
    /// </summary>
    private static async Task KeepAssignees(NpgsqlTransaction tx, RecordRow row, ParsedSchema schema, ParsedSchema current, List<HistoryRow> history, CancellationToken ct)
    {
        var fields = ResponsibleFields(schema, current).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        if (fields.Count == 0) return;
        var people = new Dictionary<Guid, string>();
        var assigned = new Dictionary<Guid, (string Field, DateTime At)>();
        foreach (var h in history)
            foreach (var (key, change) in h.Changes)
                if (fields.Contains(key) && change is JsonObject fromTo)
                {
                    var was = UserIds(fromTo["from"]).ToHashSet();
                    foreach (var u in UserIds(fromTo["to"]))
                    {
                        people.TryAdd(u, key);
                        if (!was.Contains(u)) assigned[u] = (key, h.ChangedAt);
                    }
                    foreach (var u in was) people.TryAdd(u, key);
                }
        if (people.Count == 0) return;
        var c = tx.Connection!;
        if (assigned.Count > 0)
            await c.ExecuteAsync(tx.Cmd("""
                update forms.record_watchers w set watching = true, reason = 'assignee', field_key = t.field, updated_at = now()
                from unnest(@users::uuid[], @keys::text[], @ats::timestamptz[]) as t(uid, field, at)
                where w.record_id = @recordId and w.user_id = t.uid and not w.watching and w.updated_at < t.at
                """, new { recordId = row.Id, users = assigned.Keys.ToArray(), keys = assigned.Values.Select(a => a.Field).ToArray(),
                    ats = assigned.Values.Select(a => a.At).ToArray() }, ct));
        await c.ExecuteAsync(tx.Cmd("""
            insert into forms.record_watchers (record_id, user_id, watching, reason, field_key)
            select @recordId, u.id, true, 'assignee', t.field from unnest(@users::uuid[], @keys::text[]) as t(uid, field) join iam.users u on u.id = t.uid
            on conflict (record_id, user_id) do nothing
            """, new { recordId = row.Id, users = people.Keys.ToArray(), keys = people.Values.ToArray() }, ct));
    }

    private sealed record Composed(string Title, string Body, string Link, int Count);

    /// <summary>How one watcher reads the record: sensitive values unmasked or not, fields hidden for them, and whether
    /// they may read its history (who changed what, and values that have since been overwritten).</summary>
    private sealed record Reading(bool CanSensitive, IReadOnlyDictionary<string, string> Access, bool History);

    private const int MaxLines = 8;
    private const int MaxFieldsPerLine = 4;

    /// <summary>
    /// The notification of one watcher about the record's new history rows (<paramref name="history"/>, their own among
    /// them) and comments: values as on their record page (masked without ViewSensitive, fields hidden for them left out
    /// — an edit of only such fields is not mentioned at all). Someone who may read the record's history is told who
    /// changed what, row by row (files attached and removed by name); anyone else only how the record now stands
    /// (<see cref="Summary"/>, with the files attached now: <paramref name="liveFiles"/>). A comment says how many files it
    /// carries. Null when nothing is left to say.
    /// </summary>
    private static Composed? Compose(FormRow form, RecordRow row, ParsedSchema schema, ParsedSchema current, List<HistoryRow> history, Guid watcher,
        List<CommentRow> comments, Reading reading, IReadOnlySet<string> liveFiles)
    {
        var lines = new List<string>();
        int changes = 0, said = 0, told = 0;
        string? only = null;
        if (reading.History)
            // their own changes are not news to them
            foreach (var h in history.Where(h => h.ChangedBy != watcher))
            {
                var actor = h.ChangedByName ?? "سامانه";
                string? line = h.Action switch
                {
                    "create" => $"{actor} رکورد را ثبت کرد.",
                    "delete" => $"{actor} رکورد را حذف کرد.",
                    "restore" => $"{actor} رکورد را بازگرداند.",
                    "attach" => $"{actor} {FileNames(FilesOf(h, "to").ConvertAll(f => f.Name))} را پیوست کرد.",
                    "detach" => $"{actor} پیوست {FileNames(FilesOf(h, "from").ConvertAll(f => f.Name))} را برداشت.",
                    // a move to the current version: not its values (fields the version no longer has are gone from it)
                    "upgrade" => $"{actor} رکورد را به نسخهٔ تازهٔ فرم منتقل کرد.",
                    _ => Changes(h.Changes, schema, current, reading.CanSensitive, reading.Access) is { Count: > 0 } parts ? $"{actor}: {string.Join("؛ ", parts)}" : null,
                };
                if (line is null) continue;
                changes++;
                only = h.Action;
                if (lines.Count < MaxLines) { lines.Add(line); told++; }
            }
        else if (Summary(row, schema, current, history, watcher, reading, liveFiles) is { Lines.Count: > 0 } summary)
        {
            // one event: the record as it now stands
            changes = told = 1;
            only = summary.Action;
            lines.AddRange(summary.Lines);
        }
        foreach (var x in comments)
        {
            said++;
            if (lines.Count >= MaxLines) continue;
            // a comment of files only says how many it carries
            var text = Clip(Plain(x.Body), 160);
            var files = x.Files > 0 ? $"{Fa(x.Files)} پیوست" : "";
            var content = text.Length == 0 ? files : files.Length == 0 ? $"«{text}»" : $"«{text}» ({files})";
            lines.Add($"{(x.Visibility == "internal" ? "نظر داخلی" : "نظر")} {x.AuthorName ?? "—"}: {content}");
            told++;
        }
        var count = changes + said;
        if (count == 0) return null;
        if (count > told) lines.Add($"و {Fa(count - told)} رویداد دیگر");
        var name = Name(row, form);
        var title = said == 0
            ? count > 1 ? $"{Fa(count)} تغییر در «{name}»"
              : only switch
              {
                  "create" => $"«{name}» ثبت شد", "delete" => $"«{name}» حذف شد", "restore" => $"«{name}» بازگردانده شد",
                  "attach" => $"پیوست تازه در «{name}»", "detach" => $"پیوستی از «{name}» برداشته شد",
                  "upgrade" => $"«{name}» به نسخهٔ تازهٔ فرم منتقل شد", _ => $"«{name}» تغییر کرد",
              }
            : changes == 0 ? (count == 1 ? $"نظر تازه روی «{name}»" : $"{Fa(count)} نظر تازه روی «{name}»")
            : $"{Fa(count)} رویداد تازه در «{name}»";
        var body = string.Join("\n", lines);
        if (body.Length > 1000) body = body[..999] + "…";
        var link = $"/forms/{form.Id}/records/{row.Id}" + (changes == 0 ? $"?comment={comments[^1].Id}" : "");
        return new Composed(title, body, link, count);
    }

    /// <summary>
    /// What a watcher who may not read the record's history is told of its new history rows: how the record now stands
    /// against how it stood before others' first change — the fields (and the status) others changed that now hold
    /// another value, with their current values as the person's record page shows them, and whether it went to the
    /// recycle bin or came back — never a value that stood in between (one changed and changed back is not mentioned at
    /// all) nor who made which change. A record someone else wrote meanwhile is just «ثبت شد». Of its files (attached
    /// without a file field): those others attached that are still there, and those they removed that are gone. The action
    /// (create, delete, restore, attach, detach or update) picks the title.
    /// </summary>
    private static (List<string> Lines, string Action) Summary(RecordRow row, ParsedSchema schema, ParsedSchema current, List<HistoryRow> history, Guid watcher,
        Reading reading, IReadOnlySet<string> liveFiles)
    {
        // their own changes are not news to them: what counts is the record before the first change someone else made
        var news = history.Where(h => h.ChangedBy != watcher).ToList();
        if (news.Count == 0) return ([], "update");
        if (news.Any(h => h.Action == "create")) return (["رکورد ثبت شد."], "create");
        var lines = new List<string>();
        var action = "update";
        if (news.FirstOrDefault(h => h.Action is "delete" or "restore") is { } bin && (bin.Action == "restore") != (row.DeletedAt is not null))
        {
            action = bin.Action;
            lines.Add(bin.Action == "restore" ? "رکورد بازگردانده شد." : "رکورد حذف شد.");
        }
        // a move to the current version alone is told as such: it changed no value anyone gave
        if (news.All(h => h.Action == "upgrade")) return (["رکورد به نسخهٔ تازهٔ فرم منتقل شد."], "upgrade");
        var before = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var h in news.Where(h => h.Action is not ("attach" or "detach" or "upgrade")))
            foreach (var (key, change) in h.Changes)
                before.TryAdd(key, change?["from"]);
        var changed = new JsonObject();
        foreach (var (key, was) in before)
        {
            var now = key == "$status" ? JsonValue.Create(row.Status) : row.Data[key];
            if (!(FormValidator.Empty(was) && FormValidator.Empty(now)) && !JsonNode.DeepEquals(was, now))
                changed[key] = new JsonObject { ["to"] = now?.DeepClone() };
        }
        var fields = false;
        if (Changes(changed, schema, current, reading.CanSensitive, reading.Access) is { Count: > 0 } parts)
        {
            lines.Add(string.Join("؛ ", parts));
            action = "update";
            fields = true;
        }
        var (added, removed) = NetFiles(news, liveFiles);
        if (added.Count > 0) lines.Add($"پیوست تازه: {FileNames(added)}");
        if (removed.Count > 0) lines.Add($"پیوست برداشته شد: {FileNames(removed)}");
        if (!fields && action == "update" && (added.Count > 0) != (removed.Count > 0)) action = added.Count > 0 ? "attach" : "detach";
        return (lines, action);
    }

    /// <summary>The files of an attach (to) or detach (from) history row: (blob id, name).</summary>
    private static List<(string Id, string Name)> FilesOf(HistoryRow h, string side) =>
        h.Changes[RecordStore.AttachmentsKey]?[side] is JsonArray files
            ? files.OfType<JsonObject>().Select(f => (J.Str(f, "id") ?? "", J.Str(f, "name") ?? "")).ToList()
            : [];

    /// <summary>
    /// The names of the files <paramref name="news"/> attached that are still attached (<paramref name="liveFiles"/>: blob
    /// ids), and of those it removed that are not — one attached and removed again, or removed and attached again, is
    /// neither — in the order of the events.
    /// </summary>
    private static (List<string> Added, List<string> Removed) NetFiles(List<HistoryRow> news, IReadOnlySet<string> liveFiles)
    {
        var added = new List<(string Id, string Name)>();
        var removed = new List<(string Id, string Name)>();
        foreach (var h in news.Where(h => h.Action is "attach" or "detach"))
        {
            var attach = h.Action == "attach";
            var (into, from) = attach ? (added, removed) : (removed, added);
            foreach (var f in FilesOf(h, attach ? "to" : "from"))
            {
                var i = from.FindIndex(x => x.Id == f.Id);
                if (i >= 0) from.RemoveAt(i);
                else into.Add(f);
            }
        }
        return (added.Where(f => liveFiles.Contains(f.Id)).Select(f => f.Name).ToList(),
            removed.Where(f => !liveFiles.Contains(f.Id)).Select(f => f.Name).ToList());
    }

    private const int MaxFileNames = 3;

    // first strong isolate … pop directional isolate: a name in its own direction inside a Persian line
    private static readonly string Fsi = ((char)0x2068).ToString(), Pdi = ((char)0x2069).ToString();

    /// <summary>«a.pdf»، «b.png»: at most three names (each with Latin letters or digits read in its own direction), then
    /// how many more.</summary>
    private static string FileNames(IReadOnlyList<string> names)
    {
        var shown = string.Join("، ", names.Take(MaxFileNames).Select(n =>
        {
            var name = Clip(n, 60);
            return "«" + (name.Any(AsciiLetterOrDigit) ? Fsi + name + Pdi : name) + "»";
        }));
        return names.Count > MaxFileNames ? $"{shown} و {Fa(names.Count - MaxFileNames)} فایل دیگر" : shown;
    }

    /// <summary>«label: new value» of the fields of one history row this person may see.</summary>
    private static List<string> Changes(JsonObject changes, ParsedSchema schema, ParsedSchema current, bool canSensitive, IReadOnlyDictionary<string, string> access)
    {
        var to = new JsonObject();
        foreach (var (k, v) in changes) to[k] = v?["to"]?.DeepClone();
        var safe = RecordSecurity.ForReader(to, schema, current, canSensitive, access, []);
        var parts = new List<string>();
        var more = 0;
        foreach (var (key, _) in changes)
        {
            string? text;
            if (key == "$status") text = "وضعیت: «" + SystemFields.StatusLabels.GetValueOrDefault(J.Text(to[key]) ?? "", J.Text(to[key]) ?? "") + "»";
            else if (!safe.ContainsKey(key) || (schema.Field(key) ?? current.Field(key)) is not { } f || f.Type == "hidden") text = null;
            else
            {
                var shown = FormValidator.Empty(safe[key]) ? "" : ValueText.Shown(f, safe[key]);
                if (f.Type == "richtext") shown = Regex.Replace(shown, "<[^>]*>", " ");
                var value = Clip(shown, 60);
                text = value.Length == 0 ? $"«{f.Label}» خالی شد" : $"«{f.Label}»: {Isolated(f, value, RecordSecurity.LooksMasked(safe[key]))}";
            }
            if (text is null) continue;
            if (parts.Count < MaxFieldsPerLine) parts.Add(text);
            else more++;
        }
        if (more > 0) parts.Add($"و {Fa(more)} فیلد دیگر");
        return parts;
    }

    /// <summary>Types whose values are codes: read left to right whatever the line around them.</summary>
    private static readonly HashSet<string> CodeTypes = ["email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode"];

    /// <summary>
    /// A value inside a Persian (right-to-left) line: masked values and codes isolated left to right (LRI … PDI) — in such
    /// a line «••••0899» would read «0899••••», the digits taking the place of the dots — and other text holding Latin
    /// letters or digits isolated in its own direction (FSI … PDI), so it neither reorders the line nor is reordered by
    /// it. Persian text stays as it is.
    /// </summary>
    private static string Isolated(FieldDef f, string value, bool masked) =>
        masked || CodeTypes.Contains(f.Type) ? "\u2066" + value + "\u2069"
        : value.Any(AsciiLetterOrDigit) ? "\u2068" + value + "\u2069"
        : value;
}

/// <summary>
/// «forms.watch.digest» (lane notify): the debounced notifications of record watchers. It keeps itself going — every pass
/// ends with Continue (at once while more records are due, else after <see cref="Idle"/>) — so the queue holds one row; the
/// recurring registration only starts it and revives it if it ever dies.
/// </summary>
public sealed class WatchDigestJob(Collaboration collab, Notifier notifier, ILogger<WatchDigestJob> log) : IJobHandler
{
    public const string KindName = "forms.watch.digest";
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);
    public string Kind => KindName;
    public string Lane => Lanes.Notify;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var r = await collab.SendDue(notifier, ct: ct);
        try { await notifier.Flush(); } catch (Exception e) { log.LogDebug(e, "watchers: live push failed"); }
        return JobOutcome.Continue(r.More ? TimeSpan.Zero : Idle);
    }
}
