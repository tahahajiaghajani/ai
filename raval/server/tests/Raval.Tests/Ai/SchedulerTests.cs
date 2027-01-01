using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Ai;
using Raval.Core.Resources;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Tests.Ai;

/// <summary>An executor whose calls finish when the test says so.</summary>
internal sealed class GateExecutor : IWorkExecutor
{
    private readonly ConcurrentDictionary<long, (TaskCompletionSource<ExecResult> Tcs, IReadOnlyList<WorkItem> Batch)> _gates = new();
    public ConcurrentQueue<(string Target, IReadOnlyList<WorkItem> Batch)> Started { get; } = new();
    public ConcurrentQueue<long> Cancelled { get; } = new();
    /// <summary>Result chosen when a call starts (null = wait for Finish/Fail).</summary>
    public Func<SchedTarget, IReadOnlyList<WorkItem>, ExecResult?>? Immediate { get; set; }

    public Task<ExecResult> Execute(SchedTarget target, IReadOnlyList<WorkItem> batch, CancellationToken ct)
    {
        Started.Enqueue((target.Id, batch));
        if (Immediate?.Invoke(target, batch) is { } r)
        {
            if (r.Status == ExecStatus.Ok) foreach (var i in batch) Deliver(i);
            return Task.FromResult(r);
        }
        var tcs = new TaskCompletionSource<ExecResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var i in batch) _gates[i.Id] = (tcs, batch);
        ct.Register(() =>
        {
            foreach (var i in batch) Cancelled.Enqueue(i.Id);
            tcs.TrySetResult(ExecResult.Cancelled);
        });
        return tcs.Task;
    }

    /// <summary>The executor's answer (the scheduler hands it to the caller when it ends the call).</summary>
    public static void Deliver(WorkItem i)
    {
        switch (i)
        {
            case ChatWork c: c.SetResult(new ChatResult("ok", 1, 1, "m", "p", TimeSpan.Zero, TimeSpan.Zero)); break;
            case EmbedWork e: e.SetResult(e.Texts.Select(_ => new float[] { 1 }).ToArray()); break;
            case RerankWork r: r.SetResult(r.Documents.Select(_ => 1.0).ToArray()); break;
        }
    }

    /// <summary>Ends the batch <paramref name="item"/> runs in (results for every merged call).</summary>
    public void Finish(WorkItem item, ExecResult? result = null)
    {
        if (!_gates.TryGetValue(item.Id, out var gate)) throw new InvalidOperationException($"item {item.Id} is not running");
        foreach (var i in gate.Batch) _gates.TryRemove(i.Id, out _);
        if (result is null || result.Status == ExecStatus.Ok) foreach (var i in gate.Batch) Deliver(i);
        gate.Tcs.TrySetResult(result ?? ExecResult.Ok());
    }

    public bool IsRunning(WorkItem item) => _gates.ContainsKey(item.Id);

    /// <summary>Calls running now (single calls: one per batch).</summary>
    public int RunningCount => _gates.Count;
}

public class SchedulerTests
{
    private readonly GateExecutor _exec = new();
    private readonly FakeResources _res = new();
    private readonly ManualTime _time = new();
    private readonly AiMetrics _metrics;
    private readonly AiScheduler _s;

    private readonly Xunit.Abstractions.ITestOutputHelper? _output;

    public SchedulerTests(Xunit.Abstractions.ITestOutputHelper output) : this() => _output = output;

    private SchedulerTests()
    {
        _metrics = new AiMetrics(_time);
        _s = new AiScheduler(_exec, _res, _metrics, _time, NullLogger<AiScheduler>.Instance);
        _s.Policy = new SchedulerPolicy { ReservedInteractiveSlots = 1, PerUserConcurrency = 2, MaxQueue = 100, MaxQueuePerUser = 50, MaxInteractiveWaitSeconds = 0, AgingSeconds = 60 };
    }

    private void Targets(params TargetSpec[] specs) => _s.SetTargets(specs);

    private static TargetSpec Target(string id = "t1", int capacity = 1, int group = 0, WorkKind kind = WorkKind.Chat, int batch = 1,
        Func<TargetAvailability>? availability = null, Action? wake = null) =>
        new(id, "p-" + id, "provider " + id, kind == WorkKind.Embed ? "embed" : "chat", kind, "model-" + id, capacity, group, batch)
        {
            Availability = availability ?? (() => TargetAvailability.Ready),
            Wake = wake,
        };

    private static readonly Guid[] Users = Enumerable.Range(1, 10).Select(i => new Guid($"00000000-0000-0000-0000-0000000000{i:D2}")).ToArray();

    private ChatWork Chat(int user, AiPriority priority = AiPriority.Interactive, long cost = 2048, string target = "t1", TimeSpan? timeout = null,
        CancellationToken ct = default, List<AiQueueStatus>? statuses = null, JsonObject? schema = null, params string[] fallback)
    {
        var w = new ChatWork(new ChatRequest { Messages = [ChatMessage.User("q")], JsonSchema = schema }, AiCapability.Chat, new AiCaller(Users[user], "test", priority), cost,
            timeout ?? TimeSpan.FromMinutes(5), visible: false, ct)
        {
            Candidates = [new Candidate(target, 0), .. fallback.Select((f, i) => new Candidate(f, i + 1))],
            OnStatus = statuses is null ? null : (_, st) => { lock (statuses) statuses.Add(st); },
        };
        return w;
    }

    private EmbedWork Embed(int user, int texts, AiPriority priority = AiPriority.Background, string target = "e1", TimeSpan? timeout = null, CancellationToken ct = default) =>
        new(Enumerable.Range(0, texts).Select(i => $"متن {user}-{i}").ToList(), new AiCaller(Users[user], "docs.embed", priority), texts * 10, timeout ?? TimeSpan.FromMinutes(5), ct)
        {
            Candidates = [new Candidate(target, 0)],
        };

    private async Task<List<WorkItem>> StartedItems(int count)
    {
        await Wait.Until(() => _exec.Started.Count >= count, what: $"{count} started");
        return _exec.Started.SelectMany(s => s.Batch).OrderBy(i => i.StartSeq).ToList();
    }

    private async Task Release(WorkItem item)
    {
        await Wait.Until(() => _exec.IsRunning(item), what: $"item {item.Id} running");
        _exec.Finish(item);
    }

    [Fact]
    public async Task PriorityClassesInOrder()
    {
        Targets(Target(capacity: 1));
        var blocker = Chat(0);
        _s.Enqueue(blocker);
        var bulk = Chat(1, AiPriority.Bulk);
        var background = Chat(2, AiPriority.Background);
        var standard = Chat(3, AiPriority.Standard);
        var interactive = Chat(4, AiPriority.Interactive);
        foreach (var w in new[] { bulk, background, standard, interactive }) _s.Enqueue(w);
        Assert.Equal(4, _s.Waiting);
        await Release(blocker);
        await Release(interactive);
        await Release(standard);
        await Release(background);
        await Release(bulk);
        var order = await StartedItems(5);
        Assert.Equal([blocker.Id, interactive.Id, standard.Id, background.Id, bulk.Id], order.Select(i => i.Id));
    }

    [Fact]
    public async Task AgingLetsALongWaitOvertakeAFreshHigherClass()
    {
        Targets(Target(capacity: 1));
        var blocker = Chat(0);
        _s.Enqueue(blocker);
        var background = Chat(1, AiPriority.Background);
        _s.Enqueue(background);
        // background's aged start = enqueue + 2 × 60 s; an interactive call arriving 3 minutes later comes after it
        _time.Advance(TimeSpan.FromMinutes(3));
        var interactive = Chat(2, AiPriority.Interactive);
        _s.Enqueue(interactive);
        await Release(blocker);
        var order = await StartedItems(2);
        Assert.Equal(background.Id, order[1].Id);
        await Release(background);
        await Release(interactive);

        // without the long wait the interactive call wins
        var blocker2 = Chat(0);
        _s.Enqueue(blocker2);
        await Wait.Until(() => _exec.IsRunning(blocker2));
        var bg2 = Chat(3, AiPriority.Background);
        _s.Enqueue(bg2);
        _time.Advance(TimeSpan.FromSeconds(30));
        var int2 = Chat(4, AiPriority.Interactive);
        _s.Enqueue(int2);
        await Release(blocker2);
        await Wait.Until(() => _exec.IsRunning(int2), what: "fresh interactive first");
        Assert.False(_exec.IsRunning(bg2));
        await Release(int2);
        await Release(bg2);
    }

    [Fact]
    public async Task FairShareBetweenPeopleInsideAClass()
    {
        Targets(Target(capacity: 1));
        var blocker = Chat(9);
        _s.Enqueue(blocker);
        var a = Enumerable.Range(0, 4).Select(_ => Chat(1)).ToList();
        var b = Enumerable.Range(0, 2).Select(_ => Chat(2)).ToList();
        foreach (var w in a) _s.Enqueue(w);
        foreach (var w in b) _s.Enqueue(w);
        await Release(blocker);
        for (var i = 1; i <= 6; i++)
        {
            var started = await StartedItems(i + 1);
            await Release(started[i]);
        }
        var order = (await StartedItems(7)).Skip(1).Select(i => i.Id).ToList();
        // person B's two calls are not stuck behind person A's backlog
        Assert.Equal([a[0].Id, b[0].Id, a[1].Id, b[1].Id, a[2].Id, a[3].Id], order);
    }

