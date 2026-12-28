using System.Text.RegularExpressions;

namespace Raval.Modules.Composer;

/// <summary>
/// What reading a description may cost in time (docs/spec/COMPOSER.md §2.1). Each pattern of the composer is linear in the text it reads
/// (<c>ReadingEvaluationTests</c> tries every one on long runs in many company of words) and has a limit of time per match besides
/// (<see cref="PatternMs"/>): one that comes near it has met a text made to be slow, or a defect. A reading has a limit of its own
/// (<see cref="Whole"/>), set where a reading is entered (<see cref="Start"/>) and checked between its steps and before each pattern
/// made at run time (<see cref="Patterns"/>). A step that runs out of time is not taken — the text stays as it was before it — and the
/// reading goes on; past the reading's limit the rest of its steps are not taken either. The person is told that a part of the text was
/// not read (<see cref="Note"/>), a model where there is one reads it too, and nothing is thrown at them.
/// </summary>
internal static class ReadingTime
{
    /// <summary>The most one match of a composer pattern may take. A pattern reads a description of <c>ComposerService.MaxDescription</c>
    /// characters in a few milliseconds, a hundred times that on a machine busy with other work: past a second it is reading a text made
    /// to be slow every way, which no wait of the person's would end.</summary>
    public const int PatternMs = 1000;

    /// <summary><see cref="PatternMs"/> for the patterns made at run time.</summary>
    public static readonly TimeSpan Pattern = TimeSpan.FromMilliseconds(PatternMs);

    /// <summary>The most a whole reading may take before the rest of its steps are left: ten times what the slowest description of
    /// that length takes on a machine busy with other work, and what a person waits for a draft at most.</summary>
    public static readonly TimeSpan Whole = TimeSpan.FromSeconds(30);

    /// <summary>What the person is told when a part of their text was not read in time.</summary>
    public const string Note = "بخشی از شرح در زمان مقرر خوانده نشد؛ آن را کوتاه‌تر کنید یا در چند بخش بنویسید.";

    /// <summary>The reading this thread does now; null when no reading is timed.</summary>
    [ThreadStatic] private static Scope? t_now;

    /// <summary>For tests: the steps that run out of time as a pattern that took too long would.</summary>
    [ThreadStatic] internal static Func<string, bool>? Slow;

    /// <summary>Times the reading this thread does now, until the scope ends; a reading already timed keeps its own limit.</summary>
    public static Scope Start(TimeSpan? whole = null) =>
        t_now is { } now ? new Scope(now) : t_now = new Scope(Environment.TickCount64 + (long)(whole ?? Whole).TotalMilliseconds);

    /// <summary>A timed reading: its limit, and the steps of it that were not taken.</summary>
    public sealed class Scope : IDisposable
    {
        private readonly Scope? _outer;
        private readonly long _until;
        private readonly List<string> _lost = [];

        internal Scope(long until) => _until = until;
        internal Scope(Scope outer) => (_outer, _until) = (outer, outer._until);

        /// <summary>The steps not taken, in the order they were left.</summary>
        public IReadOnlyList<string> Lost => _outer?.Lost ?? _lost;
        internal long Until => _until;
        internal void Lose(string step)
        {
            if (_outer is not null) _outer.Lose(step);
            else if (!_lost.Contains(step)) _lost.Add(step);
        }

        public void Dispose()
        {
            if (_outer is null && ReferenceEquals(t_now, this)) t_now = null;
        }
    }

    /// <summary>A step of the timed reading on this thread was not taken.</summary>
    public static void Lose(string step) => t_now?.Lose(step);

    /// <summary>The reading on this thread is past its limit.</summary>
    public static bool Over => t_now is { } now && Environment.TickCount64 > now.Until;

    /// <summary>Stops a reading past its limit (<see cref="OutOfTimeException"/>).</summary>
    public static void Check()
    {
        if (Over) throw new OutOfTimeException();
    }

    /// <summary>A step that has to stop: a pattern past its limit, or the reading past its own.</summary>
    public static bool Out(Exception e) => e is RegexMatchTimeoutException or OutOfTimeException;

    /// <summary>The step named is past the reading's limit, or a test says it is too slow: it is not taken.</summary>
    public static void Entering(string step)
    {
        Check();
        if (Slow?.Invoke(step) == true) throw new RegexMatchTimeoutException(step, "", Pattern);
    }

    /// <summary>The reading past its limit.</summary>
    public sealed class OutOfTimeException() : TimeoutException("The reading ran out of time.");
}
