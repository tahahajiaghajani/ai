using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Data;

namespace Raval.Tests.Infrastructure;

/// <summary>How a fixture's whole server (<see cref="TestApp"/> and the others like it) starts on the fixture's
/// database, and how it goes with it.</summary>
public static class FixtureServer
{
    /// <summary>Starts a fixture's server once its pool's first two connections are open (<see cref="PatientConnects.Warm"/>;
    /// the pool keeps two): the start migrates and seeds on them, and a slow first connect waits there instead of failing
    /// the start. The server's pool and its time to connect stay as they are.</summary>
    public static async Task StartPatiently(this WebApplication app)
    {
        await PatientConnects.Warm(app.Services.GetRequiredService<Db>(), 2);
        await app.StartAsync();
    }

    /// <summary>Stops and disposes the server if it was built, then drops the fixture's database if it was made and
    /// deletes the server's data folder, whatever failed before: a fixture whose setup failed leaves nothing behind.</summary>
    public static async Task End(WebApplication? app, TestDb database, RavalOptions? options)
    {
        try
        {
            if (app is not null)
                try { await app.StopAsync(); }
                finally { await app.DisposeAsync(); }
        }
        finally
        {
            await database.DisposeAsync();
            if (options is not null)
                try { Directory.Delete(options.DataDir, true); } catch { }
        }
    }
}
