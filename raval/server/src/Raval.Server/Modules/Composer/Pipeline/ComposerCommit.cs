using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Store;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Pipeline;

public sealed record CommitTarget(string? Mode, Guid? ProcessId);
public sealed record CommitRequest(string? Name, string? Key, CommitTarget? Target);
public sealed record CommitResult(Guid ProcessId, Guid[] FormIds, List<string> Warnings);

/// <summary>
/// «ساخت فرایند و فرم‌ها» (docs/spec/COMPOSER.md §6): the composition written as forms and a process draft, in the person's
/// own request and through the same services their own clicks use (<see cref="FormStore"/>, <see cref="ProcessDefinitions"/>),
/// so every right, lint, guard and audit of those paths applies. The plan is compiled again against what exists now — the
/// preview may be hours old — with keys made unique against the database. Each service commits on its own, so a step
/// that fails undoes what this commit made before it (forms and a new process removed, an existing process's draft put
/// back), audited as those services audit it, and the composition is ready again.
/// </summary>
public sealed partial class ComposerCommit(Db db, ComposerStore store, ComposerService service, IComposerCatalog catalog, IPlanCompiler compiler,
    FormStore forms, ProcessDefinitions processes, AuditService audit, ILogger<ComposerCommit> log)
{
    /// <summary>The note of the first version of every form a commit creates.</summary>
    public const string PublishNote = "ساخته‌شده با هوش مصنوعی";

    /// <summary>Rounds of compiling with the keys found taken: a compiler that keeps proposing taken keys is refused after these.</summary>
    private const int KeyRounds = 3;

    [GeneratedRegex("^[a-z][a-z0-9_-]{1,60}$", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex KeyPattern();

    public async Task<CommitResult> Commit(UserContext who, Guid id, CommitRequest input, CancellationToken ct)
    {
        ComposerService.RequireSession(who);
        var row = await store.Own(who, id, ct);
        var (name, key, targetId) = Validate(input);
        if (row.Status != CompositionStatus.Ready || ComposerService.Committing(row)) throw NotReady(row);
        await service.Workspace(who, row.WorkspaceId, ct);
        var state = row.ReadState();
        if (state.Plan is null) throw NotReady(row);
        ProcessRow? target = null;
        if (targetId is { } pid)
        {
            target = await processes.Visible(who, pid, Perm.DesignProcess, ct);
            if (target.WorkspaceId != row.WorkspaceId)
                throw ApiException.BadRequest("فرایند انتخاب‌شده در فضای کاری این پیش‌نویس نیست.", "composer_target");
            if (await DraftChanged(target, ct)) throw DraftChangedError();
        }
        if (!await store.ClaimCommit(row.Id, row.OwnerId, ct))
            throw ApiException.Conflict("فرایند و فرم‌های این پیش‌نویس در حال ساخته‌شدن‌اند یا وضعیت آن در این فاصله تغییر کرد.", "composer_busy");

        var created = new List<Guid>();
        Guid? createdProcess = null;
        string? earlierDraft = null;
        string? writtenDraft = null;
        Composition? fresh = null;
        try
        {
            // 1–2. compiled again against what exists now, with the person's name and key, the keys unique in the database
            var snapshot = await catalog.Load(who, row.WorkspaceId, ct);
            var processName = target?.Name ?? name ?? (string.IsNullOrWhiteSpace(row.Name) ? null : row.Name.Trim());
            var (composition, keyNotes) = await Compile(who, row, state, snapshot, processName, target?.Key ?? key, target is not null, ct);
            composition.Issues.AddRange(state.ReviewNotes);
            fresh = composition;
            if (composition.HasErrors)
                throw new ApiException(409, "composition_errors", "پیش‌نمایش این پیش‌نویس خطا دارد؛ پیش از ساخت، آن‌ها را با توضیح بیشتر اصلاح کنید.")
                {
                    Extra = new { issues = composition.Issues.Where(i => i.Severity == ComposerIssue.Error).ToList() },
                };
            if (composition.HasOpenQuestions)
                throw new ApiException(409, "open_questions", "به پرسش‌های لازم این پیش‌نویس پاسخ داده نشده است.")
                {
                    Extra = new { questions = composition.Questions.Where(q => q.Required && !q.Answered).Select(q => q.Id).ToList() },
                };

            // 3. each new form, published: the process refers to its first version
            foreach (var f in composition.Forms.Where(f => f.Status != "existing"))
            {
                var formId = await forms.Create(who, new FormInput(row.WorkspaceId, f.Key, f.Title, null, null, "form", f.Schema?.DeepClone() as JsonObject), ct);
                created.Add(formId);
                await forms.Publish(who, formId, PublishNote, ct);
            }

            // 4. the process: a new one with the composition as its draft, or the composition as an existing one's new draft
            Guid processId;
            Linter.LintResult lint;
            if (target is null)
            {
                var processTitle = string.IsNullOrWhiteSpace(composition.Name) ? processName ?? state.Plan.Name : composition.Name.Trim();
                processId = await processes.Create(who, new ProcessInput(row.WorkspaceId, composition.ProcessKey, processTitle, composition.Summary,
                    composition.Category, null, null), ct);
                createdProcess = processId;
                lint = await processes.SaveDraft(who, processId, composition.Xml, ct);
            }
            else
            {
                // asked again right before it is written over: someone may have saved the draft since
                var now = await processes.Get(target.Id, ct);
                if (await DraftChanged(now, ct)) throw DraftChangedError();
                processId = target.Id;
                lint = await processes.SaveDraft(who, processId, composition.Xml, ct);
                earlierDraft = now.DraftXml ?? BpmnWriter.Empty(now.Key, now.Name);
                writtenDraft = composition.Xml;
            }

            // 5–6. audited and recorded together
            var formIds = created.ToArray();
            var preview = ComposerJson.ToNode(composition)!;
            await db.Tx(async (c, tx) =>
            {
                if (!await store.Committed(tx, row.Id, processId, formIds, preview, ct))
                    throw ApiException.Conflict("وضعیت این پیش‌نویس در این فاصله تغییر کرد.", "composer_busy");
                await audit.Write(who, "composer.committed", "composition", row.Id.ToString(), new
                {
                    compositionId = row.Id, processId, formIds,
                    reusedForms = composition.Forms.Where(f => f.Status == "existing" && f.ExistingFormId is not null).Select(f => f.ExistingFormId!.Value).ToArray(),
                    newFields = composition.Reuse.NewFields, reusedFields = composition.Reuse.ReusedFields,
                    target = target is null ? "new" : "existing",
                }, row.WorkspaceId, tx, ct);
            }, ct);

            var warnings = keyNotes
                .Concat(composition.Issues.Where(i => i.Severity == ComposerIssue.Warning).Select(i => i.Message))
                .Concat(lint.Issues.Select(i => i.Message))
                .Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
            await service.Tell(row.OwnerId, row.Id, CompositionStatus.Committed, ComposerStages.Done);
            return new CommitResult(processId, formIds, warnings);
        }
        catch (Exception e)
        {
            // what this commit made is undone whatever stopped it (also a request the person left): nothing half-made stays
            if (e is ApiException) log.LogInformation("composer: commit of {Id} refused: {Message}", row.Id, e.Message);
            else log.LogWarning(e, "composer: commit of {Id} failed; what it made is undone", row.Id);
            await Undo(who, createdProcess, target, earlierDraft, writtenDraft, created, row.WorkspaceId, row.Id);
            var status = fresh is { HasOpenQuestions: true } ? CompositionStatus.Questions : CompositionStatus.Ready;
            if (await store.ReleaseCommit(row.Id, status, fresh is null ? null : ComposerJson.ToNode(fresh), CancellationToken.None) > 0
                && status != row.Status)
                await service.Tell(row.OwnerId, row.Id, status, ComposerStages.Done);
            throw;
        }
    }

    private static (string? Name, string? Key, Guid? Target) Validate(CommitRequest input)
    {
        var errors = new Dictionary<string, string[]>();
        var name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim();
        var key = string.IsNullOrWhiteSpace(input.Key) ? null : input.Key.Trim().ToLowerInvariant();
        if (name is { Length: > ComposerService.MaxName }) errors["name"] = ["نام فرایند حداکثر ۲۰۰ نویسه باشد."];
        if (key is not null && !KeyPattern().IsMatch(key)) errors["key"] = ["کلید باید با حرف کوچک لاتین شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
        Guid? target = null;
        switch (input.Target?.Mode?.Trim())
        {
            case null or "" or "new":
                break;
            case "existing":
                if (input.Target.ProcessId is { } pid && pid != Guid.Empty) target = pid;
                else errors["target.processId"] = ["فرایندی را که پیش‌نویس تازه می‌گیرد انتخاب کنید."];
                break;
            default:
                errors["target.mode"] = ["مقصد باید فرایند تازه (new) یا فرایند موجود (existing) باشد."];
                break;
        }
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return (name, key, target);
    }

    private static ApiException NotReady(CompositionRow row) => row.Status switch
    {
        CompositionStatus.Queued or CompositionStatus.Running => ApiException.Conflict("این پیش‌نویس هنوز در حال ساخت است.", "composer_not_ready"),
        CompositionStatus.Questions => ApiException.Conflict("پیش از ساخت، به پرسش‌های لازم پاسخ دهید.", "composer_not_ready"),
        CompositionStatus.Failed => ApiException.Conflict("ساخت این پیش‌نویس ناتمام مانده است؛ ابتدا «تلاش دوباره» را بزنید.", "composer_not_ready"),
        CompositionStatus.Committed => ApiException.Conflict("فرایند این پیش‌نویس پیش‌تر ساخته شده است.", "composer_not_ready"),
        CompositionStatus.Cancelled => ApiException.Conflict("این پیش‌نویس لغو شده است.", "composer_not_ready"),
        _ => ApiException.Conflict("فرایند و فرم‌های این پیش‌نویس در حال ساخته‌شدن‌اند.", "composer_busy"),
    };

    private static ApiException DraftChangedError() => ApiException.Conflict(
        "پیش‌نویس این فرایند تغییرهای منتشرنشده دارد؛ ابتدا آن‌ها را منتشر کنید یا فرایند تازه‌ای بسازید.", "draft_changed");

    // ================================================================== compile with free keys

    /// <summary>
    /// The composition compiled with the keys the database already holds passed to the compiler: each round looks up the
    /// keys it proposes for new forms and the new process — and their suffixed forms (-2, -3 …), so one round usually
    /// settles them — and compiles again with them taken. Notes say which requested key could not be used.
    /// </summary>
    private async Task<(Composition Composition, List<string> Notes)> Compile(UserContext who, CompositionRow row, ComposerState state,
        CatalogSnapshot snapshot, string? processName, string? processKey, bool existing, CancellationToken ct)
    {
        var answers = ComposerPipeline.Standing(row.ReadAnswers(), state.Plan!);
        var takenForms = new HashSet<string>(StringComparer.Ordinal);
        var takenProcesses = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string>? firstKeys = null;
        for (var round = 1; ; round++)
        {
            var composition = await compiler.Compile(who, state.Plan!, snapshot, answers, new CompileOptions
            {
                ProcessName = processName, ProcessKey = processKey, TakenFormKeys = takenForms, TakenProcessKeys = takenProcesses,
            }, ct);
            ComposerPipeline.Quote(composition, state, row.Description);
            var newForms = composition.Forms.Where(f => f.Status != "existing").ToList();
            firstKeys ??= newForms.GroupBy(f => f.Ref).ToDictionary(g => g.Key, g => g.First().Key);
            var formKeys = newForms.Select(f => f.Key).Distinct().ToArray();
            string[] processKeys = existing ? [] : [composition.ProcessKey];
            var (forms, procs) = await Taken(formKeys, processKeys, ct);
            var clash = formKeys.Any(forms.Contains) || processKeys.Any(procs.Contains);
            if (!clash)
            {
                var notes = new List<string>();
                if (!existing && processKey is not null && composition.ProcessKey != processKey)
                    notes.Add($"کلید «{processKey}» را فرایند دیگری دارد؛ فرایند با کلید «{composition.ProcessKey}» ساخته شد.");
                foreach (var f in newForms)
                    if (firstKeys.TryGetValue(f.Ref, out var first) && first != f.Key)
                        notes.Add($"کلید «{first}» را فرم دیگری دارد؛ فرم «{f.Title}» با کلید «{f.Key}» ساخته شد.");
                return (composition, notes);
            }
            var grew = false;
            foreach (var k in forms) grew |= takenForms.Add(k);
            foreach (var k in procs) grew |= takenProcesses.Add(k);
            if (!grew || round >= KeyRounds)
                throw ApiException.Conflict("برای فرم‌ها یا فرایند این پیش‌نویس کلید آزادی پیدا نشد؛ کلید دیگری برای فرایند بدهید.", "key_taken");
        }
    }

    /// <summary>The keys of live forms and processes equal to these keys or suffixed from them (<c>key-…</c>).</summary>
    private async Task<(HashSet<string> Forms, HashSet<string> Processes)> Taken(string[] formKeys, string[] processKeys, CancellationToken ct)
    {
        var forms = formKeys.Length == 0 ? [] : (await db.Query<string>("""
            select key from forms.forms where deleted_at is null and (key = any(@keys) or key like any(@patterns)) limit 1000
            """, new { keys = formKeys, patterns = formKeys.Select(Suffixed).ToArray() }, ct)).ToHashSet(StringComparer.Ordinal);
        var procs = processKeys.Length == 0 ? [] : (await db.Query<string>("""
            select key from bpm.processes where deleted_at is null and (key = any(@keys) or key like any(@patterns)) limit 1000
            """, new { keys = processKeys, patterns = processKeys.Select(Suffixed).ToArray() }, ct)).ToHashSet(StringComparer.Ordinal);
        return (forms, procs);
    }

    /// <summary>A LIKE pattern of the key's suffixed forms (its own _ and % taken literally).</summary>
    private static string Suffixed(string key) => key.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "-%";

    // ================================================================== an existing process's draft

    /// <summary>
    /// The process's draft holds work nobody published: a published process's draft differs from its current version, and
    /// a process never published holds more than the empty start and end a new process gets. Writing the composition over
    /// it would lose that work.
    /// </summary>
    private async Task<bool> DraftChanged(ProcessRow p, CancellationToken ct)
    {
        if (p.CurrentVersion is { } version)
        {
            var published = await db.Scalar<string>("select bpmn_xml from bpm.process_versions where process_id = @id and version = @version",
                new { id = p.Id, version }, ct);
            return published is null || !string.Equals(published, p.DraftXml, StringComparison.Ordinal);
        }
        return !Untouched(p.DraftXml);
    }

    /// <summary>A draft with nothing designed in it: a start and an end event, none configured.</summary>
    public static bool Untouched(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return true;
        var model = BpmnParser.Parse(xml).Model;
        return model is not null && model.Config.Count == 0 && model.Lanes.Count == 0 && model.Nodes.Count <= 2
            && model.Nodes.Values.All(n => n.Type is NodeTypes.StartEvent or NodeTypes.EndEvent && n.Config.Count == 0
                && (n.Event is null || n.Event.Kind == EventKinds.None));
    }

    // ================================================================== undo

    /// <summary>
    /// Undoes what a commit made before it failed, newest first, through the same services (each audits its own step): the
    /// new process archived, the new forms deleted (soft). When a service refuses — the workspace archived or the person's
    /// right taken away in the middle of the commit — this commit's own rows are still taken away (they never existed
    /// before it), audited «composer.undone». An existing process's draft is written back only while it is still the
    /// composition's (nobody saved it since). Never cancelled: the request may be gone, the undo must still happen.
    /// </summary>
    private async Task Undo(UserContext who, Guid? createdProcess, ProcessRow? target, string? earlierDraft, string? writtenDraft, List<Guid> createdForms,
        Guid workspaceId, Guid compositionId)
    {
        var forced = new List<object>();
        if (createdProcess is { } pid)
        {
            try { await processes.Archive(who, pid, CancellationToken.None); }
            catch (Exception e)
            {
                log.LogWarning(e, "composer: the process {Process} of a failed commit is removed without the person's rights", pid);
                if (await Force("update bpm.processes set deleted_at = now(), status = 'archived', updated_at = now() where id = @id and deleted_at is null", pid))
                    forced.Add(new { process = pid });
            }
        }
        if (target is not null && earlierDraft is not null && writtenDraft is not null)
        {
            // compare and swap: a designer who saved the draft after the commit wrote it keeps their work
            var restored = await Force("""
                update bpm.processes set draft_xml = @earlier, draft_updated_at = now(), draft_updated_by = @by, updated_at = now()
                where id = @id and draft_xml = @written
                """, target.Id, new { earlier = earlierDraft, written = writtenDraft, by = who.Id });
            await Audited(who, "composer.draft_restored", compositionId, new { compositionId, processId = target.Id, restored }, workspaceId);
        }
        foreach (var formId in Enumerable.Reverse(createdForms))
        {
            try { await forms.Delete(who, formId, CancellationToken.None); }
            catch (Exception e)
            {
                log.LogWarning(e, "composer: the form {Form} of a failed commit is removed without the person's rights", formId);
                if (await Forced(() => forms.Withdraw(formId, CancellationToken.None), formId)) forced.Add(new { form = formId });
            }
        }
        if (forced.Count > 0) await Audited(who, "composer.undone", compositionId, new { compositionId, removed = forced }, workspaceId);
    }

    /// <summary>A compensating write of the undo, outside the person's rights; false when it changed nothing or failed (logged).</summary>
    private Task<bool> Force(string sql, Guid id, object? args = null) => Forced(async () =>
    {
        var p = new Dapper.DynamicParameters(args);
        p.Add("id", id);
        return await db.Exec(sql, p, CancellationToken.None) > 0;
    }, id);

    private async Task<bool> Forced(Func<Task<bool>> write, Guid id)
    {
        try { return await write(); }
        catch (Exception e)
        {
            log.LogError(e, "composer: the undo of a failed commit could not change {Id}", id);
            return false;
        }
    }

    private async Task Audited(UserContext who, string action, Guid compositionId, object details, Guid workspaceId)
    {
        try { await audit.Write(who, action, "composition", compositionId.ToString(), details, workspaceId, ct: CancellationToken.None); }
        catch (Exception e) { log.LogError(e, "composer: {Action} of {Id} was not audited", action, compositionId); }
    }
}
