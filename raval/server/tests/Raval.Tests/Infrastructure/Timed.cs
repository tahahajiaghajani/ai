namespace Raval.Tests.Infrastructure;

/// <summary>
/// Tests that measure how soon the server answers under the load they make themselves: a probe beside a storm of
/// sign-ins, a search within its budget over hundreds of forms, a parse that stops early. Beside the rest of the suite
/// they would measure the machine too: the composer's readings keep every core of a shared CI runner busy for minutes,
/// and /api/health took 503 ms once in the storm (the bound is 500) with the code unchanged. They run one class at a
/// time, after every other collection, so their bounds stay as tight as what they test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Timed
{
    public const string Name = "timed: alone, after the others";
}
