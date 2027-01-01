using System.Globalization;
using Raval.Core.Persian;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Raval.App;

/// <summary>
/// The server's log: the console and a daily file in &lt;data&gt;\logs (raval-yyyyMMdd.log, 30 days, 100 MB each). Lines are
/// stamped with Tehran's clock (<see cref="TehranClock"/>; Serilog's own Timestamp is the machine's zone, which on a server
/// not patched since 1401 still moves its clocks every summer) and written through the invariant culture.
/// </summary>
internal static class ServerLog
{
    /// <param name="logsDir">The folder of the daily files; null: the console only (the web edition, where the console is the
    /// host's log and a file would go with the container).</param>
    public static LoggerConfiguration Configure(LoggerConfiguration cfg, string? logsDir)
    {
        Common(cfg);
        // the web edition has nothing under data protection's keys, so that they go with the container is no news at every start
        return logsDir is null ? cfg.MinimumLevel.Override("Microsoft.AspNetCore.DataProtection", LogEventLevel.Error) : cfg.WriteTo.File(Path.Combine(logsDir, "raval-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30,
            fileSizeLimitBytes: 100 * 1024 * 1024, rollOnFileSizeLimit: true, shared: true, formatProvider: CultureInfo.InvariantCulture,
            outputTemplate: "{TehranTime:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
    }

    private static void Common(LoggerConfiguration cfg) => cfg
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .Enrich.FromLogContext()
        .Enrich.With<TehranTime>()
        .WriteTo.Console(outputTemplate: "[{TehranTime:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}", formatProvider: CultureInfo.InvariantCulture);

    /// <summary>TehranTime: Tehran's wall clock at the event's instant, for the output templates.</summary>
    private sealed class TehranTime : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
            logEvent.AddPropertyIfAbsent(new LogEventProperty(nameof(TehranTime), new ScalarValue(TehranClock.ToTehran(logEvent.Timestamp.UtcDateTime))));
    }
}
