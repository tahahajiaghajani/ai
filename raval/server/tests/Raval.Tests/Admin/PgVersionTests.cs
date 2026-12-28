using Raval.Modules.Admin;

namespace Raval.Tests.Admin;

/// <summary>Which PostgreSQL can restore a package: one of the package's own major version or newer, the server and its
/// pg_restore alike (<see cref="PgVersions"/>).</summary>
public class PgVersionTests
{
    [Theory]
    [InlineData("17.11 (Debian 17.11-1.pgdg120+1)", 17)]
    [InlineData("16.9", 16)]
    [InlineData("pg_restore (PostgreSQL) 16.15 (Ubuntu 16.15-0ubuntu0.24.04.1)", 16)]
    [InlineData("pg_restore (PostgreSQL) 17.2", 17)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void The_major_version_is_read_from_a_version_text(string? text, int? major) => Assert.Equal(major, PgVersions.Major(text));

    [Fact]
    public void A_package_of_a_newer_PostgreSQL_is_refused_naming_both()
    {
        var server = PgVersions.Refusal("17.11 (Debian 17.11-1.pgdg120+1)", 16, 16)!;
        Assert.Contains("PostgreSQL ۱۷", server);
        Assert.Contains("PostgreSQL ۱۶", server);
        Assert.Contains("نصب کنید", server);
        // the server is new enough, its pg_restore is not: db.pgBinDir
        var tools = PgVersions.Refusal("17.2", 17, 16)!;
        Assert.Contains("pg_restore", tools);
        Assert.Contains("db.pgBinDir", tools);
        // its own version or an older one, a package that names none, or versions that could not be asked: no refusal
        Assert.Null(PgVersions.Refusal("16.9", 16, 16));
        Assert.Null(PgVersions.Refusal("16.9", 17, 17));
        Assert.Null(PgVersions.Refusal(null, 16, 16));
        Assert.Null(PgVersions.Refusal("17.1", null, null));
    }

    [Fact]
    public void Pg_restores_refusal_of_a_newer_archive_is_said_in_Persian()
    {
        var said = PgVersions.Unreadable("pg_restore با کد 1 پایان یافت: pg_restore: error: unsupported version (1.16) in file header", 16)!;
        Assert.Contains("PostgreSQL ۱۶", said);
        Assert.Contains("تازه‌تری", said);
        Assert.Null(PgVersions.Unreadable("pg_restore: error: could not open input file", 16));
    }
}
