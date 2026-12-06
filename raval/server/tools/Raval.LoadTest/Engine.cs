using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>Ids the seed created; scenarios read them from the state file.</summary>
public sealed class SeedState
{
    public Guid WorkspaceId { get; set; }
    public Guid FormId { get; set; }
    public string FormKey { get; set; } = "loanreq";
    public Guid ProcessId { get; set; }
    public Guid AiProcessId { get; set; }
    public Guid TimerProcessId { get; set; }
    public Guid LibraryId { get; set; }
    public Guid ReportId { get; set; }
    public Guid? RuleId { get; set; }
    public Guid ProviderId { get; set; }
    public Guid ApproversGroupId { get; set; }
    public List<SeedUser> Users { get; set; } = [];

    public static SeedState Load(string file) =>
        JsonSerializer.Deserialize<SeedState>(File.ReadAllText(file), RavalClient.JsonOpts) ?? throw new InvalidOperationException("empty state file");

    public void Save(string file) => File.WriteAllText(file, JsonSerializer.Serialize(this, new JsonSerializerOptions(RavalClient.JsonOpts) { WriteIndented = true }));
}

public sealed class SeedUser
{
    public Guid Id { get; set; }
    public string Username { get; set; } = "";
    public bool Approver { get; set; }
}

/// <summary>One simulated person: a browser (own connections, cookie, source address), a random stream, a deadline.</summary>
public sealed class VirtualUser(int index, SeedUser user, RavalClient client, int seed)
{
    public int Index { get; } = index;
    public SeedUser User { get; } = user;
    public RavalClient Client { get; } = client;
    public Random Rng { get; } = new(seed + index * 7919);
    public DateTime Deadline { get; set; } = DateTime.MaxValue;
    public bool Expired => DateTime.UtcNow >= Deadline;
    public bool SignedIn { get; set; }
    public LiveClient? Live { get; set; }
    public int Seq;
    /// <summary>Record ids this person saw in lists (to open one).</summary>
    public List<Guid> SeenRecords { get; } = [];
    public bool Chance(double p) => Rng.NextDouble() < p;
}

/// <summary>A group of virtual users doing the same loop for a time: ramp-up, duration, think time.</summary>
public sealed class Phase
{
    public required string Name { get; init; }
    public required IReadOnlyList<VirtualUser> Users { get; init; }
    public TimeSpan RampUp { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ThinkMin { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ThinkMax { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Runs once per user before the loop (sign-in).</summary>
    public Func<VirtualUser, CancellationToken, Task>? Start { get; init; }
    /// <summary>One iteration of the person's work (records its own requests).</summary>
    public required Func<VirtualUser, CancellationToken, Task> Iteration { get; init; }
    /// <summary>Extra time for requests in flight at the end before they are cancelled.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(20);
}

public static class LoadRunner
{
    /// <summary>Runs the phases at the same time (each with its own ramp-up from now); returns when all ended.</summary>
    public static async Task Run(IEnumerable<Phase> phases, Metrics m, CancellationToken stop)
    {
        var tasks = new List<Task>();
        foreach (var p in phases)
        {
            var phaseStart = DateTime.UtcNow;
            var deadline = phaseStart + p.Duration;
            for (var i = 0; i < p.Users.Count; i++)
            {
                var vu = p.Users[i];
                vu.Deadline = deadline;
                var delay = p.Users.Count <= 1 ? TimeSpan.Zero : p.RampUp * i / p.Users.Count;
                tasks.Add(RunUser(p, vu, delay, deadline, m, stop));
            }
        }
        await Task.WhenAll(tasks);
    }

    private static async Task RunUser(Phase p, VirtualUser vu, TimeSpan delay, DateTime deadline, Metrics m, CancellationToken stop)
    {
        using var hard = CancellationTokenSource.CreateLinkedTokenSource(stop);
        hard.CancelAfter(deadline - DateTime.UtcNow + p.Grace);
        var ct = hard.Token;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            if (p.Start is not null) await p.Start(vu, ct);
            while (!vu.Expired && !ct.IsCancellationRequested)
            {
                try { await p.Iteration(vu, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    m.Count("harness.iteration_exception");
                    m.Note($"{DateTime.UtcNow:HH:mm:ss} {p.Name} {vu.User.Username}: {e.GetType().Name} {e.Message}");
                }
                if (vu.Expired) break;
                var think = p.ThinkMin + (p.ThinkMax - p.ThinkMin) * vu.Rng.NextDouble();
                await Task.Delay(think, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Sleeps for a think time unless the person's time is over.</summary>
    public static async Task Think(VirtualUser vu, double minS, double maxS, CancellationToken ct)
    {
        if (vu.Expired) return;
        var s = minS + (maxS - minS) * vu.Rng.NextDouble();
        var left = vu.Deadline - DateTime.UtcNow;
        if (left <= TimeSpan.Zero) return;
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(s, left.TotalSeconds)), ct);
    }
}

public static class Json
{
    public static Guid? Guid(JsonNode? n) => n is not null && System.Guid.TryParse(n.ToString(), out var g) ? g : null;
    public static string? Str(JsonNode? n) => n?.ToString();
}