    [Fact]
    public async Task TokenWeightedShareGivesLightCallsMoreTurns()
    {
        Targets(Target(capacity: 1));
        var blocker = Chat(9);
        _s.Enqueue(blocker);
        var heavy = Enumerable.Range(0, 3).Select(_ => Chat(1, cost: 4096)).ToList();
        var light = Enumerable.Range(0, 4).Select(_ => Chat(2, cost: 1024)).ToList();
        foreach (var w in heavy.Concat(light)) _s.Enqueue(w);
        await Release(blocker);
        for (var i = 1; i <= 7; i++)
        {
            var started = await StartedItems(i + 1);
            await Release(started[i]);
        }
        var order = (await StartedItems(8)).Skip(1).ToList();
        // within the first heavy call's time the light flow sends ~ its quantum's worth of calls
        var firstHeavy = order.FindIndex(w => heavy.Contains(w));
        var lightBeforeSecondHeavy = order.Take(order.FindIndex(firstHeavy + 1, w => heavy.Contains(w))).Count(w => light.Contains(w));
        Assert.True(lightBeforeSecondHeavy >= 2, $"light calls before the second heavy call: {lightBeforeSecondHeavy}");
    }

    [Fact]
    public async Task ReservedSlotKeepsRoomForInteractive()
    {
        Targets(Target(capacity: 2));
        var bg = Enumerable.Range(1, 3).Select(u => Chat(u, AiPriority.Background)).ToList();
        foreach (var w in bg) _s.Enqueue(w);
        await StartedItems(1);
        await Task.Delay(50);
        Assert.Single(_exec.Started); // the second slot stays free for interactive work
        var person = Chat(5, AiPriority.Interactive);
        _s.Enqueue(person);
        await Wait.Until(() => _exec.IsRunning(person), what: "interactive in the reserved slot");
        Assert.Equal(2, _s.Running);
        _s.Dispose();
    }

    [Fact]
    public async Task PerPersonConcurrencyLimit()
    {
        Targets(Target(capacity: 4));
        var mine = Enumerable.Range(0, 3).Select(_ => Chat(1)).ToList();
        foreach (var w in mine) _s.Enqueue(w);
        await StartedItems(2);
        await Task.Delay(50);
        Assert.Equal(2, _s.Running);
        Assert.Equal(1, _s.Waiting);
        var other = Chat(2);
        _s.Enqueue(other);
        await Wait.Until(() => _exec.IsRunning(other), what: "other person runs beside");
        await Release(mine[0]);
        await Wait.Until(() => _exec.IsRunning(mine[2]), what: "third call after the first ended");
        _s.Dispose();
    }

    [Fact]
    public async Task PersonsBackgroundWorkDoesNotHoldUpWhatTheyWaitForOnScreen()
    {
        Targets(Target(capacity: 8));
        // two document summaries of person 1 run under their name
        var summaries = Enumerable.Range(0, 2).Select(_ => Chat(1, AiPriority.Background)).ToList();
        foreach (var w in summaries) _s.Enqueue(w);
        await StartedItems(2);
        var ask = Chat(1);
        _s.Enqueue(ask);
        await Wait.Until(() => _exec.IsRunning(ask), what: "the person's interactive call runs beside their background work");
        var ask2 = Chat(1);
        _s.Enqueue(ask2);
        await Wait.Until(() => _exec.IsRunning(ask2), what: "second interactive call");
        // their own interactive calls do count: a third waits for one of them, and its status says so
        var statuses = new List<AiQueueStatus>();
        var ask3 = Chat(1, statuses: statuses);
        _s.Enqueue(ask3);
        await Task.Delay(50);
        Assert.False(_exec.IsRunning(ask3));
        lock (statuses) Assert.True(statuses.Last().EstimatedWaitSeconds > 0, "a call held by the person's limit is not 'soon'");
        // and so does everything of a higher class for their next background call
        var summary3 = Chat(1, AiPriority.Background);
        _s.Enqueue(summary3);
        await Task.Delay(50);
        Assert.False(_exec.IsRunning(summary3));
        // other people are not affected
        var other = Chat(2);
        _s.Enqueue(other);
        await Wait.Until(() => _exec.IsRunning(other), what: "another person");
        await Release(ask);
        await Wait.Until(() => _exec.IsRunning(ask3), what: "third interactive call after the first ended");
        _s.Dispose();
    }

    [Fact]
    public async Task WaitEstimateKnowsTheReservedSlot()
    {
        Targets(Target(capacity: 2));
        var running = Chat(1, AiPriority.Background);
        _s.Enqueue(running);
        await StartedItems(1);
        // one slot is free, but it is kept for interactive work: a background call is not "soon"
        var statuses = new List<AiQueueStatus>();
        _s.Enqueue(Chat(2, AiPriority.Background, statuses: statuses));
        lock (statuses) Assert.True(statuses.Last().EstimatedWaitSeconds > 0);
        _s.Dispose();
    }

