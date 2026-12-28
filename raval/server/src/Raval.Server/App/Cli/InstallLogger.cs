namespace Raval.App.Install;

/// <summary>Microsoft.Extensions.Logging on top of an <see cref="InstallLog"/> (for core code such as the Seeder).</summary>
internal sealed class InstallLogger(InstallLog log) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var message = formatter(state, exception) + (exception is null ? "" : " " + exception.Message);
        if (logLevel >= LogLevel.Warning) log.Warn(message);
        else log.Info(message);
    }
}
