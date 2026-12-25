using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Search;

/// <summary>
/// The header search («جستجو در همه‌جا», docs/spec/WORK.md §E): one text, five groups — records, cases, documents, forms
/// and workspaces — each trimmed by the rules of its own list, inside the query:
/// <list type="bullet">
/// <item>records of every form the person may browse, by exact number (across all of them) or by the words of the record
/// (<c>r.search</c>, which holds no sensitive value and no field hidden from anyone; titles are masked when saved), with
/// each form's row-level security (<see cref="RecordSecurity.AcrossForms"/>) in the WHERE clause;</item>
/// <item>process cases among those the person may see (<see cref="ProcessQueries.VisibleInstances"/>), by exact number,
/// or from three letters by number, title or business key as the cases list finds them;</item>
/// <item>documents through the documents' read scope (<see cref="DocAccess.Scope"/>) and the documents list's text rule
/// (<see cref="DocumentService.TextMatchSql"/>) — lexical only: no model takes part;</item>
/// <item>forms and workspaces the person may browse, by name.</item>
/// </list>
/// Ranked (an exact number first, then the words' rank, then the latest) and capped (<c>limit</c> per group, and
/// <c>more</c> when there are others). The statements do not grow with the number of forms — after a permission change
/// too: the securables and ACLs of the forms are read at once (<see cref="AccessService.Warm"/>) — and every group runs
/// within what is left of <see cref="SearchLimits.Budget"/> (at most <see cref="SearchLimits.GroupBudget"/>): a group that
/// does not finish in time is answered empty with <c>timedOut</c>, the others still come.
/// </summary>
public sealed class SearchService(Db db, FormStore forms, FormSchemas schemas, RecordSecurity security, AccessService access,
    ProcessQueries processes, DocAccess documents, SearchLimits limits)
{
    public const int MinLength = 2, MaxLength = 200, DefaultLimit = 6, MaxLimit = 20;

    private static readonly (string Kind, string Label)[] Kinds =
    [
        ("records", "رکوردها"), ("cases", "پرونده‌ها"), ("documents", "اسناد"), ("forms", "فرم‌ها و فهرست‌ها"), ("workspaces", "فضاهای کاری"),
    ];

    private sealed record Group(List<JsonObject> Items, bool More, bool TimedOut = false)
    {
        public static readonly Group Empty = new([], false);
    }

    /// <summary>The text as searched: bidi controls (a number copied from a page carries them) removed, trimmed, capped.</summary>
    public static string Clean(string? q)
    {
        var s = string.Concat((q ?? "").Where(c => !BidiControl(c))).Trim();
        return s.Length > MaxLength ? s[..MaxLength] : s;
    }

    /// <summary>Every Bidi_Control character of Unicode: the Arabic letter mark (U+061C), LRM and RLM (U+200E–U+200F), the
    /// embeddings and overrides (U+202A–U+202E) and the isolates (U+2066–U+2069). Invisible, so a text carrying one finds
    /// nothing although it reads as the number shown.</summary>
    private static bool BidiControl(char c) =>
        c is '؜' or '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');

    public async Task<JsonObject> Search(UserContext who, string? q, int? limit, CancellationToken ct)
    {
        who.Require();
        var text = Clean(q);
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var result = new JsonObject { ["q"] = text };
        var groups = new Dictionary<string, Group>();
        if (PersianText.Normalize(text).Trim().Length >= MinLength)
        {
            var clock = Stopwatch.StartNew();
            // what the person may browse, read once: forms (published ones hold records), workspaces
            var visible = await forms.Visible(who, null, null, null, false, ct);
            groups["workspaces"] = await Workspaces(who, text, size, ct);
            groups["forms"] = Forms(visible, text, size);
            groups["records"] = await Timed(clock, ct, t => Records(who, text, size, visible, t));
            groups["cases"] = await Timed(clock, ct, t => Cases(who, text, size, t));
            groups["documents"] = await Timed(clock, ct, t => Documents(who, text, size, t));
        }
        // the groups in their order, those with an exact number first
        var ordered = Kinds.OrderBy(k => groups.TryGetValue(k.Kind, out var g) && g.Items.Any(i => i["exact"]?.GetValue<bool>() == true) ? 0 : 1);
        result["groups"] = new JsonArray(ordered.Select(k =>
        {
            var g = groups.GetValueOrDefault(k.Kind) ?? Group.Empty;
            return (JsonNode)new JsonObject
            {
                ["kind"] = k.Kind,
                ["label"] = k.Label,
                ["items"] = new JsonArray(g.Items.Select(i => (JsonNode?)i).ToArray()),
                ["more"] = g.More,
                ["timedOut"] = g.TimedOut,
            };
        }).ToArray());
        return result;
    }

    /// <summary>Runs a group within what is left of the budget; a group cut short answers empty with timedOut.</summary>
    private async Task<Group> Timed(Stopwatch clock, CancellationToken ct, Func<CancellationToken, Task<Group>> run)
    {
        var left = limits.Budget - clock.Elapsed;
        if (left <= TimeSpan.Zero) return new Group([], false, TimedOut: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(left < limits.GroupBudget ? left : limits.GroupBudget);
        try { return await run(cts.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested && cts.IsCancellationRequested && IsCancel(e)) { return new Group([], false, TimedOut: true); }
    }

    private static bool IsCancel(Exception e) =>
        e is OperationCanceledException || e.InnerException is OperationCanceledException
        || (e is Npgsql.PostgresException { SqlState: "57014" }) || e.InnerException is Npgsql.PostgresException { SqlState: "57014" };

    /// <summary>A capped list: <paramref name="size"/> items and whether there were more.</summary>
    private static Group Cap(List<JsonObject> rows, int size) => new(rows.Take(size).ToList(), rows.Count > size);

    // ------------------------------------------------------------------ records

    private sealed class RecordHit
    {
        public Guid Id { get; set; }
        public Guid FormId { get; set; }
        public string? Number { get; set; }
        public string? Title { get; set; }
        public string Status { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
        public bool Exact { get; set; }
    }

    private async Task<Group> Records(UserContext who, string text, int size, List<(FormRow Form, Perm Perms)> visible, CancellationToken ct)
    {
        var current = await schemas.Current(visible.Select(v => v.Form), ct);
        if (current.Count == 0) return Group.Empty;
        var args = new DynamicParameters();
        var readable = await security.AcrossForms(who, current, Perm.ViewItems, args, ct);
        if (readable == "false") return Group.Empty;
        args.Add("q", text);
        args.Add("limit", size + 1);
        // the number: the records_number_norm_idx expression; the words: records_search_idx — then each form's own rules
        var hits = (await db.Query<RecordHit>($"""
            select r.id, r.form_id, r.number, r.title, r.status, r.updated_at,
                   (r.number is not null and core.fa_normalize(r.number) = core.fa_normalize(@q)) as exact
            from forms.records r {RecordSecurity.Join}
            where r.deleted_at is null
              and ((r.number is not null and core.fa_normalize(r.number) = core.fa_normalize(@q)) or r.search @@ core.fa_tsquery(@q))
              and {readable}
            order by exact desc, coalesce(ts_rank(r.search, core.fa_tsquery(@q)), 0) desc, r.updated_at desc, r.id
            limit @limit
            """, args, ct)).ToList();
        var byId = visible.ToDictionary(v => v.Form.Id, v => v.Form);
        return Cap(hits.Select(h =>
        {
            var form = byId[h.FormId];
            return new JsonObject
            {
                ["id"] = h.Id,
                ["formId"] = h.FormId,
                ["formTitle"] = form.Title,
                ["workspaceName"] = form.WorkspaceName,
                ["number"] = h.Number,
                ["title"] = h.Title,
                ["status"] = h.Status,
                ["updatedAt"] = h.UpdatedAt,
                ["exact"] = h.Exact,
                ["link"] = $"/forms/{h.FormId}/records/{h.Id}",
            };
        }).ToList(), size);
    }

    // ------------------------------------------------------------------ cases

    private sealed class CaseHit
    {
        public Guid Id { get; set; }
        public string? Number { get; set; }
        public string? Title { get; set; }
        public string Status { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public string ProcessName { get; set; } = "";
        public bool Exact { get; set; }
    }

    /// <summary>A LIKE pattern for the text as it is (its own % and _ are no wildcards).</summary>
    private static string Contains(string normalized) =>
        "%" + normalized.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private async Task<Group> Cases(UserContext who, string text, int size, CancellationToken ct)
    {
        var args = new DynamicParameters();
        var visibleSql = await processes.VisibleInstances(who, args, "i", null, ct);
        args.Add("q", text);
        args.Add("limit", size + 1);
        var normalized = PersianText.Normalize(text);
        // from three letters, as the cases list finds a case (instances_search_idx, trigram); shorter texts by number only
        var words = "";
        if (normalized.Trim().Length >= 3)
        {
            args.Add("qlike", Contains(normalized));
            words = " or core.fa_normalize(coalesce(i.number, '') || ' ' || coalesce(i.title, '') || ' ' || coalesce(i.business_key, '')) like @qlike";
        }
        var hits = (await db.Query<CaseHit>($"""
            select i.id, i.number, i.title, i.status, i.started_at, p.name as process_name,
                   (i.number is not null and core.fa_normalize(i.number) = core.fa_normalize(@q)) as exact
            from bpm.instances i join bpm.processes p on p.id = i.process_id
            where ((i.number is not null and core.fa_normalize(i.number) = core.fa_normalize(@q)){words})
              and {visibleSql}
            order by exact desc, i.started_at desc, i.id
            limit @limit
            """, args, ct)).ToList();
        return Cap(hits.Select(h => new JsonObject
        {
            ["id"] = h.Id,
            ["number"] = h.Number,
            ["title"] = h.Title,
            ["status"] = h.Status,
            ["processName"] = h.ProcessName,
            ["startedAt"] = h.StartedAt,
            ["exact"] = h.Exact,
            ["link"] = $"/instances/{h.Id}",
        }).ToList(), size);
    }

    // ------------------------------------------------------------------ documents

    private sealed class DocumentHit
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Title { get; set; }
        public Guid LibraryId { get; set; }
        public string LibraryName { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
    }

    private async Task<Group> Documents(UserContext who, string text, int size, CancellationToken ct)
    {
        // across workspaces: an archived one's libraries are read at their own address only
        var libraries = await documents.Libraries(skipArchived: true, ct: ct);
        if (libraries.Count == 0) return Group.Empty;
        var scope = await documents.Scope(who, libraries, ct: ct);
        if (scope.Empty) return Group.Empty;
        var args = scope.Args(new { q = DocText.IndexNormalize(text), limit = size + 1 });
        // the documents whose words or content hold the text (documents_search_idx, chunks_tsv_idx), then the read scope and
        // the list's own rule on the version the person reads; a part of a file name inside a word is left to the library page
        var hits = (await db.Query<DocumentHit>($"""
            select d.id, d.name, d.title, d.library_id, l.name as library_name, d.updated_at
            from docs.documents d {scope.Joins}
            where d.id in (select x.id from docs.documents x where x.deleted_at is null and x.search @@ core.fa_tsquery(@q)
                           union select c.document_id from docs.chunks c where c.tsv @@ core.fa_tsquery(@q))
              and {scope.Where} and {DocumentService.TextMatchSql}
            order by coalesce(ts_rank({DocumentService.WordsSql}, core.fa_tsquery(@q)), 0) desc, d.updated_at desc, d.id
            limit @limit
            """, args, ct)).ToList();
        return Cap(hits.Select(h => new JsonObject
        {
            ["id"] = h.Id,
            ["name"] = h.Name,
            ["title"] = h.Title,
            ["libraryId"] = h.LibraryId,
            ["libraryName"] = h.LibraryName,
            ["updatedAt"] = h.UpdatedAt,
            ["link"] = $"/documents/{h.Id}",
        }).ToList(), size);
    }

    // ------------------------------------------------------------------ forms and workspaces

    /// <summary>Whether a name holds the text (core.fa_normalize on both sides, as SQL compares them).</summary>
    private static int Rank(string normalizedText, params string?[] names)
    {
        var first = PersianText.Normalize(names[0] ?? "");
        if (first.StartsWith(normalizedText, StringComparison.Ordinal)) return 0;
        return PersianText.Normalize(string.Join(' ', names.Where(n => n is not null))).Contains(normalizedText, StringComparison.Ordinal) ? 1 : -1;
    }

    private static Group Forms(List<(FormRow Form, Perm Perms)> visible, string text, int size)
    {
        var n = PersianText.Normalize(text);
        var hits = visible.Select(v => (v.Form, v.Perms, Rank: Rank(n, v.Form.Title, v.Form.Key, v.Form.Description)))
            .Where(x => x.Rank >= 0).OrderBy(x => x.Rank).ThenBy(x => x.Form.Title, StringComparer.Ordinal).ToList();
        return Cap(hits.Select(x => new JsonObject
        {
            ["id"] = x.Form.Id,
            ["key"] = x.Form.Key,
            ["title"] = x.Form.Title,
            ["kind"] = x.Form.Kind,
            ["workspaceName"] = x.Form.WorkspaceName,
            ["link"] = FormLink(x.Form, x.Perms),
        }).ToList(), size);
    }

    /// <summary>Where a form opens for the person, as the workspace's forms tab opens it: its records for a reader, its fill
    /// page for whoever adds records there (<see cref="FormStore.Submittable"/>), their own records on a published form they
    /// fill only through its process, the designer otherwise.</summary>
    public static string FormLink(FormRow f, Perm p) =>
        p.Has(Perm.ViewItems) || f.Kind == "list" ? $"/forms/{f.Id}/records"
        : FormStore.Submittable(f, p) ? $"/forms/{f.Key}/new"
        : f.CurrentVersion is not null ? $"/forms/{f.Id}/records"
        : $"/forms/{f.Id}/design";

    private sealed class WorkspaceHit
    {
        public Guid Id { get; set; }
        public Guid SecurableId { get; set; }
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
    }

    private async Task<Group> Workspaces(UserContext who, string text, int size, CancellationToken ct)
    {
        var n = PersianText.Normalize(text);
        var rows = await db.Query<WorkspaceHit>("""
            select id, securable_id, key, name, description from core.workspaces
            where archived_at is null and core.fa_normalize(name || ' ' || key || ' ' || coalesce(description, '')) like @qlike
            """, new { qlike = Contains(n) }, ct);
        await access.Warm(rows.Select(w => w.SecurableId), ct);
        var hits = new List<(WorkspaceHit Row, int Rank)>();
        foreach (var w in rows)
            if ((await access.Effective(who, w.SecurableId, ct)).Has(Perm.BrowseStructure)) hits.Add((w, Rank(n, w.Name, w.Key, w.Description)));
        return Cap(hits.OrderBy(x => x.Rank < 0 ? 2 : x.Rank).ThenBy(x => x.Row.Name, StringComparer.Ordinal).Select(x => new JsonObject
        {
            ["id"] = x.Row.Id,
            ["key"] = x.Row.Key,
            ["name"] = x.Row.Name,
            ["description"] = x.Row.Description,
            ["link"] = $"/workspaces/{x.Row.Id}",
        }).ToList(), size);
    }
}
