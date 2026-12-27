namespace Raval.Modules.Composer.Reading;

internal sealed partial class WaysText
{
    // R7-COST-4: the late conditions («اگر تا … روز … نکرد») ask of every clause, for each of them, whom it names and who does it. Each
    // clause is read once for what the reader is left with: what it gives follows how its last reading left it (ActorReader.Labelled) and
    // the other words for somebody it has learnt (ActorReader.Learned), so those are part of what is kept, and its state after is set again
    // — the answers are the ones reading it again would give.
    private readonly Dictionary<(Clause, bool, int), (List<SaidActor> Found, bool After)> _named = [];
    private readonly Dictionary<(Clause, bool, int), (List<SaidActor> Found, bool After)> _doers = [];

    /// <summary>Everyone a clause names, as the value of «مسئول: …» (<see cref="ActorReader.All"/>, labelled), read once.</summary>
    private List<SaidActor> NamedIn(Clause c) => Once(_named, c, () => _who.All(c, labelled: true));

    /// <summary><see cref="Doers"/> of a clause, read once.</summary>
    private List<SaidActor> DoersOf(Clause c) => Once(_doers, c, () => Doers(c));

    private List<SaidActor> Once(Dictionary<(Clause, bool, int), (List<SaidActor> Found, bool After)> kept, Clause c, Func<List<SaidActor>> read)
    {
        var key = (c, _who.Labelled, _who.Learned);
        if (kept.TryGetValue(key, out var was))
        {
            _who.Labelled = was.After;
            return was.Found;
        }
        var found = read();
        kept[key] = (found, _who.Labelled);
        return found;
    }
}
