using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Ai;
using Raval.Modules.Ai.Scheduling;
using Xunit.Abstractions;

namespace Raval.Tests.Ai;

/// <summary>
/// The AI peak of the load test in virtual time, on the real scheduler: 30 people at the assistant (2–6 s between an
/// answer and their next question, waiting as told after a refusal) and one client running six questions at once that
/// asks again the moment an answer ends, on a model with two slots (5.2 s an answer) and a queue limit of 15. Who gets
/// answers is decided by admission alone; it must be shared fairly.
/// </summary>
public class FairnessSimulationTests(ITestOutputHelper output)
{
    private sealed class Person(Guid id, bool greedy, double firstAsk)
    {
        public Guid Id { get; } = id;
        public bool Greedy { get; } = greedy;
        public double NextAsk = firstAsk;
        public ChatWork? Current;
        public int Answered;
        public int Refused;
    }

    [Fact]
    public async Task AnswersAreSharedFairlyAtAPeakWithAGreedyClient()
    {
        var exec = new GateExecutor();
        var time = new ManualTime();
        var s = new AiScheduler(exec, new FakeResources(), new AiMetrics(time), time, NullLogger<AiScheduler>.Instance)
        {
            Policy = new SchedulerPolicy { ReservedInteractiveSlots = 1, PerUserConcurrency = 2, MaxQueue = 15, MaxQueuePerUser = 20, MaxInteractiveWaitSeconds = 0, AgingSeconds = 60 },
        };
        s.SetTargets([new TargetSpec("t1", "p1", "provider", "chat", WorkKind.Chat, "m", 2, 0)]);
        var rng = new Random(7);
        var greedyId = Guid.NewGuid();
        var people = new List<Person>();
        for (var i = 0; i < 6; i++) people.Add(new Person(greedyId, true, i * 0.3));
        for (var i = 0; i < 30; i++) people.Add(new Person(Guid.NewGuid(), false, 2 + rng.NextDouble() * 20));
        var started = new Dictionary<long, double>();
        const double step = 0.25, service = 5.2, duration = 150;

        async Task Settle()
        {
            // the scheduler finishes and dispatches on the thread pool: wait until what it runs is what the executor holds
            for (var i = 0; i < 400 && (s.Running != exec.RunningCount || people.Any(p => p.Current is { IsFinished: false, State: WorkState.Running } c && !exec.IsRunning(c))); i++)
                await Task.Delay(2);
        }

        for (var t = 0.0; t < duration; t += step)
        {
            time.Advance(TimeSpan.FromSeconds(step));
            // answers that are ready end
            foreach (var p in people.Where(p => p.Current is { } c && exec.IsRunning(c)))
            {
                var c = p.Current!;
                if (!started.TryGetValue(c.Id, out var at)) started[c.Id] = at = t;
                if (t - at >= service) exec.Finish(c);
            }
            await Settle();
            // finished calls: answered, or pushed out of a full queue (busy, as a refusal)
            foreach (var p in people.Where(p => p.Current is { IsFinished: true }))
            {
                var c = p.Current!;
                p.Current = null;
                if (c.Outcome == WorkOutcome.Ok)
                {
                    p.Answered++;
                    p.NextAsk = t + (p.Greedy ? rng.NextDouble() * 0.2 : 2 + rng.NextDouble() * 4);
                }
                else
                {
                    p.Refused++;
                    var retry = c.Channel.Reader.Completion.Exception?.InnerException is AiBusyException b ? b.RetryAfterSeconds : 5;
                    p.NextAsk = t + Math.Min(retry, 45);
                }
            }
            // people whose time has come ask
            foreach (var p in people.Where(p => p.Current is null && p.NextAsk <= t))
            {
                var w = new ChatWork(new ChatRequest { Messages = [ChatMessage.User("q")] }, AiCapability.Chat, new AiCaller(p.Id, "assistant"), 2048,
                    TimeSpan.FromMinutes(10), visible: false, default) { Candidates = [new Candidate("t1", 0)] };
                try
                {
                    s.Enqueue(w);
                    p.Current = w;
                }
                catch (AiBusyException e)
                {
                    p.Refused++;
                    p.NextAsk = t + Math.Min(e.RetryAfterSeconds, 45);
                }
            }
            await Settle();
            if (Math.Abs(t % 1) < 1e-9) s.Tick();
        }
        s.Dispose();

        var polite = people.Where(p => !p.Greedy).Select(p => (double)p.Answered).ToList();
        var greedy = people.Where(p => p.Greedy).Sum(p => p.Answered);
        var jain = Math.Pow(polite.Sum(), 2) / (polite.Count * polite.Sum(x => x * x));
        var summary = $"answers per person min {polite.Min()} median {polite.Order().ElementAt(15)} max {polite.Max()}, greedy {greedy}, Jain {jain:0.00}, nobody {polite.Count(x => x == 0)}; "
            + $"total {polite.Sum() + greedy}; people {string.Join(" ", people.Where(p => !p.Greedy).Select(p => $"{p.Answered}/{p.Refused}"))}";
        output.WriteLine(summary);
        Assert.True(polite.Sum() + greedy >= 45, summary); // the model stayed busy
        Assert.True(jain >= 0.85, summary);
        Assert.True(polite.Count(x => x == 0) == 0, summary);
        Assert.True(greedy <= 2.5 * polite.Average(), summary);
    }
}
