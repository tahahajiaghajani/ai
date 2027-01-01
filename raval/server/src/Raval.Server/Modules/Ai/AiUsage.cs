using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapper;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Persian;

namespace Raval.Modules.Ai;

internal sealed record UsageRow(
    DateTime At, Guid? UserId, string Feature, string? Provider, string? Model, string Priority, string Capability,
    int? QueueMs, int? DurationMs, int? TokensIn, int? TokensOut, int? TtftMs, string Status, string? Error);

/// <summary>
/// Writes ai.usage rows in batches off the request path (one insert transaction per second at most); rows still
/// queued at shutdown are flushed. The channel is bounded: under a storm the oldest rows are dropped, never a call.
/// Flushes take turns — the background writer's and <see cref="Flush"/> called by others (shutdown, tests) — so
/// rows one flush has taken from the queue are in the database before the next flush starts.
/// </summary>
internal sealed class AiUsageRecorder(Db db, ILogger<AiUsageRecorder> log) : BackgroundService, Raval.App.Web.IWebFlush
{
    private readonly Channel<UsageRow> _rows = Channel.CreateBounded<UsageRow>(new BoundedChannelOptions(20_000)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
    });

    /// <summary>One flush at a time: a flush that found the queue empty because another one had just taken the rows
    /// would otherwise return while those rows were still being written.</summary>
    private readonly SemaphoreSlim _flushing = new(1, 1);

    public void Record(UsageRow row) => _rows.Writer.TryWrite(row);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var batch = new List<UsageRow>();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!await _rows.Reader.WaitToReadAsync(stop)) break;
                await Task.Delay(TimeSpan.FromMilliseconds(500), stop);
            }
            catch (OperationCanceledException) { break; }
            await Flush(batch);
        }
        await Flush(batch);
    }

    Task Raval.App.Web.IWebFlush.Flush(CancellationToken ct) => Flush();

    /// <summary>Writes every row recorded before the call (also used by tests before reading ai.usage), the rows a
    /// flush running now has already taken from the queue too: that flush finishes first.</summary>
    public async Task Flush(List<UsageRow>? buffer = null)
    {
        await _flushing.WaitAsync();
        try { await Write(buffer ?? []); }
        finally { _flushing.Release(); }
    }

    private async Task Write(List<UsageRow> batch)
    {
        while (true)
        {
            batch.Clear();
            while (batch.Count < 1000 && _rows.Reader.TryRead(out var r)) batch.Add(r);
            if (batch.Count == 0) return;
            try
            {
                await db.Tx(async (c, tx) =>
                {
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into ai.usage (at, user_id, feature, provider, model, priority, capability, queue_ms, duration_ms, tokens_in, tokens_out, ttft_ms, status, error)
                        values (@At, @UserId, @Feature, @Provider, @Model, @Priority, @Capability, @QueueMs, @DurationMs, @TokensIn, @TokensOut, @TtftMs, @Status, @Error)
                        """, batch));
                });
            }
            catch (Exception e)
            {
                log.LogWarning(e, "{Count} AI usage rows could not be written", batch.Count);
                return;
            }
        }
    }
}

/// <summary>
/// Daily token quota per person (Tehran day, <see cref="AiSettings.DailyTokenQuota"/>): today's total is read once
/// from ai.usage, then kept in memory as calls finish. Only what a person asks for counts (Interactive and Standard
/// calls): Background and Bulk work is system work — embeddings and summaries of the documents they upload, AI tasks of
/// the cases they start — which runs under their name for reports and fair share but is never charged to them.
/// </summary>
internal sealed class AiQuota(Db db, TimeProvider time)
{
    private sealed record Day(DateOnly Date, long Tokens);
    private readonly ConcurrentDictionary<Guid, Day> _used = new();

    private DateOnly Today() => DateOnly.FromDateTime(Jalali.ToTehran(time.GetUtcNow().UtcDateTime));

    /// <summary>Whether a call counts against a person's quota (their own Interactive or Standard call).</summary>
    public static bool Counts(AiCaller caller) => caller.UserId is not null && caller.Priority <= AiPriority.Standard;

    public async Task<long> Used(Guid userId, CancellationToken ct = default)
    {
        var today = Today();
        if (_used.TryGetValue(userId, out var d) && d.Date == today) return d.Tokens;
        var start = Jalali.FromTehran(today.ToDateTime(TimeOnly.MinValue));
        var tokens = await db.Scalar<long>("""
            select coalesce(sum(coalesce(tokens_in, 0) + coalesce(tokens_out, 0)), 0)::bigint from ai.usage
            where user_id = @userId and at >= @start and priority in ('interactive', 'standard')
            """, new { userId, start }, ct);
        var entry = _used.AddOrUpdate(userId, new Day(today, tokens), (_, old) => old.Date == today ? old with { Tokens = Math.Max(old.Tokens, tokens) } : new Day(today, tokens));
        return entry.Tokens;
    }

    public void Add(Guid userId, int tokens)
    {
        if (tokens <= 0) return;
        var today = Today();
        _used.AddOrUpdate(userId, _ => new Day(today, tokens), (_, old) => old.Date == today ? old with { Tokens = old.Tokens + tokens } : new Day(today, tokens));
    }

    /// <summary>Refuses a person's call when today's tokens reached the quota (busy until Tehran midnight).</summary>
    public async Task Check(AiCaller caller, AiSettings s, CancellationToken ct = default)
    {
        if (!Counts(caller) || caller.UserId is not { } user || s.DailyTokenQuota <= 0) return;
        var used = await Used(user, ct);
        if (used < s.DailyTokenQuota) return;
        var now = Jalali.ToTehran(time.GetUtcNow().UtcDateTime);
        var retry = (int)Math.Clamp((now.Date.AddDays(1) - now).TotalSeconds, 60, 86_400);
        throw new AiBusyException(retry, "سهمیهٔ روزانهٔ هوش مصنوعی شما تمام شده است؛ فردا دوباره در دسترس است.")
        {
            Extra = new { retryAfter = retry, reason = "quota", quota = s.DailyTokenQuota, used },
        };
    }

    /// <summary>Forget cached totals (tests, quota changes).</summary>
    public void Reset() => _used.Clear();
}
