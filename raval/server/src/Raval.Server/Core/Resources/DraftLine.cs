using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Jobs;

namespace Raval.Core.Resources;

/// <summary>
/// The line of drafts made from a description in the request — the form agent and the process agent (docs/spec/COMPOSER.md §9). It
/// bounds the work on the server's processors and database (the rules reading the whole text, the catalog and the directory read, the
/// draft compiled), not a model's answer, which the AI scheduler bounds by itself (a person's share, its queue, its time limits):
/// <list type="bullet">
/// <item>a person has at most <see cref="PerPerson"/> drafts in hand at once, at the processors or waiting for a model, their sessions and
/// tokens together: one more is refused at once (429 <c>busy</c>), so no one person takes the line's places or its waiting room;</item>
/// <item>the server works on <see cref="HardwareProfile.HeavyRequests"/> drafts at once (<see cref="HeavyWork.DraftsLine"/>) and lets four
/// times as many wait their turn, oldest first; past them a new draft is refused (429 <c>busy</c>, Persian title, Retry-After). A draft
/// gives its place back while it waits for a model (<see cref="DraftTurn.Outside{T}"/>) and waits its turn again after the answer, never
/// refused then: it was let in once.</item>
/// </list>
/// Only people signed in reach it: the agents' endpoints are in groups that ask for a session or a token before the handler runs.
/// </summary>
public sealed class DraftLine : IDisposable
{
    /// <summary>How many drafts one person may have in hand at once.</summary>
    public const int PerPerson = 2;

    private readonly ConcurrencyLimiter _places;
    private readonly int _waiting;
    private readonly ConcurrentDictionary<Guid, int> _hands = new();

    public DraftLine(HardwareProfile profile)
    {
        var line = HeavyWork.DraftsLine(profile);
        _waiting = line.QueueLimit;
        // the limiter's own queue is no bound (a draft back from a model waits in it whatever its length): Enter keeps new ones to the line's
        _places = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = line.PermitLimit,
            QueueLimit = int.MaxValue,
            QueueProcessingOrder = line.QueueProcessingOrder,
        });
    }

    /// <summary>The refusal of a person who has <see cref="PerPerson"/> drafts in hand already.</summary>
    public static string Yours =>
        $"{Raval.Core.Persian.PersianText.ToPersianDigits(PerPerson.ToString(System.Globalization.CultureInfo.InvariantCulture))} پیش‌نویس دیگرِ شما هنوز در دست ساخت است؛ " +
        "پس از آماده شدن آن‌ها دوباره تلاش کنید.";

    /// <summary>A draft's turn: a share of the person's and a place at the processors, waited for when the line has room to wait in.</summary>
    /// <exception cref="ApiException">429 <c>busy</c>: the person has <see cref="PerPerson"/> drafts in hand, or the line and its waiting
    /// room are full.</exception>
    public async Task<DraftTurn> Enter(UserContext who, CancellationToken ct = default)
    {
        var person = who.Id;
        if (_hands.AddOrUpdate(person, 1, (_, n) => n + 1) > PerPerson)
        {
            Leave(person);
            throw Busy(Yours);
        }
        try
        {
            var place = _places.AttemptAcquire();
            if (!place.IsAcquired)
            {
                place.Dispose();
                // (soft by a burst: the count is read before joining)
                if (_places.GetStatistics()?.CurrentQueuedCount >= _waiting) throw Busy(HeavyWork.Refusal(HeavyWork.Drafts, HeavyWork.RetryAfterSeconds));
                place = await Place(ct);
            }
            return new DraftTurn(this, person, place);
        }
        catch
        {
            Leave(person);
            throw;
        }
    }

    internal async Task<RateLimitLease> Place(CancellationToken ct)
    {
        var place = await _places.AcquireAsync(1, ct);
        if (place.IsAcquired) return place;
        place.Dispose();
        throw Busy(HeavyWork.Refusal(HeavyWork.Drafts, HeavyWork.RetryAfterSeconds));
    }

    internal void Leave(Guid person)
    {
        while (_hands.TryGetValue(person, out var n))
            if (n <= 1 ? _hands.TryRemove(new KeyValuePair<Guid, int>(person, n)) : _hands.TryUpdate(person, n - 1, n))
                return;
    }

    private static ApiException Busy(string title) =>
        new(429, "busy", title) { Extra = new { retryAfter = HeavyWork.RetryAfterSeconds } };

    public void Dispose() => _places.Dispose();
}

/// <summary>One draft in the line: dispose it when the draft is made (or refused).</summary>
public sealed class DraftTurn : IDisposable
{
    private readonly DraftLine _line;
    private readonly Guid _person;
    private RateLimitLease? _place;
    private bool _left;

    internal DraftTurn(DraftLine line, Guid person, RateLimitLease place)
    {
        _line = line;
        _person = person;
        _place = place;
    }

    /// <summary>
    /// Waits for what takes none of the server's processors — a model's answer — with the place given back to the line (the person's share is
    /// kept), and takes a place again after it, waiting its turn, whatever the wait ended in.
    /// </summary>
    public async Task<T> Outside<T>(Func<Task<T>> wait, CancellationToken ct = default)
    {
        _place?.Dispose();
        _place = null;
        try { return await wait(); }
        finally { _place = await _line.Place(ct); }
    }

    public void Dispose()
    {
        _place?.Dispose();
        _place = null;
        if (_left) return;
        _left = true;
        _line.Leave(_person);
    }
}
