using Raval.App;
using Raval.App.Install;
using Raval.Core.Resources;

namespace Raval.Tests.Packaging;

public class PgConfigTests
{
    private static Dictionary<string, string> Tune(PgTuneInput i) => PgConfig.Tune(i).ToDictionary(kv => kv.Key, kv => kv.Value);

    private static long Mb(string unit) => unit.EndsWith("GB") ? long.Parse(unit[..^2]) * 1024 : long.Parse(unit[..^2]);

    private static HardwareInfo Machine(long ramMb, int cores) =>
        new("test", "test", cores, Math.Max(1, cores / 2), true, false, ramMb, ramMb / 2, 100_000, []);

    [Fact]
    public void Laptop_with_ai_on_windows()
    {
        var s = Tune(new PgTuneInput(8192, 4, "laptop", 12, AiEnabled: true, Windows: true, Port: 5433));
        Assert.Equal("'127.0.0.1'", s["listen_addresses"]);
        Assert.Equal("5433", s["port"]);
        Assert.Equal("50", s["max_connections"]);
        Assert.Equal("819MB", s["shared_buffers"]); // 10 % of RAM: the models and the application share the laptop
        Assert.Equal("0", s["effective_io_concurrency"]); // Windows has no posix_fadvise: PostgreSQL refuses anything else
        Assert.Equal("0", s["maintenance_io_concurrency"]);
        Assert.Equal("off", s["huge_pages"]);
        Assert.Equal("''", s["unix_socket_directories"]);
        Assert.Equal("'pg_stat_statements'", s["shared_preload_libraries"]);
        Assert.Equal("'scram-sha-256'", s["password_encryption"]);
        Assert.Equal("1GB", s["max_wal_size"]);
        Assert.Equal("1", s["max_parallel_workers_per_gather"]);
        Assert.Equal("0", s["log_parameter_max_length"]);
    }

    [Fact]
    public void Large_server_without_ai_on_linux()
    {
        var s = Tune(new PgTuneInput(64 * 1024, 32, "large", 50, AiEnabled: false, Windows: false, Port: 5432));
        Assert.Equal("16GB", s["shared_buffers"]); // 25 % capped at 16 GB
        Assert.Equal("200", s["effective_io_concurrency"]);
        Assert.Equal("try", s["huge_pages"]);
        Assert.False(s.ContainsKey("unix_socket_directories"));
        Assert.Equal("80", s["max_connections"]);
        Assert.Equal("2GB", s["maintenance_work_mem"]);
        Assert.Equal("8GB", s["max_wal_size"]);
        Assert.Equal("2", s["max_parallel_workers_per_gather"]);
    }

    [Theory]
    [InlineData(4096, 2)]
    [InlineData(8192, 4)]
    [InlineData(16384, 8)]
    [InlineData(32768, 16)]
    [InlineData(65536, 32)]
    [InlineData(262144, 64)]
    public void Every_profile_stays_inside_memory(long ramMb, int cores)
    {
        foreach (var ai in new[] { true, false })
        {
            var options = new RavalOptions();
            var profile = HardwareProfile.From(Machine(ramMb, cores), options);
            var s = Tune(new PgTuneInput(ramMb, cores, profile.Tier, profile.DbPoolSize, ai, true, 5432));
            var shared = Mb(s["shared_buffers"]);
            var cache = Mb(s["effective_cache_size"]);
            var work = Mb(s["work_mem"]);
            var maxConn = int.Parse(s["max_connections"]);
            Assert.InRange(shared, 128, 16 * 1024);
            Assert.True(shared <= ramMb * 0.25 + 1, $"shared_buffers {shared} MB of {ramMb} MB");
            Assert.True(cache >= shared * 2 && cache <= ramMb, $"effective_cache_size {cache}");
            Assert.InRange(work, 4, 64);
            Assert.True(maxConn >= profile.DbPoolSize + 30 && maxConn >= 50);
            // worst case of a busy server: every connection sorting with three work_mem nodes stays below the RAM
            Assert.True(shared + (long)maxConn * work * 3 <= ramMb, $"{shared} + {maxConn} x {work} x 3 > {ramMb}");
            if (ai) Assert.True(shared <= ramMb * 0.15 + 1, "with local models PostgreSQL leaves them memory");
        }
    }

    [Fact]
    public void Max_connections_follow_the_pool()
    {
        Assert.Equal(50, PgConfig.MaxConnections(12));
        Assert.Equal(110, PgConfig.MaxConnections(80));
    }

    [Theory]
    [InlineData(0, "1MB")]
    [InlineData(819, "819MB")]
    [InlineData(1024, "1GB")]
    [InlineData(1536, "1536MB")]
    [InlineData(16384, "16GB")]
    public void Memory_units(long mb, string expected) => Assert.Equal(expected, PgConfig.MemUnit(mb));

    [Fact]
    public void Includes_are_added_once_at_the_end()
    {
        var initdb = "# PostgreSQL configuration file\nshared_buffers = 128MB\nmax_connections = 100\n\n";
        var once = PgConfig.WithIncludes(initdb);
        var twice = PgConfig.WithIncludes(once);
        Assert.Equal(once, twice);
        var lines = once.Split('\n').Where(l => l.Length > 0).ToList();
        Assert.Equal(PgConfig.Includes[1], lines[^1]);
        Assert.Equal(PgConfig.Includes[0], lines[^2]);
        Assert.Single(lines, l => l == PgConfig.Includes[0]);
        Assert.Contains("max_connections = 100", once);
        // Windows line endings of an edited file are understood
        Assert.Equal(once, PgConfig.WithIncludes(once.Replace("\n", "\r\n")));
    }

    [Fact]
    public void Hba_accepts_this_machine_with_scram_only()
    {
        var rules = PgConfig.HbaConf().Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        Assert.Equal(3, rules.Count);
        Assert.All(rules, r => Assert.EndsWith("scram-sha-256", r));
        Assert.DoesNotContain(rules, r => r.Contains("trust") || r.Contains("0.0.0.0") || r.Contains("md5"));
        Assert.Contains(rules, r => r.Contains("127.0.0.1/32"));
        Assert.Contains(rules, r => r.Contains("::1/128"));
    }

    [Fact]
    public void Rendered_tuning_has_every_setting_once()
    {
        var input = new PgTuneInput(16384, 8, "small", 20, true, true, 5432);
        var settings = PgConfig.Tune(input);
        var text = PgConfig.RenderTuning(input, settings, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(settings.Count, settings.Select(s => s.Key).Distinct().Count());
        foreach (var (k, v) in settings) Assert.Contains($" = {v}", text.Split('\n').Single(l => l.StartsWith(k + " ")));
        Assert.Contains("16384 MB RAM", text);
    }
}
