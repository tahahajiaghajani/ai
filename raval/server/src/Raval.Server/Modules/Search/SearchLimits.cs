namespace Raval.Modules.Search;

/// <summary>
/// How long the header search may take (<see cref="SearchService"/>): <see cref="Budget"/> for the whole answer and at
/// most <see cref="GroupBudget"/> for each of its timed groups (records, cases, documents). A group cut short is answered
/// empty with <c>timedOut</c>; the others still come.
/// </summary>
public sealed record SearchLimits(TimeSpan Budget, TimeSpan GroupBudget)
{
    public static readonly SearchLimits Default = new(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2));
}
