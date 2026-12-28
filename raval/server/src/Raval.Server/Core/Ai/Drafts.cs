using System.Text.Json.Nodes;
using Raval.Core.Auth;

namespace Raval.Core.Ai;

// What the form agent («ساخت فرم از توصیف») and the process agent («ساخت پیش‌نویس فرایند») know of the organisation
// (docs/spec/COMPOSER.md §9). The composer implements both; the forms and processes modules ask through these contracts, so that
// a field, a list, a form or a process the organisation already has is used or named, never made twice, and the people, groups and
// roles a description names are found. Everything is read as the person asking may read it.

/// <summary>What the organisation has for one description of a form.</summary>
public interface IFormDrafts
{
    Task<IFormDraft> Open(UserContext who, Guid workspaceId, string description, CancellationToken ct = default);
}

public interface IFormDraft
{
    /// <summary>Known fields, forms and lists like the description, one per line, the likeliest first: for the model's prompt
    /// (names only; what a sensitive field may hold is not told).</summary>
    string Hints { get; }

    /// <summary>What the rules read in the description: its title at least, and the information it lists.</summary>
    FormOutline Said { get; }

    /// <summary>A model's outline with everything the description lists in it — under its own words, with the choices it gives and what it
    /// says is optional — and the labels the model added that the description does not say.</summary>
    (FormOutline Outline, IReadOnlyList<string> Added) Complete(FormOutline proposed);

    /// <summary>The outline as a form: every field the organisation knows by that name is that field (its key, type, choices, checks
    /// and sensitivity), a choice from a list it has points to that list; the forms like it are named.</summary>
    DraftedForm Make(FormOutline outline);
}

/// <summary>A form in outline.</summary>
/// <param name="Unread">What the description says that is not in it.</param>
public sealed record FormOutline(string Title, IReadOnlyList<OutlineSection> Sections, IReadOnlyList<string> Unread)
{
    public IEnumerable<OutlineField> Fields => Sections.SelectMany(s => s.Fields);

    /// <summary>It lists the form's information and nothing it says is left: no model could add to it but guesses.</summary>
    public bool Whole => Unread.Count == 0 && Fields.Skip(1).Any();
}

public sealed record OutlineSection(string? Title, IReadOnlyList<OutlineField> Fields);

/// <param name="List">The title of the organisation's list it is chosen from.</param>
/// <param name="Key">A Latin key proposed for it; the organisation's own field keeps its key.</param>
/// <param name="Min">The least a number may be, and <paramref name="Max"/> the most; money in rials.</param>
/// <param name="MinLength">The fewest letters or digits, and <paramref name="MaxLength"/> the most.</param>
/// <param name="Default">What stands there at first, as the person says it (a choice, a number, «بله», «امروز»).</param>
/// <param name="Formula">How it is worked out from the other fields, their labels in brackets («[تعداد] * [قیمت واحد]»): nobody enters it.</param>
/// <param name="Check">How it must stand to another field («&gt;= [تاریخ شروع]»).</param>
/// <param name="Columns">grid: what each of its rows holds («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»).</param>
/// <param name="When">It is asked only when this holds of other fields («[نوع مرخصی] = استعلاجی»).</param>
public sealed record OutlineField(string Label, string Type = "text", bool Required = false, IReadOnlyList<string>? Options = null, string? Help = null, string? List = null, string? Key = null,
    decimal? Min = null, decimal? Max = null, int? MinLength = null, int? MaxLength = null, string? Default = null, string? Formula = null, string? Check = null, IReadOnlyList<OutlineField>? Columns = null, string? When = null);

/// <param name="Reused">Labels of the fields taken from the organisation's own.</param>
/// <param name="Similar">Its published forms like this one, the likest first.</param>
/// <param name="Notes">What was decided, for the person.</param>
public sealed record DraftedForm(string Title, JsonObject Schema, IReadOnlyList<string> Reused, IReadOnlyList<SimilarForm> Similar, IReadOnlyList<string> Notes);

/// <param name="Shared">How many of the described fields it has.</param>
public sealed record SimilarForm(Guid Id, string Key, string Title, int Shared);

/// <summary>A process drafted from a description, for the designer: nothing is saved.</summary>
public interface IProcessDrafts
{
    Task<ProcessDraft> Draft(UserContext who, ProcessDraftRequest request, CancellationToken ct = default);
}

/// <param name="WorkspaceId">Whose decision tables and references count; null when the draft is of no workspace yet.</param>
/// <param name="UseAi">A model may be asked for what the rules cannot read.</param>
/// <param name="ProcessId">The process being designed, when there is one: it is not one like itself.</param>
public sealed record ProcessDraftRequest(string Description, string? Name, Guid? WorkspaceId, bool UseAi, Guid? ProcessId = null);

/// <param name="Ai">A model's answer is in it.</param>
/// <param name="Notes">What was decided or left open, for the person: whom it could not find, the information no form holds yet, the
/// processes like it.</param>
/// <param name="Variables">Information the steps enter and the conditions compare that is in no form yet: key, label, type.</param>
/// <param name="Similar">Processes like it that the person may see.</param>
public sealed record ProcessDraft(string Xml, string Name, bool Ai, IReadOnlyList<string> Notes, JsonArray Variables, IReadOnlyList<SimilarProcessDraft> Similar);

public sealed record SimilarProcessDraft(Guid Id, string Key, string Name);
