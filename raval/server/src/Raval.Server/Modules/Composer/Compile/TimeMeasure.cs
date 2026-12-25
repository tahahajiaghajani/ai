namespace Raval.Modules.Composer.Compile;

/// <summary>
/// The units a length of time is counted in («یک سال», «شش ماه», «۱۰ روز»). A number field holds a number alone: conditions over one field that
/// name different units are compared in one, the smallest they name — a year is twelve months, a month thirty days, a year 365.
/// </summary>
internal static class TimeMeasure
{
    private static readonly (string Unit, decimal Minutes)[] Units = [("دقیقه", 1), ("ساعت", 60), ("روز", 1_440), ("هفته", 10_080), ("ماه", 43_200), ("سال", 525_600)];

    /// <summary>The unit a text counts time in, null when it names none.</summary>
    public static string? Of(string? text) => ComposerText.Words(text).LastOrDefault(w => Units.Any(u => u.Unit == w));

    /// <summary>How many of one unit are in another.</summary>
    public static decimal Factor(string from, string to) => from == to ? 1 : (from, to) switch
    {
        ("سال", "ماه") => 12, ("ماه", "سال") => 1m / 12,
        _ => Units.First(u => u.Unit == from).Minutes / Units.First(u => u.Unit == to).Minutes,
    };

    /// <summary>A unit in minutes, for two lengths to be told apart: a year is its twelve months.</summary>
    public static decimal Minutes(string unit) => unit == "سال" ? 12 * Factor("ماه", "دقیقه") : Factor(unit, "دقیقه");

    public static string? Smallest(IEnumerable<string> units) => units.MinBy(x => Array.FindIndex(Units, u => u.Unit == x));
}
