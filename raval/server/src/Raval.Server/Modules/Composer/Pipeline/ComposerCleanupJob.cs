using System.Text.Json.Nodes;
using Raval.Core.Jobs;
using Raval.Modules.Composer.Store;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>
/// The daily retention of compositions (docs/spec/COMPOSER.md §5): rows older than <see cref="ComposerStore.KeepDays"/>
/// days that no job works on are deleted — a description and its plan are kept only as long as the person may come back
/// to them; what a commit created lives on in the forms and the process.
/// </summary>
public sealed class ComposerCleanupJob(ComposerStore store) : IJobHandler
{
    public const string KindName = "process.compose.cleanup";
    /// <summary>The time of day it runs (Tehran), away from the other nightly work.</summary>
    public const string At = "03:35";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    /// <summary>Only a count: nothing of a composition reaches the queue page.</summary>
    public IReadOnlyCollection<string> ShownFields => [JobData.All];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct) =>
        JobOutcome.Done(new JsonObject { ["removed"] = await store.DeleteOld(ct) });
}
