namespace Raval.Modules.Demo;

/// <summary>
/// One workspace of the demo (docs/spec/DEMO.md §4.4–§4.6), in its own file (DemoHr.cs, DemoPmo.cs, DemoEdms.cs) so its
/// owner edits nothing else. <see cref="DemoSeeder"/> finds every non-abstract implementation in the assembly (it needs a
/// public parameterless constructor), runs all <see cref="Seed"/> in <see cref="Order"/>, then — with
/// <see cref="DemoSeedOptions.SampleCases"/> — all <see cref="SeedCases"/> in the same order. The directory (§4.3) and the
/// settings (§4.2) exist before the first <see cref="Seed"/>.
/// </summary>
public interface IDemoWorkspace
{
    /// <summary>Run order: HR 10, PMO 20, EDMS 30 (a workspace whose forms another's lookups read runs first).</summary>
    int Order { get; }

    /// <summary>The workspace's key (hr, pmo, edms).</summary>
    string Key { get; }

    /// <summary>Builds the workspace: <see cref="DemoContext.CreateWorkspace"/>, its permissions (<see cref="DemoContext.Grant"/>),
    /// forms and lists (<see cref="DemoContext.CreateForm"/>), libraries, processes
    /// (<see cref="DemoContext.CreateProcess(string, string, string, Raval.Modules.Bpm.Model.SimpleModel, DemoProcessOptions?, CancellationToken)"/>)
    /// and the people's hints (<see cref="DemoContext.Hint"/>).</summary>
    Task Seed(DemoContext ctx, CancellationToken ct);

    /// <summary>The sample data (§4.7): records in the lists (<see cref="DemoContext.AddRecord"/>), documents
    /// (<see cref="DemoContext.UploadDocument"/>) and cases driven through the engine as the people themselves
    /// (<see cref="DemoContext.StartCase"/>, <see cref="DemoContext.CompleteTask"/>), each checked where it ends or waits
    /// (<see cref="DemoContext.ExpectEnded"/>, <see cref="DemoContext.ExpectWaiting"/>, <see cref="DemoContext.ExpectQueued"/>).</summary>
    Task SeedCases(DemoContext ctx, CancellationToken ct);
}
