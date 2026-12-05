using Raval.Core.Data;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>A migration is the same file whatever line endings the checkout that built raval.exe had (Git for Windows
/// checks text files out with CRLF unless .gitattributes says otherwise).</summary>
public class MigratorTextTests
{
    [Fact]
    public void Migrations_are_read_with_LF_and_match_the_checksum_of_either_line_ending()
    {
        var all = Migrator.Embedded();
        Assert.NotEmpty(all);
        foreach (var m in all)
        {
            Assert.DoesNotContain('\r', m.Sql);
            Assert.Equal(Migrator.Hash(m.Sql), m.Checksum);
            Assert.True(m.Matches(Migrator.Hash(m.Sql.Replace("\n", "\r\n"))), m.Name);
            Assert.False(m.Matches(Migrator.Hash(m.Sql + "\n-- edited")), m.Name);
        }
    }
}

public class MigratorTests(TestDb db) : IClassFixture<TestDb>
{
    [DbFact]
    public async Task A_checksum_an_earlier_Windows_build_recorded_is_not_a_changed_file()
    {
        var first = Migrator.Embedded()[0];
        var messages = new List<string>();
        // recorded by an installation whose raval.exe embedded the file with CRLF line endings
        await db.Db.Exec("update core.migrations set checksum = @c where name = @n", new { c = Migrator.Hash(first.Sql.Replace("\n", "\r\n")), n = first.Name });
        Assert.Empty(await Migrator.MigrateAsync(db.Db.Source, messages.Add));
        Assert.DoesNotContain(messages, x => x.Contains("changed after it was applied", StringComparison.Ordinal));

        await db.Db.Exec("update core.migrations set checksum = 'edited' where name = @n", new { n = first.Name });
        Assert.Empty(await Migrator.MigrateAsync(db.Db.Source, messages.Add));
        Assert.Contains($"migration {first.Name} changed after it was applied (ignored; add a new file)", messages);
    }
}
