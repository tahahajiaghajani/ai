using Raval.Core.Auth;

namespace Raval.Modules.Bpm.Api;

/// <summary>
/// The predicted SLA-breach risk of an open task as the kartable and the task page show it: the level, the probability of
/// missing the due time, the probable finish, and what the prediction rests on (<c>step</c> or <c>process</c> history, the
/// <c>heuristic</c> share of the working budget spent, <c>overdue</c>, <c>none</c> without a due time; <c>Samples</c>, the
/// history's size, for monitors only).
/// </summary>
public sealed record TaskRiskTag(string Level, string LevelLabel, double? Risk, DateTime? ExpectedFinish, DateTime? DueAt, string Basis, int? Samples);

/// <summary>
/// The SLA-breach risk of open tasks, under the person's process scope (the tasks they hold, may claim, take part in or
/// monitor). The analytics module answers it; without it the kartable shows no risk and refuses a filter or sort by risk.
/// </summary>
public interface ITaskRisks
{
    /// <summary>The risk of each of the given open tasks the person may see (others, and closed or waiting tasks, are left out).</summary>
    Task<IReadOnlyDictionary<Guid, TaskRiskTag>> Of(UserContext who, IReadOnlyCollection<Guid> taskIds, CancellationToken ct);
}