    [Fact]
    public async Task FullQueueIsBusyWithRetryAfter()
    {
        _s.Policy = _s.Policy with { MaxQueue = 2, MaxQueuePerUser = 50 };
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        _s.Enqueue(Chat(1));
        _s.Enqueue(Chat(2));
        var e = Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(3)));
        Assert.InRange(e.RetryAfterSeconds, 3, 600);

        _s.Policy = _s.Policy with { MaxQueue = 100, MaxQueuePerUser = 1 };
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(1)));

        // an interactive call that would wait longer than allowed is refused at once
        _s.Policy = _s.Policy with { MaxQueuePerUser = 50, MaxInteractiveWaitSeconds = 5 };
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(4)));
        _s.Dispose();
    }

    private static async Task<AiBusyException> Refusal(ChatWork w) =>
        await Assert.ThrowsAsync<AiBusyException>(async () => { await foreach (var _ in w.Reader.ReadAllAsync()) { } });

    [Fact]
    public async Task AFullQueueMakesRoomForSomeoneWithNothingWaitingByDroppingFromTheLongestFlow()
    {
        _s.Policy = _s.Policy with { MaxQueue = 6, PerUserConcurrency = 1 };
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        // one person runs four questions at once, two others one each: the queue is full
        var greedy = Enumerable.Range(0, 4).Select(_ => Chat(1)).ToList();
        foreach (var w in greedy) _s.Enqueue(w);
        var two = Chat(2);
        var three = Chat(3);
        _s.Enqueue(two);
        _s.Enqueue(three);
        Assert.Equal(6, _s.Waiting);
        // someone with nothing waiting gets in: the newest call of the person holding the most places makes room
        var newcomer = Chat(4);
        _s.Enqueue(newcomer);
        Assert.Equal(6, _s.Waiting);
        Assert.False(newcomer.IsFinished);
        Assert.True(greedy[3].IsFinished);
        Assert.Equal(WorkOutcome.Rejected, greedy[3].Outcome);
        Assert.InRange((await Refusal(greedy[3])).RetryAfterSeconds, 3, 600);
        Assert.All(greedy.Take(3).Concat([two, three]), w => Assert.False(w.IsFinished));
        // the person still holding three places loses the next one to another newcomer
        var other = Chat(5);
        _s.Enqueue(other);
        Assert.True(greedy[2].IsFinished);
        Assert.False(other.IsFinished);
        // now nobody holds clearly more places than a person already waiting: their second call is refused
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(2)));
        Assert.Equal(6, _s.Waiting);
        _s.Dispose();
    }

    [Fact]
    public async Task AFullQueueGivesAPlaceToSomeoneNotServedLatelyOverPeopleServedAgainAndAgain()
    {
        _s.Policy = _s.Policy with { MaxQueue = 3, PerUserConcurrency = 1 };
        Targets(Target(capacity: 1));
        // persons 1-3 asked and were answered three times each in the last minutes
        _exec.Immediate = (_, _) => ExecResult.Ok();
        for (var round = 0; round < 3; round++)
            for (var p = 1; p <= 3; p++)
            {
                var w = Chat(p);
                _s.Enqueue(w);
                await Wait.Until(() => w.IsFinished, what: "answered");
                _time.Advance(TimeSpan.FromSeconds(5));
            }
        _exec.Immediate = null;
        _s.Enqueue(Chat(0));
        await Wait.Until(() => _s.Running == 1, what: "the model is busy");
        // they ask again at once and fill the queue; then someone who was not served lately comes
        var cycling = Enumerable.Range(1, 3).Select(p => Chat(p)).ToList();
        foreach (var w in cycling) _s.Enqueue(w);
        var late = Chat(4);
        _s.Enqueue(late);
        Assert.False(late.IsFinished);
        Assert.Single(cycling, w => w.IsFinished && w.Outcome == WorkOutcome.Rejected);
        Assert.Equal(3, _s.Waiting);
        // between people served about as often, nobody is pushed out: the full queue refuses the newcomer
        var again = cycling.First(w => w.IsFinished);
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(Array.IndexOf(Users, again.Caller.UserId!.Value))));
        _s.Dispose();
    }

    [Fact]
    public async Task AFullQueueGivesWayToHigherClassesBeforeRefusingThem()
    {
        _s.Policy = _s.Policy with { MaxQueue = 2 };
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        var summaries = new[] { Chat(1, AiPriority.Background), Chat(1, AiPriority.Background) };
        foreach (var w in summaries) _s.Enqueue(w);
        // a person at the assistant is not refused because document summaries fill the queue
        var ask = Chat(2);
        _s.Enqueue(ask);
        Assert.False(ask.IsFinished);
        Assert.True(summaries[1].IsFinished);
        Assert.Equal(WorkOutcome.Rejected, summaries[1].Outcome);
        _s.Dispose();
    }

    [Fact]
    public async Task ALowerClassCallThatAgedToTheFrontIsNotDroppedForANewcomer()
    {
        _s.Policy = _s.Policy with { MaxQueue = 2, PerUserConcurrency = 1 };
        Targets(Target(capacity: 1));
        var blocker = Chat(0);
        _s.Enqueue(blocker);
        await Wait.Until(() => _exec.IsRunning(blocker), what: "the model is busy");
        // a case's AI task (Background) has waited five minutes: aged by 2 × 60 s it is ahead of any interactive call that
        // came less than three minutes after it — the next call this model serves
        var task = Chat(1, AiPriority.Background, timeout: TimeSpan.FromMinutes(30));
        _s.Enqueue(task);
        _time.Advance(TimeSpan.FromMinutes(5));
        var ask = Chat(2);
        _s.Enqueue(ask);
        // a newcomer finds the queue full: the call next in line is not thrown out for it (nor is the person who holds no
        // more than the newcomer), so the newcomer is refused
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(3)));
        Assert.False(task.IsFinished);
        Assert.False(ask.IsFinished);
        _exec.Finish(blocker);
        await Wait.Until(() => _exec.IsRunning(task), what: "the aged call is served next");
        _s.Dispose();
    }

    [Fact]
    public async Task UnderAQueueThatStaysFullAProcessAiTaskStillGetsServed()
    {
        // peak hour: twelve people keep the chat model's queue full (each asks again 2-5 s after an answer, 6 s an answer on
        // two slots); a process AI task (Background) asks again after each refusal's Retry-After, at least 30 s, as the AI
        // task job does. Once it is in the queue, aging must bring it to the front instead of the next person pushing it out
        _s.Policy = _s.Policy with { MaxQueue = 6, PerUserConcurrency = 1, ReservedInteractiveSlots = 0 };
        Targets(Target(capacity: 2));
        var rng = new Random(3);
        ChatWork Ask(Guid who, AiPriority priority) =>
            new(new ChatRequest { Messages = [ChatMessage.User("q")] }, AiCapability.Chat, new AiCaller(who, "assistant", priority), 2048,
                TimeSpan.FromMinutes(30), visible: false, default) { Candidates = [new Candidate("t1", 0)] };
        var people = Enumerable.Range(0, 12).Select(_ => (Id: Guid.NewGuid(), Next: rng.NextDouble() * 5, Current: (ChatWork?)null)).ToList();
        var owner = Guid.NewGuid();
        ChatWork? task = null;
        double taskNext = 20; // the people fill the queue first
        int tries = 0, admitted = 0, pushedOut = 0, answered = 0;
        var started = new Dictionary<long, double>();
        var t = 0.0;
        for (; t < 900 && task is not { Outcome: WorkOutcome.Ok }; t += 0.5)
        {
            _time.Advance(TimeSpan.FromSeconds(0.5));
            foreach (var w in _exec.Started.SelectMany(s => s.Batch).Where(_exec.IsRunning).ToList())
            {
                if (!started.TryGetValue(w.Id, out var at)) started[w.Id] = at = t;
                if (t - at < 6) continue;
                _exec.Finish(w);
                answered++;
            }
            await Task.Delay(5);
            for (var i = 0; i < people.Count; i++)
            {
                var p = people[i];
                if (p.Current is { IsFinished: true }) p = p with { Current = null, Next = t + 2 + rng.NextDouble() * 3 };
                if (p.Current is null && p.Next <= t)
                {
                    var w = Ask(p.Id, AiPriority.Interactive);
                    try { _s.Enqueue(w); p = p with { Current = w }; }
                    catch (AiBusyException e) { p = p with { Next = t + Math.Min(e.RetryAfterSeconds, 20) }; }
                }
                people[i] = p;
            }
            if (task is { IsFinished: true, Outcome: not WorkOutcome.Ok })
            {
                pushedOut++;
                task = null;
                taskNext = t + 30;
            }
            if (task is null && taskNext <= t)
            {
                var w = Ask(owner, AiPriority.Background);
                tries++;
                try
                {
                    _s.Enqueue(w);
                    task = w;
                    admitted++;
                }
                catch (AiBusyException e) { taskNext = t + Math.Max(30, e.RetryAfterSeconds); }
            }
            await Task.Delay(5);
            if (Math.Abs(t % 1) < 1e-9) _s.Tick();
        }
        _output?.WriteLine($"{t:0} s: {answered} answers to people; the AI task asked {tries} times, got into the queue {admitted} times, pushed out {pushedOut} times, served: {task is { Outcome: WorkOutcome.Ok }}");
        _s.Dispose();
        Assert.Equal(WorkOutcome.Ok, task?.Outcome);
        Assert.Equal(0, pushedOut);
        Assert.True(answered >= t / 6, $"{answered} answers in {t:0} s");
    }

    [Fact]
    public async Task SystemWorkUnderAPersonsNameAndOtherModelsDoNotCostThemTheirPlaceAtAFullQueue()
    {
        _s.Policy = _s.Policy with { MaxQueue = 100, PerUserConcurrency = 1 };
        Targets(Target("t1", capacity: 1), Target("e1", capacity: 4, kind: WorkKind.Embed));
        // person 1 uploaded a long document: its 32 embedding parts ran on the embedding model under their name, and the
        // summary of another of their documents ran on the chat model (system work, never charged to them)
        _exec.Immediate = (_, _) => ExecResult.Ok();
        var work = Enumerable.Range(0, 32).Select(_ => (WorkItem)Embed(1, 1)).Append(Chat(1, AiPriority.Background)).ToList();
        foreach (var w in work) _s.Enqueue(w);
        await Wait.Until(() => work.All(w => w.IsFinished), what: "upload embedded and summarised");
        Assert.All(work, w => Assert.Equal(WorkOutcome.Ok, w.Outcome));
        _exec.Immediate = null;
        _s.Policy = _s.Policy with { MaxQueue = 3 };
        // the chat model is busy; person 2 runs three questions at once and fills its queue
        _s.Enqueue(Chat(0));
        await Wait.Until(() => _s.Running == 1, what: "the chat model is busy");
        var greedy = Enumerable.Range(0, 3).Select(_ => Chat(2)).ToList();
        foreach (var w in greedy) _s.Enqueue(w);
        // person 3 (nothing waiting, never answered) gets a place: person 2's newest call makes room
        var three = Chat(3);
        _s.Enqueue(three);
        Assert.False(three.IsFinished);
        Assert.True(greedy[2].IsFinished);
        // person 1 asked the chat model nothing either: they get a place the same way, while person 2 still holds two
        var one = Chat(1);
        _s.Enqueue(one);
        Assert.False(one.IsFinished);
        Assert.True(greedy[1].IsFinished);
        Assert.Equal(3, _s.Waiting);
        _s.Dispose();
    }

    [Fact]
    public async Task AFullChatQueueDoesNotRefuseCallsForAnIdleEmbeddingModel()
    {
        _s.Policy = _s.Policy with { MaxQueue = 3 };
        Targets(Target("t1", capacity: 1), Target("e1", capacity: 2, kind: WorkKind.Embed, batch: 32));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        for (var i = 1; i <= 3; i++) _s.Enqueue(Chat(i));
        // the chat model's queue is full …
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(4)));
        // … but a document search embeds its query on the idle embedding model at once
        var search = Embed(5, 1, AiPriority.Interactive);
        _s.Enqueue(search);
        await Wait.Until(() => _exec.IsRunning(search), what: "the query embedding runs");
        // and ingestion's embeddings wait in the embedding model's own queue
        _s.Enqueue(Embed(6, 32));
        _s.Dispose();
    }

    [Fact]
    public async Task APersonsQueueLimitCountsWhatTheyAskNotTheSystemWorkUnderTheirName()
    {
        _s.Policy = _s.Policy with { MaxQueuePerUser = 2 };
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        // the summaries of five documents they uploaded wait under their name: none is refused for their limit …
        for (var i = 0; i < 5; i++) _s.Enqueue(Chat(1, AiPriority.Background));
        // … and they do not use up the room for the person's own questions
        _s.Enqueue(Chat(1));
        _s.Enqueue(Chat(1, AiPriority.Standard));
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(1)));
        Assert.Equal(7, _s.Waiting);
        _s.Dispose();
    }

    [Fact]
    public async Task CancellingAWaitingCallRemovesIt()
    {
        Targets(Target(capacity: 1));
        var blocker = Chat(0);
        _s.Enqueue(blocker);
        using var cts = new CancellationTokenSource();
        var waiting = Chat(1, ct: cts.Token);
        _s.Enqueue(waiting);
        Assert.Equal(1, _s.Waiting);
        cts.Cancel();
        await Wait.Until(() => waiting.IsFinished, what: "waiting call finished");
        Assert.Equal(0, _s.Waiting);
        Assert.Equal(WorkOutcome.Cancelled, waiting.Outcome);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in waiting.Reader.ReadAllAsync()) { } });
        await Release(blocker);
        await Task.Delay(50);
        Assert.Single(_exec.Started); // never dispatched
    }

    [Fact]
    public async Task CancellingARunningCallAbortsIt()
    {
        Targets(Target(capacity: 1));
        using var cts = new CancellationTokenSource();
        var running = Chat(1, ct: cts.Token);
        _s.Enqueue(running);
        await Wait.Until(() => _exec.IsRunning(running));
        cts.Cancel();
        await Wait.Until(() => running.IsFinished, what: "running call finished");
        Assert.Contains(running.Id, _exec.Cancelled);
        Assert.Equal(WorkOutcome.Cancelled, running.Outcome);
        Assert.Equal(0, _s.Running);
    }

    [Fact]
    public async Task AProvidersConcurrentRequestsAreSharedByItsModels()
    {
        // one GPU server hosts the chat and the embedding model; the administrator allows it two requests at once
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target("chat", capacity: 2) with { ProviderId = "gpu", ProviderCapacity = 2 },
            Target("emb", capacity: 2, kind: WorkKind.Embed) with { ProviderId = "gpu", ProviderCapacity = 2 });
        var calls = new List<WorkItem>();
        for (var i = 0; i < 4; i++)
        {
            calls.Add(Chat(i, target: "chat"));
            calls.Add(Embed(i + 4, 1, AiPriority.Interactive, target: "emb"));
        }
        foreach (var w in calls)
        {
            _s.Enqueue(w);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }
        await Task.Delay(100);
        Assert.Equal(2, _exec.RunningCount);
        // as calls end, the oldest waiting call of either model takes the slot; never more than two run
        var most = 0;
        while (calls.Any(w => !w.IsFinished))
        {
            await Wait.Until(() => calls.Any(_exec.IsRunning), what: "a call runs");
            most = Math.Max(most, _exec.RunningCount);
            _exec.Finish(calls.First(_exec.IsRunning));
            await Task.Delay(20);
        }
        Assert.Equal(2, most);
        Assert.All(calls, w => Assert.Equal(WorkOutcome.Ok, w.Outcome));
        // both models were served from the shared slots: the short embeddings did not wait for the whole chat queue
        var lastChat = calls.OfType<ChatWork>().Max(w => w.StartSeq);
        Assert.All(calls.OfType<EmbedWork>(), e => Assert.True(e.StartSeq < lastChat));
        _s.Dispose();
    }

    [Fact]
    public async Task AShortQueryEmbeddingTakesTheProvidersNextSlotAheadOfItsChatQueue()
    {
        // one server, two requests at once, thirty people at the assistant: a document search's query embedding (tens of
        // milliseconds) waits for the next free slot, not for the whole chat queue (minutes)
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target("chat", capacity: 2) with { ProviderId = "gpu", ProviderCapacity = 2 },
            Target("emb", capacity: 2, kind: WorkKind.Embed) with { ProviderId = "gpu", ProviderCapacity = 2 });
        var chats = Enumerable.Range(0, 12).Select(i => Chat(i % 10, target: "chat")).ToList();
        foreach (var w in chats)
        {
            _s.Enqueue(w);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        await StartedItems(2);
        var search = Embed(9, 1, AiPriority.Interactive, target: "emb");
        _s.Enqueue(search);
        _exec.Finish(chats[0]);
        await Wait.Until(() => _exec.IsRunning(search), what: "the query embedding takes the freed slot");
        Assert.Equal(1, chats.Count(_exec.IsRunning));
        // background embeddings (re-indexing) do not jump ahead of the people at the assistant
        var reindex = Embed(8, 32, AiPriority.Background, target: "emb");
        _s.Enqueue(reindex);
        _exec.Finish(search);
        await Wait.Until(() => chats.Count(_exec.IsRunning) == 2, what: "the next chat takes the slot");
        Assert.False(_exec.IsRunning(reindex));
        _s.Dispose();
    }

    [Fact]
    public async Task TheWaitEstimateOfAModelCountsTheOtherModelsOfItsProvider()
    {
        // one server hosts the large and the normal chat model and takes two requests at once; the large model has ten calls
        // waiting behind the two it runs
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target("large", capacity: 2) with { ProviderId = "gpu", ProviderCapacity = 2 },
            Target("chat", capacity: 2) with { ProviderId = "gpu", ProviderCapacity = 2 });
        var large = Enumerable.Range(0, 12).Select(i => Chat(i % 10, target: "large")).ToList();
        foreach (var w in large)
        {
            _s.Enqueue(w);
            _time.Advance(TimeSpan.FromMilliseconds(10));
        }
        await Wait.Until(() => _exec.RunningCount == 2, what: "the provider is busy");
        // a call of the normal model waits for the provider's slots behind those ten: it is told so, not "position 1, 0 s"
        var statuses = new List<AiQueueStatus>();
        var waiting = Chat(9, target: "chat", statuses: statuses);
        _s.Enqueue(waiting);
        lock (statuses) Assert.True(statuses.Last().EstimatedWaitSeconds >= 60, $"told {statuses.Last()}");
        // a person who may wait 30 s at most is refused at once (and goes the non-AI way), with a Retry-After that fits
        _s.Policy = _s.Policy with { MaxInteractiveWaitSeconds = 30 };
        var e = Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(8, target: "chat")));
        Assert.True(e.RetryAfterSeconds >= 60, $"Retry-After {e.RetryAfterSeconds}");
        // the estimate is right: the ten calls of the large model run first
        var before = 0;
        while (!_exec.IsRunning(waiting))
        {
            _exec.Finish(large.First(_exec.IsRunning));
            await Wait.Until(() => _exec.RunningCount == 2, what: "the next call takes the slot");
            if (!_exec.IsRunning(waiting)) before++;
        }
        Assert.InRange(before, 9, 10);
        _s.Dispose();
    }

    [Fact]
    public async Task AProviderServingFewerThanItsSlotsIsNotHammeredWithRetries()
    {
        // the provider was registered with two slots but serves one call at a time now: a second call gets 429 with
        // Retry-After 4 s at once (a shared gateway, a cloud rate limit)
        Targets(Target(capacity: 2));
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        var refused = 0;
        _exec.Immediate = (_, _) =>
        {
            if (_exec.RunningCount == 0) return null; // accepted: runs until the test finishes it
            Interlocked.Increment(ref refused);
            return ExecResult.Retry(new AiBusyException(4, "سرویس مدل اکنون شلوغ است؛ کمی بعد دوباره تلاش کنید."), TimeSpan.FromSeconds(4));
        };
        var calls = Enumerable.Range(0, 15).Select(i => Chat(i % 10, timeout: TimeSpan.FromMinutes(10))).ToList();
        foreach (var w in calls) _s.Enqueue(w);
        var answered = 0;
        var runningSince = new Dictionary<long, int>();
        for (var second = 0; second < 150 && answered < calls.Count; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            foreach (var w in calls.Where(_exec.IsRunning).ToList())
            {
                runningSince.TryAdd(w.Id, second);
                if (second - runningSince[w.Id] < 3) continue; // 3 s an answer (shorter than the limiter's cooldown)
                _exec.Finish(w);
                answered++;
            }
            await Task.Delay(20);
            _s.Tick();
            await Task.Delay(20);
        }
        _output?.WriteLine($"{answered} answered, {calls.Count(w => w.Outcome == WorkOutcome.Error)} failed, provider refused {refused} calls");
        Assert.Equal(calls.Count, answered);
        // nobody's accepted call failed for "too many attempts", and the provider heard about one refused call per answer at most
        Assert.All(calls, w => Assert.Equal(WorkOutcome.Ok, w.Outcome));
        Assert.True(refused <= answered, $"{refused} refused calls for {answered} answers");
        _s.Dispose();
    }

    private static ExecResult TooMany(int seconds) =>
        ExecResult.Retry(new AiBusyException(seconds, "سرویس مدل اکنون شلوغ است؛ کمی بعد دوباره تلاش کنید."), TimeSpan.FromSeconds(seconds));

    /// <summary>Moves virtual time on second by second, with the scheduler's tick, until <paramref name="done"/> or the time is up.</summary>
    private async Task Seconds(int seconds, Func<bool>? done = null)
    {
        for (var i = 0; i < seconds && done?.Invoke() != true; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _s.Tick();
            await Task.Delay(15);
        }
        await Task.Delay(50);
    }

    [Fact]
    public async Task AProviderThatRefusesEverythingIsProbedOncePerPauseNotSentTheWholeQueue()
    {
        // a cloud provider whose rate-limit window is used up refuses every request with 429 and Retry-After 30 s
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target(capacity: 2));
        var calls = Enumerable.Range(0, 10).Select(i => Chat(i)).ToList();
        foreach (var w in calls) _s.Enqueue(w);
        await Wait.Until(() => _exec.RunningCount == 2, what: "two calls sent");
        _exec.Immediate = (_, _) => TooMany(30);
        _time.Advance(TimeSpan.FromSeconds(1));
        foreach (var w in calls.Where(_exec.IsRunning).ToList()) _exec.Finish(w, TooMany(30));
        await Task.Delay(200);
        _s.Tick();
        await Task.Delay(100);
        // nothing else runs on the provider: none of the eight waiting calls is sent into the refusal, and they are told so
        Assert.Equal(2, _exec.Started.Count);
        Assert.All(_s.Snapshot().Items, i => Assert.True(i.Eta >= 29, $"call {i.Id} told {i.Eta} s"));
        // two minutes of refusals: one probe each time the pause is over (30 s, then doubled), never a wave of waiting calls
        await Seconds(120);
        _output?.WriteLine($"requests in the 2 minutes the provider refused everything: {_exec.Started.Count}");
        Assert.InRange(_exec.Started.Count, 3, 4);
        // the provider takes calls again: a probe, then the limit grows back and every call is answered
        _exec.Immediate = (_, _) => ExecResult.Ok();
        await Seconds(240, () => calls.All(w => w.IsFinished));
        Assert.All(calls, w => Assert.Equal(WorkOutcome.Ok, w.Outcome));
        _s.Dispose();
    }

    [Fact]
    public async Task AnIdleTargetCutByA429IsProbedFromOneCallNotResetToAllItsSlots()
    {
        // the provider refused a call with nothing else running, and nobody asks for a while after its pause
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target(capacity: 4));
        _exec.Immediate = (_, _) => TooMany(5);
        var first = Chat(0, timeout: TimeSpan.FromSeconds(3));
        _s.Enqueue(first);
        await Wait.Until(() => first.IsFinished, what: "refused, and over before the provider's pause");
        _exec.Immediate = null;
        await Seconds(10);
        // four people ask: one call probes the provider before the others follow, as it answers
        var calls = Enumerable.Range(1, 4).Select(i => Chat(i)).ToList();
        foreach (var w in calls) _s.Enqueue(w);
        await Wait.Until(() => _exec.RunningCount == 1, what: "a probe");
        await Task.Delay(100);
        Assert.Equal(1, _exec.RunningCount);
        _exec.Finish(calls.First(_exec.IsRunning));
        await Wait.Until(() => _exec.RunningCount == 2, what: "the limit grows as the provider answers");
        // a minute without a 429: an idle target is back to its slots
        foreach (var w in calls.Where(_exec.IsRunning).ToList()) _exec.Finish(w);
        await Wait.Until(() => calls.All(w => w.IsFinished || _exec.IsRunning(w)), what: "all sent");
        foreach (var w in calls.Where(_exec.IsRunning).ToList()) _exec.Finish(w);
        await Seconds(60);
        Assert.Equal(4, _s.Target("t1")!.Limiter.Limit);
        _s.Dispose();
    }

    [Fact]
    public async Task ARefusedSpikeOfTheCallsInFlightIsOneOverload()
    {
        // four calls run on a 4-slot provider when it spikes once: all four are refused together with Retry-After 4 s, and
        // it answers every call in 2 s from then on
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10 };
        Targets(Target(capacity: 4));
        var calls = Enumerable.Range(0, 30).Select(i => Chat(i % 10)).ToList();
        foreach (var w in calls) _s.Enqueue(w);
        await Wait.Until(() => _exec.RunningCount == 4, what: "four calls sent");
        _time.Advance(TimeSpan.FromSeconds(1));
        foreach (var w in calls.Where(_exec.IsRunning).ToList()) _exec.Finish(w, TooMany(4));
        await Task.Delay(200);
        var t = _s.Target("t1")!;
        var spike = _time.GetUtcNow();
        // one overload: held for its Retry-After (at least the 5-second cooldown), not doubled once per call in flight
        Assert.Equal(TimeSpan.FromSeconds(5), t.Limiter.HeldUntil - spike);
        var startedAt = new Dictionary<long, DateTimeOffset>();
        var most = 0;
        for (var second = 1; second <= 30 && calls.Any(w => !w.IsFinished); second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            foreach (var w in calls.Where(_exec.IsRunning).ToList())
            {
                if (!startedAt.TryGetValue(w.Id, out var at)) startedAt[w.Id] = at = _time.GetUtcNow();
                if (_time.GetUtcNow() - at >= TimeSpan.FromSeconds(2)) _exec.Finish(w);
            }
            await Task.Delay(20);
            _s.Tick();
            await Task.Delay(20);
            most = Math.Max(most, _exec.RunningCount);
        }
        // the limit grows back to the four slots within seconds of the pause
        Assert.Equal(4, most);
        Assert.Equal(TimeSpan.FromSeconds(5), t.Limiter.HeldUntil - spike);
        _s.Dispose();
    }

    [Fact]
    public async Task MemoryPressureHoldsBackgroundAndBulk()
    {
        Targets(Target(capacity: 4));
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0 };
        _res.Pressure = Pressure.High;
        var statuses = new List<AiQueueStatus>();
        var background = Chat(1, AiPriority.Background, statuses: statuses);
        var standard = Chat(2, AiPriority.Standard);
        _s.Enqueue(background);
        _s.Enqueue(standard);
        await Wait.Until(() => _exec.IsRunning(standard), what: "standard runs under high pressure");
        await Task.Delay(50);
        Assert.False(_exec.IsRunning(background));
        lock (statuses) Assert.Equal("paused", statuses.Last().State);

        // critical: only interactive work
        _res.Pressure = Pressure.Critical;
        var standard2 = Chat(3, AiPriority.Standard);
        var interactive = Chat(4, AiPriority.Interactive);
        _s.Enqueue(standard2);
        _s.Enqueue(interactive);
        await Wait.Until(() => _exec.IsRunning(interactive));
        await Task.Delay(50);
        Assert.False(_exec.IsRunning(standard2));

        // pressure gone: everything waiting starts
        _res.Pressure = Pressure.Normal;
        _s.Pump();
        await Wait.Until(() => _exec.IsRunning(background) && _exec.IsRunning(standard2), what: "released after pressure");
        _s.Dispose();
    }

    [Fact]
    public async Task BulkRunsOnlyWhenTheGovernorAllowsIt()
    {
        Targets(Target(capacity: 2));
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0 };
        _res.BulkMayRun = false;
        var bulk = Chat(1, AiPriority.Bulk);
        _s.Enqueue(bulk);
        await Task.Delay(50);
        Assert.False(_exec.IsRunning(bulk));
        _res.BulkMayRun = true;
        _s.Tick();
        await Wait.Until(() => _exec.IsRunning(bulk), what: "bulk off-peak");
        _s.Dispose();
    }

    [Fact]
    public async Task FallsBackToTheNextProvider()
    {
        Targets(Target("a"), Target("b", group: 1));
        _exec.Immediate = (t, _) => t.Id == "a" ? ExecResult.Fallback(new AiUnavailableException("down")) : ExecResult.Ok();
        var w = Chat(1, target: "a", fallback: ["b"]);
        _s.Enqueue(w);
        await Wait.Until(() => w.IsFinished, what: "finished on b");
        Assert.Equal(WorkOutcome.Ok, w.Outcome);
        Assert.Equal(["a", "b"], _exec.Started.Select(s => s.Target));
        Assert.Equal("b", w.Target!.Id);

        // no other candidate: the caller gets "unavailable"
        var lone = Chat(2, target: "a");
        _s.Enqueue(lone);
        await Wait.Until(() => lone.IsFinished);
        Assert.Equal(WorkOutcome.Error, lone.Outcome);
        await Assert.ThrowsAsync<AiUnavailableException>(async () => { await foreach (var _ in lone.Reader.ReadAllAsync()) { } });
    }

    [Fact]
    public async Task OverloadedProviderIsAskedAgainOnlyAfterABackoff()
    {
        Targets(Target(capacity: 2));
        var calls = 0;
        _exec.Immediate = (_, _) => Interlocked.Increment(ref calls) <= 2 ? ExecResult.Retry(new AiBusyException(10, "شلوغ")) : ExecResult.Ok();
        var statuses = new List<AiQueueStatus>();
        var w = Chat(1, statuses: statuses);
        _s.Enqueue(w);
        await Wait.Until(() => calls >= 1, what: "first attempt");
        await Task.Delay(50);
        _s.Tick();
        await Task.Delay(50);
        // HTTP 429: the call waits in the queue instead of going straight back to the provider
        Assert.Equal(1, calls);
        Assert.Equal(1, _s.Waiting);
        lock (statuses) Assert.True(statuses.Last().EstimatedWaitSeconds >= 1);
        _time.Advance(TimeSpan.FromSeconds(1));
        _s.Tick();
        await Wait.Until(() => calls >= 2, what: "second attempt after 1 s");
        // the backoff doubles after the second refusal
        _time.Advance(TimeSpan.FromSeconds(1));
        _s.Tick();
        await Task.Delay(50);
        Assert.Equal(2, calls);
        _time.Advance(TimeSpan.FromSeconds(1));
        _s.Tick();
        await Wait.Until(() => w.IsFinished, what: "third attempt");
        Assert.Equal(WorkOutcome.Ok, w.Outcome);
        Assert.Equal(3, w.Attempts);
    }

    [Fact]
    public async Task CallIsNotHeldPastItsDeadlineForAProviderThatAsksForALongPause()
    {
        Targets(Target(capacity: 1));
        // the provider's quota is spent: "try again in 10 minutes"
        _exec.Immediate = (_, _) => ExecResult.Retry(new AiBusyException(600, "سهمیهٔ سرویس مدل تمام شد."), TimeSpan.FromMinutes(10));
        var w = Chat(1, timeout: TimeSpan.FromMinutes(3));
        _s.Enqueue(w);
        await Wait.Until(() => w.IsFinished, what: "ended at once, not at its deadline");
        Assert.Equal(WorkOutcome.Error, w.Outcome);
        var e = await Assert.ThrowsAsync<AiBusyException>(async () => { await foreach (var _ in w.Reader.ReadAllAsync()) { } });
        Assert.Equal(600, e.RetryAfterSeconds);
        Assert.Single(_exec.Started);
    }

    private static EmbedWork Search(int user, params string[] targets) =>
        new(["شرایط وام"], new AiCaller(Users[user], "docs.search", AiPriority.Interactive), 10, TimeSpan.FromMinutes(5), default)
        {
            Candidates = [.. targets.Select((t, i) => new Candidate(t, i))], Query = true,
        };

    [Fact]
    public async Task ASearchDoesNotWaitOutAProvidersPauseAndADocumentDoes()
    {
        Targets(Target("e1", kind: WorkKind.Embed));
        var document = Embed(1, 1);
        _s.Enqueue(document);
        await Wait.Until(() => _exec.IsRunning(document), what: "the document on its way");
        var behind = Search(2, "e1");
        _s.Enqueue(behind); // the only place is taken
        Assert.False(behind.IsFinished);
        // the document used the minute's quota up: the search waiting behind it hears it, and so does one that comes now
        _exec.Finish(document, ExecResult.Retry(new AiBusyException(17, "شلوغ"), TimeSpan.FromSeconds(17)));
        Assert.Equal("شلوغ", (await Assert.ThrowsAsync<AiBusyException>(() => behind.Result)).Message);
        Assert.Throws<AiBusyException>(() => _s.Enqueue(Search(3, "e1")));
        Assert.Equal(1, _s.Waiting);
        // what is left of a pause is waited out when it is short
        _time.Advance(TimeSpan.FromSeconds(15));
        var patient = Search(4, "e1");
        _s.Enqueue(patient);
        Assert.Single(_exec.Started);
        _time.Advance(TimeSpan.FromSeconds(2));
        _s.Tick();
        await Release(patient);
        await Release(document);
        await Wait.Until(() => patient.IsFinished && document.IsFinished, what: "both done");
        Assert.Equal((WorkOutcome.Ok, WorkOutcome.Ok), (patient.Outcome, document.Outcome));
    }

    [Fact]
    public async Task ASearchNeverWaitsForAnotherProviderThatRests()
    {
        Targets(Target("e1", kind: WorkKind.Embed), Target("e2", group: 1, kind: WorkKind.Embed));
        ExecResult Rests() => ExecResult.Retry(new AiBusyException(60, "شلوغ"), TimeSpan.FromSeconds(60));
        var first = Search(1, "e1", "e2");
        _s.Enqueue(first);
        await Wait.Until(() => _exec.IsRunning(first), what: "asked of e1");
        _exec.Finish(first, Rests());
        await Wait.Until(() => _exec.IsRunning(first) && first.Target?.Id == "e2", what: "asked of e2");
        var behind = Search(2, "e1", "e2");
        _s.Enqueue(behind);
        // e2 rests too: neither is sent back to e1, whose minute has just begun
        _exec.Finish(first, Rests());
        await Assert.ThrowsAsync<AiBusyException>(() => first.Result);
        await Assert.ThrowsAsync<AiBusyException>(() => behind.Result);
        Assert.Equal(0, _s.Waiting);

        // nor does one whose provider fails wait for the one that rests, or one whose provider is taken away
        _time.Advance(TimeSpan.FromSeconds(61));
        _s.Tick();
        var failed = Search(3, "e1", "e2");
        _s.Enqueue(failed);
        var refused = Search(4, "e2");
        _s.Enqueue(refused);
        await Wait.Until(() => _exec.IsRunning(failed) && _exec.IsRunning(refused), what: "one on each");
        var waiting = Search(5, "e1", "e2");
        _s.Enqueue(waiting);
        Assert.Equal("e1", waiting.Target?.Id);
        _exec.Finish(refused, Rests());
        await Assert.ThrowsAsync<AiBusyException>(() => refused.Result);
        Targets(Target("e2", group: 1, kind: WorkKind.Embed));
        await Assert.ThrowsAsync<AiUnavailableException>(() => waiting.Result);
        _exec.Finish(failed, ExecResult.Fallback(new AiUnavailableException("خراب")));
        Assert.Equal("خراب", (await Assert.ThrowsAsync<AiUnavailableException>(() => failed.Result)).Message);
        Assert.Equal(0, _s.Waiting);
    }

    [Fact]
    public async Task ASearchGoesToAnotherProviderOfTheModelInsteadOfWaitingForTheFirst()
    {
        Targets(Target("e1", kind: WorkKind.Embed), Target("e2", group: 1, kind: WorkKind.Embed));
        var first = Search(1, "e1", "e2");
        _s.Enqueue(first);
        await Wait.Until(() => _exec.IsRunning(first), what: "asked of e1");
        _exec.Finish(first, ExecResult.Retry(new AiBusyException(17, "شلوغ"), TimeSpan.FromSeconds(17)));
        await Wait.Until(() => _exec.IsRunning(first) && first.Target?.Id == "e2", what: "asked of e2");
        var second = Search(2, "e1", "e2"); // e1 still rests
        _s.Enqueue(second);
        Assert.Equal("e2", second.Target?.Id);
        await Release(first);
        await Release(second);
        await Wait.Until(() => first.IsFinished && second.IsFinished, what: "both done");
        Assert.Equal((WorkOutcome.Ok, WorkOutcome.Ok), (first.Outcome, second.Outcome));
    }

    [Fact]
    public async Task TimeOnAFailedProviderIsNotQueueTime()
    {
        Targets(Target("a"), Target("b", group: 1));
        var w = Chat(1, target: "a", fallback: ["b"]);
        _s.Enqueue(w);
        await Wait.Until(() => _exec.IsRunning(w), what: "running on a");
        // provider a stalls for two minutes, then the call succeeds on b in three seconds
        _time.Advance(TimeSpan.FromSeconds(120));
        _exec.Finish(w, ExecResult.Fallback(new AiUnavailableException("پاسخ نداد")));
        await Wait.Until(() => _exec.IsRunning(w) && w.Target?.Id == "b", what: "running on b");
        _time.Advance(TimeSpan.FromSeconds(3));
        _exec.Finish(w);
        await Wait.Until(() => w.IsFinished);
        Assert.Equal(WorkOutcome.Ok, w.Outcome);
        Assert.Equal(TimeSpan.Zero, w.QueueTime); // it never waited in a queue
        Assert.Equal(TimeSpan.FromSeconds(3), w.RunTime);
        Assert.Equal(0, _metrics.Snapshot().WaitP95Ms);
    }

    [Fact]
    public async Task UnavailableTargetIsSkippedAndDrained()
    {
        var aUp = true;
        Targets(Target("a", availability: () => aUp ? TargetAvailability.Ready : TargetAvailability.Unavailable("قطع")), Target("b", group: 1, capacity: 1));
        var blocker = Chat(0, target: "a");
        _s.Enqueue(blocker);
        var waiting = Chat(1, target: "a", fallback: ["b"]);
        _s.Enqueue(waiting);
        await Wait.Until(() => _exec.IsRunning(blocker));
        aUp = false;
        _s.Tick(); // drains a's queue to b
        await Wait.Until(() => _exec.IsRunning(waiting), what: "moved to b");
        Assert.Equal("b", waiting.Target!.Id);
        // a new call goes straight to b while a is down
        var fresh = Chat(2, target: "a", fallback: ["b"]);
        _s.Enqueue(fresh);
        Assert.Equal("b", fresh.Target!.Id);
        _s.Dispose();
    }

    [Fact]
    public async Task EmbeddingCallsAreMergedIntoOneBatch()
    {
        Targets(Target("e1", capacity: 1, kind: WorkKind.Embed, batch: 16));
        var first = Embed(1, 2);
        _s.Enqueue(first);
        await Wait.Until(() => _exec.IsRunning(first));
        var waiting = new[] { Embed(2, 3), Embed(3, 4), Embed(4, 5, AiPriority.Bulk) };
        foreach (var w in waiting) _s.Enqueue(w);
        await Release(first);
        await Wait.Until(() => _exec.Started.Count == 2, what: "second batch");
        var batch = _exec.Started.Last().Batch;
        Assert.Equal(3, batch.Count);
        Assert.Equal(12, batch.Sum(b => ((EmbedWork)b).Texts.Count));
        _exec.Finish(batch[0]);
        foreach (var w in waiting) Assert.Equal(w.Texts.Count, (await w.Result).Length);
    }

    /// <summary>A call that ends is counted (its ai.usage row and quota: the gateway's OnFinished) before its caller
    /// hears how it ended: an answer, or the error of a caller who left the queue.</summary>
    [Fact]
    public async Task ACallerHearsHowItsCallEndedOnlyOnceItIsCounted()
    {
        Targets(Target("e1", capacity: 1, kind: WorkKind.Embed));
        var heardWhenCounted = new ConcurrentDictionary<long, bool>();
        EmbedWork Call(int user, CancellationToken ct = default) =>
            new(["متن " + user], new AiCaller(Users[user], "docs.embed", AiPriority.Background), 10, TimeSpan.FromMinutes(5), ct)
            {
                Candidates = [new Candidate("e1", 0)],
                OnFinished = w => heardWhenCounted[w.Id] = ((EmbedWork)w).Result.IsCompleted,
            };
        var answered = Call(1);
        using var cts = new CancellationTokenSource();
        var leaving = Call(2, cts.Token);
        _s.Enqueue(answered);
        _s.Enqueue(leaving);
        await Wait.Until(() => _exec.IsRunning(answered), what: "first call running");
        Assert.Equal(1, _s.Waiting);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.Result);
        Assert.False(heardWhenCounted[leaving.Id]);
        await Release(answered);
        Assert.Single(await answered.Result);
        Assert.False(heardWhenCounted[answered.Id]);
        Assert.Equal(WorkOutcome.Ok, answered.Outcome);
        Assert.Equal(WorkOutcome.Cancelled, leaving.Outcome);
    }

    /// <summary>Nobody sees the slot of a call that ended free before the call is counted: the counting is part of the
    /// step that ends it (a test that waits for the slot and then reads ai.usage finds the call's row).</summary>
    [Fact]
    public async Task AFreedSlotIsSeenOnlyOnceTheCallIsCounted()
    {
        Targets(Target("e1", capacity: 1, kind: WorkKind.Embed));
        var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var counted = new ManualResetEventSlim();
        var call = new EmbedWork(["متن"], new AiCaller(Users[1], "docs.embed", AiPriority.Background), 10, TimeSpan.FromMinutes(5), default)
        {
            Candidates = [new Candidate("e1", 0)],
            // the gateway writes the call's ai.usage row and charges the quota here; held until the test has looked (the
            // finally below lets it go whatever happens)
            OnFinished = _ =>
            {
                counting.TrySetResult();
                counted.Wait();
            },
        };
        Task<int> running;
        try
        {
            _s.Enqueue(call);
            await Release(call);
            await Wait.Until(() => counting.Task.IsCompleted, what: "the call is being counted");
            // whoever asks the scheduler now waits for the counting: 200 ms in which an answer would come if it did not
            running = Task.Run(() => _s.Running);
            await Task.Delay(200);
            Assert.False(running.IsCompleted);
            Assert.False(call.Result.IsCompleted);
        }
        finally { counted.Set(); }
        Assert.Equal(0, await running);
        Assert.Single(await call.Result);
    }

    /// <summary>A call running on a target that is removed (its provider deleted or disabled, its model gone) runs on and
    /// counts as running until it ends: whoever waits for the scheduler to have nothing running sees it counted, and a
    /// target that comes back meanwhile still has the slot it takes (the server is not sent more calls than it allows).</summary>
    [Fact]
    public async Task ACallOnARemovedTargetCountsAsRunningUntilItEnds()
    {
        Targets(Target("t1", capacity: 1));
        var first = Chat(1);
        _s.Enqueue(first);
        await Wait.Until(() => _exec.IsRunning(first), what: "the first call runs");
        Targets(); // the provider is deleted while its call runs
        Assert.Equal(1, _s.Running);
        var snapshot = _s.Snapshot();
        Assert.Equal(1, snapshot.Running);
        Assert.Equal(1, snapshot.RunningByClass[(int)AiPriority.Interactive]);
        Assert.Empty(snapshot.Targets);
        _exec.Finish(first);
        await Wait.Until(() => first.IsFinished, what: "the first call ended");
        Assert.Equal(WorkOutcome.Ok, first.Outcome);
        Assert.Equal(0, _s.Running);
        Assert.Equal(0, _s.Snapshot().Running);

        // removed while its call runs, back before the call ends: the call still takes the target's one slot
        Targets(Target("t1", capacity: 1));
        var second = Chat(2);
        _s.Enqueue(second);
        await Wait.Until(() => _exec.IsRunning(second), what: "the second call runs");
        Targets();
        Targets(Target("t1", capacity: 1));
        var third = Chat(3);
        _s.Enqueue(third);
        Assert.Equal(WorkState.Waiting, third.State);
        Assert.Equal(1, _s.Running);
        _exec.Finish(second);
        await Wait.Until(() => _exec.IsRunning(third), what: "the third call takes the slot the second left");
        Assert.Equal(WorkOutcome.Ok, second.Outcome);
        Assert.Equal(1, _s.Running);
        _exec.Finish(third);
        await Wait.Until(() => third.IsFinished, what: "the third call ended");
        Assert.Equal(0, _s.Running);
        _s.Dispose();
    }

    [Fact]
    public async Task CallLeavingAMergedBatchEndsAtOnce()
    {
        Targets(Target("e1", capacity: 1, kind: WorkKind.Embed, batch: 16));
        var first = Embed(1, 2);
        _s.Enqueue(first);
        await Wait.Until(() => _exec.IsRunning(first));
        using var cts = new CancellationTokenSource();
        var leaving = Embed(2, 3, ct: cts.Token);
        var staying = Embed(3, 4);
        var late = Embed(4, 2, timeout: TimeSpan.FromSeconds(1));
        foreach (var w in new[] { leaving, staying, late }) _s.Enqueue(w);
        await Release(first);
        await Wait.Until(() => _exec.Started.Count == 2, what: "merged batch");
        Assert.Equal(3, _exec.Started.Last().Batch.Count);

        // the provider does not answer: one caller leaves, another call's deadline passes
        cts.Cancel();
        await Wait.Until(() => leaving.IsFinished, what: "the caller who left is let go at once");
        Assert.Equal(WorkOutcome.Cancelled, leaving.Outcome);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.Result);
        Assert.Equal((0, 0), _s.FlowCounts("u:" + Users[2].ToString("N")));
        await Wait.Until(() => late.IsFinished, what: "the deadline ends the call");
        Assert.Equal(WorkOutcome.Timeout, late.Outcome);
        await Assert.ThrowsAsync<AiBusyException>(() => late.Result);
        // the provider call goes on for the call still waiting for it
        Assert.False(staying.IsFinished);
        Assert.Empty(_exec.Cancelled);
        _exec.Finish(staying);
        Assert.Equal(4, (await staying.Result).Length);
        Assert.Equal(WorkOutcome.Cancelled, leaving.Outcome);
        await Wait.Until(() => _s.Running == 0, what: "slot released");
    }

    [Fact]
    public async Task WaitingTooLongTimesOut()
    {
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        var late = Chat(1, timeout: TimeSpan.FromMilliseconds(150));
        _s.Enqueue(late);
        await Wait.Until(() => late.IsFinished, what: "timed out");
        Assert.Equal(WorkOutcome.Timeout, late.Outcome);
        await Assert.ThrowsAsync<AiBusyException>(async () => { await foreach (var _ in late.Reader.ReadAllAsync()) { } });
        Assert.Equal(0, _s.Waiting);
        _s.Dispose();
    }

    [Fact]
    public async Task AnEmptyAnswerIsNotLostWhenTheNextModelTakesAllTheTime()
    {
        Targets(Target("a"), Target("b", group: 1));
        _exec.Immediate = (t, batch) =>
        {
            if (t.Id != "a") return null; // (b works on it until the call ends)
            ((ChatWork)batch[0]).SetResult(new ChatResult("", 5, 0, "model-a", "provider a", TimeSpan.Zero, TimeSpan.Zero));
            return ExecResult.Fallback(new AiUnavailableException("مدل پاسخی ننوشت."));
        };
        var late = Chat(1, target: "a", timeout: TimeSpan.FromSeconds(1), fallback: ["b"]);
        _s.Enqueue(late);
        await Wait.Until(() => late.IsFinished, what: "deadline");
        Assert.Equal((WorkOutcome.Ok, "provider a", "model-a"), (late.Outcome, late.Provider, late.Model));
        // where JSON is asked for an empty text is none, and no time is left to ask once more
        var json = Chat(1, target: "a", timeout: TimeSpan.FromSeconds(1), schema: new JsonObject(), fallback: ["b"]);
        _s.Enqueue(json);
        await Wait.Until(() => json.IsFinished, what: "deadline of the JSON");
        Assert.Equal(WorkOutcome.Timeout, json.Outcome);
        // a call an administrator ends is over all the same
        var stopped = Chat(2, target: "a", fallback: ["b"]);
        _s.Enqueue(stopped);
        await Wait.Until(() => _exec.IsRunning(stopped), what: "asked of b");
        Assert.True(_s.Cancel(stopped.Id));
        await Wait.Until(() => stopped.IsFinished, what: "cancelled");
        Assert.Equal(WorkOutcome.Error, stopped.Outcome);
        _s.Dispose();
    }

    [Fact]
    public async Task ACallTheModelWorksOnUntilItsDeadlineIsAModelTimeoutNotABusyQueue()
    {
        Targets(Target(capacity: 1));
        // the model works on the call until its deadline
        var ran = Chat(1, timeout: TimeSpan.FromMilliseconds(300));
        _s.Enqueue(ran);
        await Wait.Until(() => _exec.IsRunning(ran), what: "running");
        await Wait.Until(() => ran.IsFinished, what: "deadline");
        Assert.Equal(WorkOutcome.Timeout, ran.Outcome);
        var e = await Refusal(ran);
        Assert.True(e.ModelTimedOut);
        Assert.Equal("پاسخ مدل بیش از حد طول کشید؛ کمی بعد دوباره تلاش کنید.", e.Message);

        // waiting in the queue until the deadline is a busy queue …
        var blocker = Chat(0);
        _s.Enqueue(blocker);
        await Wait.Until(() => _exec.IsRunning(blocker), what: "the model is busy");
        var waited = Chat(2, timeout: TimeSpan.FromMilliseconds(300));
        _s.Enqueue(waited);
        await Wait.Until(() => waited.IsFinished, what: "deadline in the queue");
        Assert.False((await Refusal(waited)).ModelTimedOut);
        // … and so is a call that waited ten minutes and had just started when its deadline came
        var late = Chat(3, timeout: TimeSpan.FromSeconds(1));
        _s.Enqueue(late);
        _time.Advance(TimeSpan.FromMinutes(10));
        _exec.Finish(blocker);
        await Wait.Until(() => _exec.IsRunning(late), what: "started at last");
        await Wait.Until(() => late.IsFinished, 3000, "deadline");
        Assert.Equal(WorkOutcome.Timeout, late.Outcome);
        Assert.False((await Refusal(late)).ModelTimedOut);

        // as is one waiting again after the provider refused its attempt (429)
        _exec.Immediate = (_, _) => TooMany(1);
        var refused = Chat(4, timeout: TimeSpan.FromSeconds(2));
        _s.Enqueue(refused);
        await Wait.Until(() => refused.IsFinished, 5000, "deadline after a 429");
        Assert.Equal(WorkOutcome.Timeout, refused.Outcome);
        Assert.Equal(1, refused.Attempts);
        Assert.False((await Refusal(refused)).ModelTimedOut);
        _s.Dispose();
    }

    [Fact]
    public async Task LazyLoadedTargetWakesAndReportsLoading()
    {
        var state = TargetState.Unloaded;
        var woken = 0;
        Targets(Target(availability: () => new TargetAvailability(state, null, 7), wake: () => { Interlocked.Increment(ref woken); state = TargetState.Loading; }));
        var statuses = new List<AiQueueStatus>();
        var w = Chat(1, statuses: statuses);
        _s.Enqueue(w);
        Assert.True(woken >= 1);
        _s.Pump();
        lock (statuses) Assert.Contains(statuses, s => s.State == "loading" && s.EstimatedWaitSeconds >= 7);
        Assert.Empty(_exec.Started);
        state = TargetState.Ready;
        _s.Pump();
        await Wait.Until(() => _exec.IsRunning(w), what: "dispatched once ready");
        lock (statuses) Assert.Equal("running", statuses.Last().State);
        _s.Dispose();
    }

    [Fact]
    public async Task SlowLoadingModelIsWokenEvenWhenAnInteractiveCallIsRefused()
    {
        _s.Policy = _s.Policy with { MaxInteractiveWaitSeconds = 120 };
        // the model's last load took 150 s and it was unloaded since: too long for a person to wait on screen
        var state = TargetState.Unloaded;
        var woken = 0;
        Targets(Target("big", availability: () => new TargetAvailability(state, null, 150), wake: () => { Interlocked.Increment(ref woken); state = TargetState.Loading; }));
        var e = Assert.Throws<AiBusyException>(() => _s.Enqueue(Chat(1, target: "big")));
        Assert.InRange(e.RetryAfterSeconds, 121, 600);
        Assert.Equal(1, woken); // it loads now, so the person's retry finds it ready
        state = TargetState.Ready;
        var retry = Chat(1, target: "big");
        _s.Enqueue(retry);
        await Wait.Until(() => _exec.IsRunning(retry), what: "retry served once loaded");
        _s.Dispose();
    }

    [Fact]
    public async Task InteractiveCallUsesTheNextModelWhileThePreferredOneLoadsTooLong()
    {
        _s.Policy = _s.Policy with { MaxInteractiveWaitSeconds = 120 };
        var large = TargetState.Unloaded;
        var woken = 0;
        Targets(Target("large", availability: () => new TargetAvailability(large, null, 300), wake: () => { Interlocked.Increment(ref woken); large = TargetState.Loading; }),
            Target("chat", group: 1));
        var w = Chat(1, target: "large", fallback: ["chat"]);
        _s.Enqueue(w);
        Assert.Equal("chat", w.Target!.Id); // the normal model answers now
        Assert.Equal(1, woken);              // the large one gets ready for later calls
        await Wait.Until(() => _exec.IsRunning(w), what: "served by the normal model");
        // work that may wait still waits for the preferred model
        var report = Chat(2, AiPriority.Standard, target: "large", fallback: ["chat"]);
        _s.Enqueue(report);
        Assert.Equal("large", report.Target!.Id);
        _s.Dispose();
    }

    [Fact]
    public async Task QueuePositionsArePushedToWaiters()
    {
        Targets(Target(capacity: 1));
        _s.Enqueue(Chat(0));
        await StartedItems(1);
        var s1 = new List<AiQueueStatus>();
        var s2 = new List<AiQueueStatus>();
        var w1 = Chat(1, statuses: s1);
        var w2 = Chat(2, statuses: s2);
        _s.Enqueue(w1);
        _s.Enqueue(w2);
        lock (s1) Assert.Equal(1, s1.Last().Position);
        lock (s2) Assert.Equal(2, s2.Last().Position);
        Assert.True(s2.Last().EstimatedWaitSeconds >= s1.Last().EstimatedWaitSeconds);
        var snap = _s.Snapshot();
        Assert.Equal(2, snap.Waiting);
        Assert.Equal(1, snap.Running);
        Assert.Contains(snap.Items, i => i.Id == w2.Id && i.Position == 2);
        _s.Dispose();
    }

    [Fact]
    public void AimdShrinksUnderSlowCallsAndGrowsBack()
    {
        var l = new AimdLimiter(4);
        var p = new AimdPolicy(TargetFirstTokenMs: 2000, MinTokensPerSecond: 2, CooldownSeconds: 5);
        var now = DateTimeOffset.UtcNow;
        // uncontended baseline: 500 prompt tokens answered first after 400 ms
        Assert.False(l.OnSample(new ExecSample(TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), 500, 40), 1, false, now, p));
        Assert.Equal(4, l.Limit);
        // contended and slow: first token after 9 s → shrink to 3
        Assert.True(l.OnSample(new ExecSample(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(20), 500, 40), 4, true, now, p));
        Assert.Equal(3, l.Limit);
        // within the cooldown no further decrease
        Assert.False(l.OnSample(new ExecSample(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(20), 500, 40), 3, true, now.AddSeconds(1), p));
        // generation crawling (40 tokens in 30 s) also counts as slow
        Assert.True(l.OnSample(new ExecSample(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30), 500, 40), 3, true, now.AddSeconds(10), p));
        Assert.Equal(2, l.Limit);
        // healthy calls while work waits: additive increase back to the slots
        for (var i = 0; i < 20; i++) l.OnSample(new ExecSample(TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), 500, 40), 2, true, now.AddSeconds(20 + i), p);
        Assert.Equal(4, l.Limit);
        // a long prompt is slow to start by nature: not overload when it matches the uncontended speed
        Assert.False(l.OnSample(new ExecSample(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8), 6000, 40), 4, false, now.AddSeconds(60), p));
        Assert.Equal(4, l.Limit);
    }

    [Fact]
    public async Task LimitCutByOverloadGrowsBackWhileTheTargetStaysBusy()
    {
        // an embedding provider (no latency-based limit) answered 429 three times during a re-index
        Targets(Target("e1", capacity: 4, kind: WorkKind.Embed));
        var t = _s.Target("e1")!;
        var now = _time.GetUtcNow();
        for (var i = 0; i < 3; i++) t.Limiter.OnOverload(now.AddSeconds(6 * i), _s.Policy.Aimd);
        Assert.Equal(1, t.Limiter.Limit);
        // while the provider's 429 holds the limit, an idle tick does not undo the cut
        _s.Tick();
        Assert.Equal(1, t.Limiter.Limit);
        // a minute later the re-index goes on: work keeps waiting, so the target is never idle at a tick
        _time.Advance(TimeSpan.FromMinutes(1.5));
        _exec.Immediate = (_, _) => ExecResult.Ok();
        var parts = Enumerable.Range(0, 40).Select(i => Embed(i % 10, 1)).ToList();
        foreach (var w in parts) _s.Enqueue(w);
        await Wait.Until(() => parts.All(w => w.IsFinished), what: "re-index done");
        Assert.Equal(4, t.Limiter.Limit);
    }

    [Fact]
    public async Task AdaptiveLimitCapsDispatch()
    {
        Targets(Target(capacity: 3) with { Adaptive = true });
        _s.Policy = _s.Policy with { ReservedInteractiveSlots = 0, PerUserConcurrency = 10, Aimd = new AimdPolicy(TargetFirstTokenMs: 1000, CooldownSeconds: 0) };
        var t = _s.Target("t1")!;
        t.Limiter.OnSample(new ExecSample(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(31), 10, 2), 3, true, DateTimeOffset.UtcNow, _s.Policy.Aimd);
        Assert.Equal(2, t.Limiter.Limit);
        var items = Enumerable.Range(0, 3).Select(_ => Chat(1)).ToList();
        foreach (var w in items) _s.Enqueue(w);
        await StartedItems(2);
        await Task.Delay(50);
        Assert.Equal(2, _s.Running);
        _s.Dispose();
    }
}
