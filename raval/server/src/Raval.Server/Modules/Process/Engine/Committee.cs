using System.Text.Json.Nodes;
using Raval.Core.Persian;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// The committee rule of a multi-instance step (node config «committee»): each member votes in a task of their own, the
/// committee approves when <see cref="Needed"/> members approved (with the chair among them when
/// <see cref="ChairMustApprove"/>), and the chair's <see cref="VetoOutcome"/> rejects at once. The members are the
/// multi-instance collection; the chair is a member's id or an expression naming one. One person, one vote: a person
/// listed twice stops the step, a member's vote is never routed to someone who has another one, nobody casts two
/// (<see cref="Committee.Refusal"/>), and the decision counts people, not tasks (<see cref="Committee.Counted"/>).
/// </summary>
public sealed record CommitteeRule(int? Quorum, string? Chair, bool ChairMustApprove, string? VetoOutcome, string ApproveOutcome, string RejectOutcome)
{
    public static CommitteeRule? Of(JsonObject? cfg) => cfg is null ? null : new(
        cfg["quorum"].I(),
        cfg["chair"].S() is { } chair && !string.IsNullOrWhiteSpace(chair) ? chair.Trim() : null,
        cfg["chairMustApprove"].B(),
        cfg["vetoOutcome"].S() is { } veto && !string.IsNullOrWhiteSpace(veto) ? veto : null,
        cfg["approveOutcome"].S() is { } approve && !string.IsNullOrWhiteSpace(approve) ? approve : "approve",
        cfg["rejectOutcome"].S() is { } reject && !string.IsNullOrWhiteSpace(reject) ? reject : "reject");

    /// <summary>The approvals needed out of <paramref name="members"/>: the quorum, else more than half.</summary>
    public int Needed(int members) => Quorum is > 0 ? Quorum.Value : members / 2 + 1;
}

/// <summary>Where the vote stands: decided or not, approved or not, and why (Persian, for the minutes and the history).</summary>
public sealed record CommitteeVerdict(bool Decided, bool Approved, string Reason);

public static class Committee
{
    /// <summary>What a member is matched by: a user id, a picker's {id}, or the text, in lower case.</summary>
    public static string? MemberKey(JsonNode? item) => item switch
    {
        null => null,
        JsonObject o => (o["id"] ?? o["value"]).S()?.Trim().ToLowerInvariant(),
        JsonValue v when v.TryGetValue<string>(out var s) => s.Trim().ToLowerInvariant(),
        _ => item.ToJsonString(),
    };

    /// <summary>
    /// The votes that count, one per person: of the votes one person cast (a deputy who sits on the committee too, in a vote
    /// started before people were checked) only the first counts, so a quorum or the chair's approval is never met by one
    /// person twice. A vote without its voter (the engine casts none) counts as its own.
    /// </summary>
    public static List<JsonObject> Counted(IReadOnlyList<JsonObject> votes)
    {
        var seen = new HashSet<Guid>();
        return [.. votes.Where(v => v["by"].G() is not { } by || seen.Add(by))];
    }

    /// <summary>
    /// Why <paramref name="actor"/> may not cast the vote at place <paramref name="index"/> of a committee whose places
    /// belong to <paramref name="people"/> (null: they may): they voted in it already, or they are another member — a member
    /// votes once, in their own place, never as another member's deputy. <paramref name="loop"/> is the vote's state (its
    /// «results»).
    /// </summary>
    public static string? Refusal(JsonObject loop, int index, Guid actor, IReadOnlyList<Guid?> people)
    {
        if ((loop["results"] as JsonArray ?? []).OfType<JsonObject>().Any(v => v["by"].G() == actor && v["index"].I() != index))
            return "شما در این کمیته یک بار رأی داده‌اید؛ هر نفر یک رأی دارد.";
        var own = index >= 0 && index < people.Count ? people[index] : null;
        if (actor != own && people.Where((_, i) => i != index).Contains(actor))
            return "شما خود عضو این کمیته‌اید و به جای عضو دیگری رأی نمی‌دهید؛ هر نفر یک رأی دارد.";
        return null;
    }

    /// <summary>
    /// The verdict after the <paramref name="votes"/> so far ({item, outcome, by} each) of a committee of
    /// <paramref name="members"/>: the chair's veto rejects, enough approvals (the chair's among them when required)
    /// approve, and the vote is lost as soon as approval cannot be reached any more. Votes count per person
    /// (<see cref="Counted"/>). <paramref name="final"/>: the vote has ended (everyone voted, or the completion condition
    /// ended it), so an open question is a rejection.
    /// </summary>
    public static CommitteeVerdict Decide(CommitteeRule rule, int members, IReadOnlyList<JsonObject> votes, string? chairKey, bool final)
    {
        static string Fa(int x) => PersianText.ToPersianDigits(x.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var needed = rule.Needed(members);
        var counted = Counted(votes);
        var approvals = counted.Count(v => v["outcome"].S() == rule.ApproveOutcome);
        var chairVote = chairKey is null ? null : counted.FirstOrDefault(v => MemberKey(v["item"]) == chairKey)?["outcome"].S();
        // the places still to vote (a place a person's second vote took is spent, not open)
        var left = Math.Max(0, members - votes.Count);
        if (rule.VetoOutcome is { } veto && chairVote == veto)
            return new(true, false, "رئیس کمیته وتو کرد.");
        if (approvals >= needed && (!rule.ChairMustApprove || chairVote == rule.ApproveOutcome))
            return new(true, true, $"{Fa(approvals)} رأی موافق از {Fa(members)} عضو (لازم: {Fa(needed)}){(rule.ChairMustApprove ? " با موافقت رئیس کمیته" : "")}.");
        if (rule.ChairMustApprove && chairVote is not null && chairVote != rule.ApproveOutcome)
            return new(true, false, "رئیس کمیته موافقت نکرد.");
        if (approvals + left < needed)
            return new(true, false, $"رأی موافق به اندازهٔ لازم ({Fa(needed)} از {Fa(members)}) نرسید: {Fa(approvals)} رأی موافق{(left > 0 ? $" و {Fa(left)} رأی باقی‌مانده" : "")}.");
        if (!final) return new(false, false, "");
        return rule.ChairMustApprove && chairVote is null && approvals >= needed
            ? new(true, false, "رأی‌گیری پیش از رأی رئیس کمیته پایان یافت.")
            : new(true, false, $"رأی‌گیری با {Fa(approvals)} رأی موافق از {Fa(needed)} رأی لازم پایان یافت.");
    }
}
