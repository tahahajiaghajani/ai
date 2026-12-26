using System.Data;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Print;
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
/// <c>more</c> when there are others). A record or document found by words its title does not show carries an
/// <c>excerpt</c> (<see cref="Excerpt"/>): a short piece of the text it was found by, the words marked — taken only from
/// what the search reads for the person (a record's values its search text holds, read in the snapshot of the statement
/// that found it; the texts of the document version they read). The statements do not grow with the number of forms —
/// after a permission change too: the securables and ACLs of the forms are read at once (<see cref="AccessService.Warm"/>)
/// — and every group runs within what is left of <see cref="SearchLimits.Budget"/> (at most
/// <see cref="SearchLimits.GroupBudget"/>): a group that does not finish in time is answered empty with <c>timedOut</c>,
/// the others still come; records found before the time ran out — reading their excerpts' values included — come
/// without their excerpts.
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
        public int FormVersion { get; set; }
        public string? Number { get; set; }
        public string? Title { get; set; }
        public string Status { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
        public bool Exact { get; set; }
    }

    /// <summary>At most this many characters of a record's values are read for its excerpt: the first of each value, and no
    /// further value once that many are read (as its search text, <see cref="ValueText.Search"/>, ends after a whole field).
    /// The database sends each value cut there too (<see cref="ExcerptValues"/>), and only of the records shown.</summary>
    internal const int ExcerptChars = 100_000;

    /// <summary>
    /// The values of a record (<paramref name="data"/>, a jsonb expression) as an excerpt reads them: only the fields
    /// <paramref name="reads"/> names (a jsonb object of how each reads, <see cref="Reads"/>), each sent only as far as its
    /// first <c>@chars</c> characters of the text the excerpt reads of it, counted by that text, never by its JSON: a grid
    /// with only the columns its text reads, as many rows as hold that many characters, each cell only what its text is
    /// made of — a person's or a file's name, not its id (<c>forms.excerpt_grid</c>, migration 0196); a list of people,
    /// files, records or options as far as its text holds them, people and files by their names (<c>forms.excerpt_list</c>);
    /// another value depth first (<c>forms.excerpt_cut</c>, migration 0194: a text cut there, a list only its first members)
    /// — a value of megabytes is never sent whole. A value other than a grid whose stored form is no longer than that is sent
    /// as it is.
    /// </summary>
    internal static string ExcerptValues(string data, string reads) => $$"""
        (select coalesce(jsonb_object_agg(e.key, case
                  when f.value ->> 't' = 'grid' then forms.excerpt_grid(e.value, f.value -> 'c', @chars)
                  when pg_column_size(e.value) <= @chars then e.value
                  when f.value ->> 't' in ('names', 'lookup', 'options') and jsonb_typeof(e.value) = 'array'
                    then (forms.excerpt_list(e.value, f.value, @chars)).kept
                  else forms.excerpt_cut(e.value, @chars) end), '{}'::jsonb)
         from jsonb_each({{data}}) e join jsonb_each({{reads}}) f on f.key = e.key)
        """;

    /// <summary>What an excerpt reads of a record of <paramref name="schema"/> (<see cref="ExcerptValues"/>): the fields its
    /// search text holds (<see cref="ValueText.SearchFields"/>), each as <see cref="How"/> says it reads, of a grid the
    /// columns its text reads (<see cref="ValueText.GridColumns"/>) — a grid none of whose columns it reads is not read at
    /// all.</summary>
    internal static JsonObject Reads(ParsedSchema schema, ParsedSchema current)
    {
        var reads = new JsonObject();
        foreach (var f in ValueText.SearchFields(schema, current))
        {
            if (f.Type != "grid") { reads[f.Key] = How(f); continue; }
            var columns = ValueText.GridColumns(f, current.Field(f.Key)).Select(c =>
            {
                var how = How(c);
                how["k"] = c.Key;
                return (JsonNode?)how;
            }).ToArray();
            if (columns.Length > 0) reads[f.Key] = new JsonObject { ["t"] = "grid", ["c"] = new JsonArray(columns) };
        }
        return reads;
    }

    /// <summary>How the database reads the text of a value of <paramref name="f"/> (<see cref="ValueText.TextKind"/>), and
    /// of a choice the length of its options' labels by their values (<see cref="FieldDef.OptionLabel"/>: the first option
    /// of a value; a value of none is read as it is).</summary>
    internal static JsonObject How(FieldDef f)
    {
        var how = new JsonObject { ["t"] = ValueText.TextKind(f) };
        if (FieldTypes.Choice.Contains(f.Type) && f.Options is { Count: > 0 } options)
        {
            var labels = new JsonObject();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in options)
                if (o.Value is not null && seen.Add(o.Value) && o.Label is not null) labels[o.Value] = o.Label.Length;
            how["o"] = labels;
        }
        return how;
    }

    private async Task<Group> Records(UserContext who, string text, int size, List<(FormRow Form, Perm Perms)> visible, CancellationToken ct)
    {
        var current = await schemas.Current(visible.Select(v => v.Form), ct);
        if (current.Count == 0) return Group.Empty;
        var args = new DynamicParameters();
        var readable = await security.AcrossForms(who, current, Perm.ViewItems, args, ct);
        if (readable == "false") return Group.Empty;
        // the excerpts' words: none, no excerpts and no values read
        var words = SearchWords.Of(text, SearchForm.Records);
        args.Add("q", text);
        args.Add("limit", size + 1);
        var currentOf = current.ToDictionary(c => c.Form.Id, c => c.Schema);
        // one snapshot (REPEATABLE READ) for the records found and the values their excerpts read: the values are of the
        // very rows found and admitted — a change committed since, a record moved where the person may not read it, is
        // never read — yet read by a statement of their own, which the group's time may cut short without the records found
        List<RecordHit> hits = [];
        Dictionary<Guid, JsonObject> values = [];
        Dictionary<(Guid, int), ParsedSchema> versions = [];
        await using (var c = await db.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            var committed = new AfterCommitWork();
            var whole = await db.Within(tx, async () =>
            {
                // the number: the records_number_norm_idx expression; the words: records_search_idx — then each form's own rules
                hits = (await db.Query<RecordHit>($"""
                    select r.id, r.form_id, r.form_version, r.number, r.title, r.status, r.updated_at,
                           (r.number is not null and core.fa_normalize(r.number) = core.fa_normalize(@q)) as exact
                    from forms.records r {RecordSecurity.Join}
                    where r.deleted_at is null
                      and ((r.number is not null and core.fa_normalize(r.number) = core.fa_normalize(@q)) or r.search @@ core.fa_tsquery(@q))
                      and {readable}
                    order by exact desc, coalesce(ts_rank(r.search, core.fa_tsquery(@q)), 0) desc, r.updated_at desc, r.id
                    limit @limit
                    """, args, ct)).ToList();
                // the excerpts: of the records shown whose title and number do not hold every word, the values their search
                // text holds as their version and the form's current version let them be searched — past the group's time,
                // the records found without them
                if (words is null) return true;
                try
                {
                    var wanted = hits.Take(size).Where(h => !Excerpts.Shows(words, SearchForm.Records, $"{h.Title} {h.Number}")).ToList();
                    if (wanted.Count == 0) return true;
                    versions = await schemas.Versions(wanted.Select(h => (h.FormId, h.FormVersion)), ct);
                    var reads = new JsonObject();
                    foreach (var h in wanted)
                        if (versions.TryGetValue((h.FormId, h.FormVersion), out var schema))
                            reads[h.Id.ToString()] = Reads(schema, currentOf[h.FormId]);
                    if (reads.Count == 0) return true;
                    values = (await db.Query<(Guid Id, JsonObject Data)>($"""
                        select r.id, {ExcerptValues("r.data", "s.value")} as data
                        from forms.records r join jsonb_each(@reads) s on s.key = r.id::text
                        where r.id = any(@ids)
                        """, new { reads = new Jsonb(reads), ids = wanted.Select(h => h.Id).ToArray(), chars = ExcerptChars }, ct))
                        .ToDictionary(v => v.Id, v => v.Data);
                    return true;
                }
                catch (Exception e) when (ct.IsCancellationRequested && IsCancel(e)) { return false; }
            }, committed);
            // a statement cut short ended the transaction: nothing to commit
            if (whole)
            {
                await tx.CommitAsync(CancellationToken.None);
                committed.Run();
            }
        }
        var byId = visible.ToDictionary(v => v.Form.Id, v => v.Form);
        var shown = hits.Take(size).ToList();
        return new Group(shown.Select(h =>
        {
            var form = byId[h.FormId];
            var item = new JsonObject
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
            if (words is not null && !ct.IsCancellationRequested && versions.TryGetValue((h.FormId, h.FormVersion), out var schema)
                && values.TryGetValue(h.Id, out var data)
                && Excerpts.Of(words, SearchForm.Records, $"{h.Title} {h.Number}", RecordSources(schema, data, currentOf[h.FormId])) is { } excerpt)
                item["excerpt"] = excerpt.ToJson();
            return item;
        }).ToList(), hits.Count > size);
    }

    /// <summary>
    /// The texts a record's excerpt (<see cref="Excerpts.Of"/>) is taken from: the values its search text holds and nothing
    /// else (<see cref="ValueText.SearchParts"/>: no sensitive value, masked or not, no field hidden from anyone, no
    /// comment), read by the record's version and by the form's current version as it is now — a field made sensitive or
    /// hidden since stays out also before the record's search text is rewritten — each value after its field's label, the
    /// first <see cref="ExcerptChars"/> of each (a grid's text made only so far) and none past that many in all (read as
    /// they are asked for: the excerpt stops at a value holding every word of the search).
    /// </summary>
    internal static IEnumerable<ExcerptSource> RecordSources(ParsedSchema schema, JsonObject data, ParsedSchema current)
    {
        var read = 0;
        string? last = null;
        foreach (var (field, value) in ValueText.SearchParts(schema, data, current, ExcerptChars))
        {
            if (last is not null && last != field.Key && read > ExcerptChars) yield break;
            last = field.Key;
            var text = field.Type == "richtext" ? PrintText.Html(Cut(value)) : value;
            text = Cut(text);
            read += text.Length;
            yield return new ExcerptSource(field.Label, text,
                PersianDigits: field.Type is "number" or "currency" or "percent" or "rating" or "slider" or "date" or "datetime");
        }
        static string Cut(string s) => s.Length > ExcerptChars ? s[..ExcerptChars] : s;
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
        /// <summary>The version the person reads (<see cref="ReadScope.Joins"/>), and the summary only when it is of that
        /// version (<see cref="DocumentService.WordsSql"/>).</summary>
        public Guid? Vid { get; set; }
        public string? Summary { get; set; }
        public string[]? Tags { get; set; }
        public JsonObject? Metadata { get; set; }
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
            select d.id, d.name, d.title, d.library_id, l.name as library_name, d.updated_at, vis.vid,
                   case when d.summary_version_id = vis.vid then d.summary end as summary, d.tags, d.metadata
            from docs.documents d {scope.Joins}
            where d.id in (select x.id from docs.documents x where x.deleted_at is null and x.search @@ core.fa_tsquery(@q)
                           union select c.document_id from docs.chunks c where c.tsv @@ core.fa_tsquery(@q))
              and {scope.Where} and {DocumentService.TextMatchSql}
            order by coalesce(ts_rank({DocumentService.WordsSql}, core.fa_tsquery(@q)), 0) desc, d.updated_at desc, d.id
            limit @limit
            """, args, ct)).ToList();
        var shown = hits.Take(size).ToList();
        // the excerpts: of each document's content, the passage of the version the person reads that the search finds best
        var words = SearchWords.Of(text, SearchForm.Documents);
        var vids = shown.Where(h => h.Vid is not null).Select(h => h.Vid!.Value).Distinct().ToArray();
        var passages = words is null || vids.Length == 0 ? [] : (await db.Query<(Guid VersionId, string? Heading, string Content)>("""
            select distinct on (c.version_id) c.version_id, c.heading, c.content
            from docs.chunks c
            where c.version_id = any(@vids) and c.tsv @@ core.fa_tsquery(@q)
            order by c.version_id, ts_rank(c.tsv, core.fa_tsquery(@q)) desc, c.ord
            """, new { vids, q = DocText.IndexNormalize(text) }, ct)).ToDictionary(c => c.VersionId, c => (c.Heading, c.Content));
        var libraryOf = libraries.ToDictionary(l => l.Id);
        return new Group(shown.Select(h =>
        {
            var item = new JsonObject
            {
                ["id"] = h.Id,
                ["name"] = h.Name,
                ["title"] = h.Title,
                ["libraryId"] = h.LibraryId,
                ["libraryName"] = h.LibraryName,
                ["updatedAt"] = h.UpdatedAt,
                ["link"] = $"/documents/{h.Id}",
            };
            var passage = h.Vid is { } vid && passages.TryGetValue(vid, out var p) ? p : default((string? Heading, string Content)?);
            if (words is not null && Excerpts.Of(words, SearchForm.Documents, string.IsNullOrWhiteSpace(h.Title) ? h.Name : h.Title,
                    DocumentTexts(h, passage, libraryOf.GetValueOrDefault(h.LibraryId))) is { } excerpt)
                item["excerpt"] = excerpt.ToJson();
            return item;
        }).ToList(), hits.Count > size);
    }

    /// <summary>
    /// The texts a document may be shown by, those the search reads for the person (<see cref="DocumentService.TextMatchSql"/>):
    /// the summary when it is of the version they read, the passage of that version's content, its tags and metadata, and
    /// its file name when a title is shown instead — never a newer draft's text or summary for a reader of the published version.
    /// </summary>
    private static IEnumerable<ExcerptSource> DocumentTexts(DocumentHit h, (string? Heading, string Content)? passage, LibraryRow? library)
    {
        if (!string.IsNullOrWhiteSpace(h.Summary)) yield return new("خلاصه", h.Summary);
        if (passage is { } p)
        {
            yield return new(null, p.Content, Joined: true);
            if (!string.IsNullOrWhiteSpace(p.Heading)) yield return new(null, p.Heading);
        }
        if (h.Tags is { Length: > 0 } tags) yield return new("برچسب‌ها", string.Join("، ", tags));
        foreach (var (key, value) in h.Metadata ?? [])
            if (MetadataText(value) is { Length: > 0 } t)
                yield return new(library?.Parsed.Columns.FirstOrDefault(c => c.Key == key)?.Label, t);
        if (!string.IsNullOrWhiteSpace(h.Title)) yield return new("نام فایل", h.Name, Joined: true);
    }

    /// <summary>A metadata value as text: a value as it is, a person or an option by its name, a list joined.</summary>
    private static string? MetadataText(JsonNode? v) => v switch
    {
        JsonValue => J.Text(v),
        JsonObject o => J.Str(o, "name") ?? J.Str(o, "label"),
        JsonArray a => string.Join("، ", a.Select(MetadataText).Where(t => !string.IsNullOrEmpty(t))),
        _ => null,
    };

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
