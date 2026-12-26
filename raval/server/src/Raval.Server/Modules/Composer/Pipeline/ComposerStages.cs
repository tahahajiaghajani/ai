using Raval.Modules.Composer.Store;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>
/// The composer's stages (docs/spec/COMPOSER.md §2), one per run of the job, with the Persian labels the page shows and
/// the state of each for the progress steps. The pipeline is not linear — compile runs again after each repair round and
/// after the review's extra round — so a stage's state is read from where the composition is now and what its state
/// says has happened, not from its position alone.
/// </summary>
public static class ComposerStages
{
    public const string Gather = "gather";
    public const string Structure = "structure";
    public const string Forms = "forms";
    public const string Compile = "compile";
    public const string Repair = "repair";
    public const string Review = "review";
    /// <summary>Finished (status questions or ready).</summary>
    public const string Done = "done";

    /// <summary>Rounds of automatic repair after a compile (the review's extra round comes on top).</summary>
    public const int MaxRepairRounds = 2;

    /// <summary>The stages the page lists, in order.</summary>
    public static readonly string[] Listed = [Gather, Structure, Forms, Compile, Repair, Review];

    public static string Label(string? stage) => stage switch
    {
        Gather => "آماده‌سازی",
        Structure => "طراحی مراحل و مسئولان",
        Forms => "طراحی فرم‌ها و فیلدها",
        Compile => "ساخت و بررسی فرایند",
        Repair => "اصلاح خودکار",
        Review => "بازبینی نهایی",
        Done => "پایان",
        ComposerStore.CommitStage => "ساخت فرایند و فرم‌ها",
        _ => "",
    };

    /// <summary>done | running | pending | skipped of each listed stage.</summary>
    public static List<object> States(CompositionRow row, ComposerState state)
    {
        var finished = row.Status is CompositionStatus.Questions or CompositionStatus.Ready or CompositionStatus.Committed;
        var current = finished ? Done : row.Stage ?? Gather;
        var working = row.Status == CompositionStatus.Running;
        // no model in this run of the pipeline (or answers alone): repair and review do not happen
        var noAi = state.NoAi || state.AnswersOnly;
        var at = Array.IndexOf(Listed, current);
        var list = new List<object>();
        foreach (var key in Listed)
        {
            string s;
            if (key == current) s = working ? "running" : "pending";
            else if (finished) s = key switch
            {
                Repair => state.RepairCalls > 0 ? "done" : "skipped",
                // (a plan the rules read is checked by them: no critic reads it again)
                Review => state.Reviewed && !state.FromText ? "done" : "skipped",
                _ => "done",
            };
            else s = key switch
            {
                // gather, structure and forms come once, before everything else
                Gather or Structure or Forms => at > Array.IndexOf(Listed, key) ? "done" : "pending",
                // compile runs again after each repair round and after the review: done while those run, pending before
                Compile => current is Repair or Review ? "done" : "pending",
                Repair => state.RepairCalls > 0 ? "done" : noAi || state.FromText ? "skipped" : "pending",
                Review => state.FromText ? "skipped" : state.Reviewed ? "done" : noAi ? "skipped" : "pending",
                _ => "pending",
            };
            list.Add(new { key, label = Label(key), state = s });
        }
        return list;
    }
}
