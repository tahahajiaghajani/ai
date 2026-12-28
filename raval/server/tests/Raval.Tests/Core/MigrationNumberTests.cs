using Raval.Core.Data;

namespace Raval.Tests.Core;

/// <summary>
/// Migrations run in name order and are recorded by name, so two files with one number would both run, in an order the
/// rest of their names decides. Each workstream takes free numbers of its module's range (CLAUDE.md: core 00xx, forms
/// 01xx, bpm 02xx …) and a number is used once: a merge that brings a second file with a number already taken fails here.
/// </summary>
public class MigrationNumberTests
{
    [Fact]
    public void EveryMigrationHasANumberOfItsOwn()
    {
        var names = Migrator.Embedded().Select(m => m.Name).ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.Matches(@"^\d{4}_[a-z0-9_]+\.sql$", n));
        var shared = names.GroupBy(n => n[..4]).Where(g => g.Count() > 1).Select(g => string.Join(" و ", g)).ToList();
        Assert.True(shared.Count == 0, "migrations that share a number: " + string.Join("; ", shared));
    }
}
