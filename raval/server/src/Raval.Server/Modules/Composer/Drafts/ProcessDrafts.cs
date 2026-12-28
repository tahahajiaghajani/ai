using System.Text.Json.Nodes;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Ai;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;

namespace Raval.Modules.Composer.Drafts;

/// <summary>
/// The process agent's draft (docs/spec/COMPOSER.md §9): the description read by rules, a model asked once for what they are not sure of
/// and its plan held to the person's words, then compiled as the composer compiles — people, groups, roles and units found in the
/// directory, the organisation's own forms where the text names one — but without making any form: what no form holds yet is told.
/// The reading and the compiling take a place in the server's line of drafts (<see cref="DraftLine"/>); the model is waited for without one.
/// </summary>
public sealed class ProcessDrafts(IComposerCatalog catalog, IComposerDirectory directory, IComposerReader reader, IPlanCompiler compiler, IAiGateway ai, SettingsService settings,
    DraftLine line, ILogger<ProcessDrafts> log)
    : IProcessDrafts
{
    public const string NoModel = "هوش مصنوعی در دسترس نیست؛ پیش‌نویس با قواعد از متن خوانده شد.";
    public const string ModelFailed = "هوش مصنوعی پاسخ قابل استفاده‌ای نداد؛ پیش‌نویس با قواعد از متن خوانده شد.";
    public const string TooLong = "شرح برای یک پرسش از هوش مصنوعی بلند بود؛ پیش‌نویس با قواعد از متن خوانده شد. برای شرح‌های بلند «ساخت کامل با هوش مصنوعی» بهتر است.";
    private const int MaxNotes = 12;

    public async Task<ProcessDraft> Draft(UserContext who, ProcessDraftRequest request, CancellationToken ct = default)
    {
        var text = request.Description.Trim();
        var name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim();
        using var turn = await line.Enter(who, ct);
        var snapshot = await catalog.Load(who, request.WorkspaceId ?? Guid.Empty, ct);
        var notes = new List<string>();
        var read = await reader.Read(who, text, [], name, null, snapshot, ct: ct);
        // (a reading that ran out of time gave no plan: whatever makes the draft, the person is told a part of the text was not read)
        if (read is { OutOfTime: true })
        {
            notes.Add(ReadingTime.Note);
            read = null;
        }
        var usedAi = false;
        ComposerPlan? plan = null;
        if (read is not { Sure: true })
        {
            var (made, said) = await FromModel(who, request, text, name, snapshot, read, turn, ct);
            plan = made;
            usedAi = made is not null;
            notes.AddRange(said);
        }
        if (plan is null && read is not null)
        {
            plan = read.Plan;
            notes.AddRange(read.Notes);
            if (read.Unread.Count > 0) notes.Add($"این بخش از شرح در فرایند نیامده است: {string.Join("، ", read.Unread.Select(x => "«" + x + "»"))}");
            if (read.Doubts.Where(d => !read.Unread.Contains(d)).Take(4).ToList() is { Count: > 0 } doubts)
                notes.Add($"این بخش‌های شرح را با اطمینان نخواندم؛ طرح را در این‌جا بررسی کنید: {string.Join("، ", doubts.Select(w => $"«{PlanParser.Short(w, 120)}»"))}");
        }
        plan ??= HeuristicPlanner.Plan(text, [], snapshot, name, ct);
        PlanParser.EnsureForms(plan, fillGaps: true);
        if (plan.Name.Length == 0) plan.Name = "فرایند پیشنهادی";
        var composition = await compiler.Compile(who, plan, snapshot, [], new CompileOptions { ProcessName = name, ProcessOnly = true }, ct);
        var steps = composition.Steps.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        // whom the directory could not settle, and what the compiler decided about a step; the linter's own findings go with the draft
        foreach (var q in composition.Questions.Where(q => q.Kind is "actor" or "operation" && !q.Answered)) notes.Add(q.Text + " در مشخصات مرحله تعیین کنید.");
        notes.AddRange(composition.Issues.Where(i => i.Code?.StartsWith("lint:", StringComparison.Ordinal) != true && i.Ref is { } r && steps.Contains(r)).Select(i => i.Message));
        var open = composition.Forms.Where(f => f.Status == "new").SelectMany(f => f.Fields).ToList();
        if (composition.Forms.Where(f => f.Status != "new").Select(f => $"«{f.Title}»").ToList() is { Count: > 0 } own) notes.Add($"فرم‌های موجود سازمان به کار رفتند: {string.Join("، ", own)}.");
        if (open.Count > 0)
            notes.Add($"این اطلاعات هنوز در فرمی نیست: {string.Join("، ", open.Take(12).Select(f => $"«{f.Label}»"))}{(open.Count > 12 ? " و …" : "")}. «ساخت کامل با هوش مصنوعی» فرم‌ها را هم می‌سازد.");
        // (the process being designed is not one like itself)
        var similar = composition.SimilarProcesses.Where(p => p.Id != request.ProcessId).ToList();
        if (similar is [{ Score: >= 0.6 }, ..])
            notes.Add($"فرایندی مانند این هست: {string.Join("، ", similar.Where(p => p.Score >= 0.6).Select(p => $"«{p.Name}»"))}. پیش از ساختن یکی دیگر، آن را ببینید.");
        return new ProcessDraft(composition.Xml, composition.Name, usedAi, [.. notes.Distinct().Take(MaxNotes)],
            new JsonArray([.. open.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["type"] = f.Type })]),
            [.. similar.Select(p => new SimilarProcessDraft(p.Id, p.Key, p.Name))]);
    }

    /// <summary>The model's plan when it fits the person's words better than what the rules read, else why there is none.</summary>
    private async Task<(ComposerPlan? Plan, List<string> Notes)> FromModel(UserContext who, ProcessDraftRequest request, string text, string? name, CatalogSnapshot snapshot, ReadPlan? read,
        DraftTurn turn, CancellationToken ct)
    {
        if (!request.UseAi || !ai.IsAvailable(AiCapability.Chat)) return (null, [NoModel]);
        // (a description too long for one question is known before the hints are looked for: they are cut to the room left)
        var budget = ComposerAgents.Budget(await settings.Get<AiSettings>(ct));
        if (ComposerAgents.Structure(text, [], null, null, budget) is null) return (null, [TooLong]);
        var hints = CatalogHints.ForStructure(snapshot, await directory.Hints(who, text, 30, ct), text, ComposerAgents.HintChars);
        if (ComposerAgents.Structure(text, [], null, hints, budget) is not { } messages) return (null, [TooLong]);
        PlanParser.StructureResult answer;
        try
        {
            answer = PlanParser.Structure(await turn.Outside(() => ai.ChatJson(messages, ComposerAgents.StructureSchema, new AiCaller(who.User?.Id, "process.generate", AiPriority.Standard), ComposerAgents.PlanAnswerTokens, ct: ct), ct));
        }
        catch (Exception e) when (e is AiUnavailableException or AiBusyException or ApiException { Code: "ai_bad_output" })
        {
            log.LogInformation("a process draft fell back to the rules: {Kind}", e.GetType().Name);
            return (null, [ModelFailed]);
        }
        if (answer.Steps.Count == 0) return (null, [ModelFailed]);
        PlanParser.Currency(answer.Steps, text);
        var plan = new ComposerPlan { Name = name ?? answer.Name ?? "", Summary = answer.Summary, CaseDue = answer.CaseDue, Steps = answer.Steps };
        var held = await reader.Hold(who, plan, text, [], ct);
        if (read is not null && read.Fit >= held.Fit) return (null, []);
        // (held to a reading cut short: nothing it did not see was taken out, and the person is told)
        List<string> notes = held.OutOfTime ? [ReadingTime.Note] : [];
        if (held.Dropped.Count > 0) notes.Add($"هوش مصنوعی این‌ها را هم نوشته بود که در شرح نیست و کنار گذاشته شد: {string.Join("، ", held.Dropped.Take(8))}");
        return (plan, notes);
    }
}
