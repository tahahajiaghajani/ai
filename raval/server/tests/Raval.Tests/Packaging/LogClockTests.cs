using System.Globalization;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Persian;
using Raval.Tests.Core;
using Serilog;
using Serilog.Events;
using Serilog.Parsing;

namespace Raval.Tests.Packaging;

/// <summary>
/// Logs and messages of the server and its commands show Tehran's clock in Gregorian with Latin digits, whatever the culture
/// of the process and the zone of the machine: a fa-IR culture (a Persian Windows) wrote the year of .NET's PersianCalendar
/// (1405-09-14 for 2026-12-05), and DateTime.Now the machine's zone (one not patched since 1401 still moves its clocks every
/// summer). Simulated with fa-IR and, on Unix, TZ=America/Los_Angeles.
/// </summary>
[Collection(SystemZones.Name)]
public class LogClockTests
{
    private static readonly DateTime Noon = new(2026, 12, 5, 8, 30, 0, DateTimeKind.Utc); // 12:00 in Tehran

    private static void InFaIrElsewhere(Action check)
    {
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        var tz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("fa-IR");
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TZ", "America/Los_Angeles");
                TimeZoneInfo.ClearCachedData();
            }
            check();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui);
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TZ", tz);
                TimeZoneInfo.ClearCachedData();
            }
        }
    }

    /// <summary>A stamp written now reads back (Gregorian) as Tehran's clock now, give or take a minute.</summary>
    private static void IsTehranNow(string stamp, string format)
    {
        var read = DateTime.ParseExact(stamp, format, CultureInfo.InvariantCulture);
        var now = TehranClock.ToTehran(DateTime.UtcNow);
        Assert.True(Math.Abs((now - read).TotalMinutes) < 1, $"{stamp} is not Tehran's clock now ({now.ToString("O", CultureInfo.InvariantCulture)})");
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "raval-log-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void FormatIsTehransWallClockInGregorian() => InFaIrElsewhere(() =>
    {
        Assert.Equal("2026-12-05 12:00:00", TehranClock.Format(Noon));
        Assert.Equal("2026-12-05 12:00:00", TehranClock.Format(Noon.ToLocalTime()));
        Assert.Equal("2026-12-05 12:00:00", TehranClock.Format(new DateTime(2026, 12, 5, 12, 0, 0))); // a Tehran wall time
        Assert.Equal("2021-06-17 00:00:00.000", TehranClock.Format(new DateTime(2021, 6, 16, 19, 30, 0, DateTimeKind.Utc), "yyyy-MM-dd HH:mm:ss.fff"));
        IsTehranNow(Backups.Stamp(), "yyyyMMdd-HHmmss");
    });

    [Fact]
    public void CertificateDatesAreTehranDaysInGregorian() => InFaIrElsewhere(() =>
    {
        // valid from 00:30 on 2026-12-02 to 00:30 on 2026-12-04 in Tehran
        var info = new CertInfo("CN=raval", "CN=raval", new DateTime(2026, 12, 1, 21, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 3, 21, 0, 0, DateTimeKind.Utc),
            "00", true, true, true, true, ["raval"], []);
        Assert.Contains("it expired on 2026-12-04", TlsCertificates.Problems(info, "raval", Noon));
        Assert.Contains("it expires on 2026-12-04 (2 days)", TlsCertificates.Problems(info, "raval", Noon.AddDays(-4)));
        Assert.Contains("it is not valid before 2026-12-02", TlsCertificates.Problems(info, "raval", Noon.AddDays(-5)));
    });

    [Fact]
    public void InstallLogLinesAreTehransClockNow() => InFaIrElsewhere(() =>
    {
        var dir = TempDir();
        try
        {
            using (var log = new InstallLog())
            {
                log.Open(Path.Combine(dir, "setup.log"), "header");
                log.Info("a line");
            }
            var line = File.ReadAllLines(Path.Combine(dir, "setup.log")).Single(l => l.EndsWith(" [INFO] a line", StringComparison.Ordinal));
            IsTehranNow(line[..19], "yyyy-MM-dd HH:mm:ss");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    });

    [Fact]
    public void ServerLogLinesAreTehransClockInGregorian() => InFaIrElsewhere(() =>
    {
        var dir = TempDir();
        try
        {
            using (var logger = ServerLog.Configure(new LoggerConfiguration(), dir).CreateLogger())
            {
                var template = new MessageTemplateParser().Parse("valid until {Until:yyyy-MM-dd}, {Share:0.0}%");
                // stamped as Serilog stamps events: the machine's time and offset (DateTimeOffset.Now)
                logger.ForContext("SourceContext", "test").Write(new LogEvent(new DateTimeOffset(Noon).ToLocalTime(), LogEventLevel.Warning, null, template,
                    [new LogEventProperty("Until", new ScalarValue(new DateTime(2026, 12, 3, 21, 0, 0, DateTimeKind.Utc))), new LogEventProperty("Share", new ScalarValue(12.5))]));
            }
            var lines = File.ReadAllLines(Directory.GetFiles(dir, "*.log").Single());
            Assert.Equal(["2026-12-05 12:00:00.000 [WRN] test: valid until 2026-12-03, 12.5%"], lines);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    });
}
