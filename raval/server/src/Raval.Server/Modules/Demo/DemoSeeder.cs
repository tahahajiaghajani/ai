namespace Raval.Modules.Demo;

/// <summary>What <see cref="DemoSeeder.Run"/> builds.</summary>
public sealed record DemoSeedOptions(string Password = DemoSeeder.DefaultPassword, bool SampleCases = true);

/// <summary>What was built: counts for the CLI's report and the package manifest, and notes worth telling the operator.</summary>
public sealed record DemoSeedResult(int Users, int Workspaces, int Forms, int Processes, int Cases, int Records, int Documents,
    IReadOnlyList<string> Notes);

/// <summary>
/// The demo content (docs/spec/DEMO.md §4): the organisation «بانک نمونه», its people, roles and groups, and the
/// workspaces «منابع انسانی», «مدیریت پروژه» and «مدیریت اسناد و مکاتبات» with their forms, lists, libraries and fully
/// assigned processes, plus sample cases driven through the engine as the people themselves. Run by
/// <c>raval demo-package</c> (into a temporary database) and by the scenario tests; never by an HTTP endpoint.
/// </summary>
public static partial class DemoSeeder
{
    /// <summary>The password every demo account shares (also the demo administrator's, username «admin»).</summary>
    public const string DefaultPassword = "Raval-Demo-1405";
    public const string AdminUsername = "admin";

    /// <summary>Seeds the demo into the migrated, seeded database the services of <paramref name="root"/> use. Refuses
    /// (InvalidOperationException) when demo accounts already exist.</summary>
    public static Task<DemoSeedResult> Run(IServiceProvider root, DemoSeedOptions options, CancellationToken ct) =>
        RunCore(root, options, ct);

    // implemented by the seeder core (B1); the stub keeps the contract compiling until then
    private static partial Task<DemoSeedResult> RunCore(IServiceProvider root, DemoSeedOptions options, CancellationToken ct);
}
