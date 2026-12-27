using System.Globalization;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>Deadlines and waits by a day the case knows, and what a case does by itself when somebody is late (docs/spec/COMPOSER.md §3.4).</summary>
internal sealed partial class CompileRun
{
    /// <summary>A moment as the engine works it out (an expression over the case's variables), and in words for the preview.</summary>
    private sealed record WorkedDay(string Expr, string Text);

    /// <summary>
    /// A day of the case as an expression: of a date, the end of that day for a deadline and its beginning for a wait; of a time, that time. So long before or after it is counted in
    /// calendar days. Where the information may be empty the deadline is none and the wait is over. What cannot be a day (or is not entered before the step) is told, and null.
    /// </summary>
    /// <param name="s">The step it is of; null: the whole case, which knows what the start form holds.</param>
    private WorkedDay? Moment(PlanMoment m, StepInfo? s, string what, bool wait)
    {
        double days = 0;
        var length = "";
        if (m.Shift is not null)
        {
            if (!IsoDuration.TryParse(m.Shift, out var by) || by.IsZero)
            {
                Error("bad_duration", $"{what} «{m}» درست نیست؛ پیش یا پس از یک تاریخ با مدتی به قالب ISO 8601 نوشته می‌شود (مثل «[تاریخ سفر] - P3D»).", s?.Id);
                return null;
            }
            days = by.Approximate.TotalDays * (m.Before ? -1 : 1);
            length = CompileText.Duration(by, false);
            if (by.Months > 0 || by.Years > 0) Info($"{what}: هر ماه ۳۰ روز و هر سال ۳۶۵ روز حساب شد.", s?.Id);
        }
        // (the day after a day is when that day is over)
        var over = wait && days == 1;
        if (ComposerText.Norm(m.Label) == PlanMoment.Today)
            return wait ? new($"addDays(today(), {Days(days)})", over ? "تا پایان همان روز" : $"تا {length} بعد") : new(days == 0 ? "today() + \"T23:59\"" : $"addDays(today(), {Days(days)}) + \"T23:59\"", days == 0 ? "تا پایان همان روز" : $"تا {length} بعد");
        if (FieldNamed(m.Label, out _) is not { } f)
        {
            Warning($"{what} به «{m.Label}» بسته شده که در فرم‌ها نیست؛ {(wait ? "انتظاری" : "مهلتی")} گذاشته نشد.", s?.Id);
            return null;
        }
        var number = FieldTypes.Numeric.Contains(f.Type);
        if (f.Type is not ("date" or "datetime") && !(number && !wait && days == 0))
        {
            Warning($"{what} به «{f.Label}» بسته شده که تاریخ نیست؛ {(wait ? "انتظاری" : "مهلتی")} گذاشته نشد.", s?.Id);
            return null;
        }
        if (!f.AtStart && (s is null || !f.FilledBy.Any(s.Before.Contains)))
        {
            Warning($"«{f.Label}» {(s is null ? "در آغاز پرونده" : $"پیش از «{s.Name}»")} وارد نمی‌شود؛ {(wait ? "انتظاری" : "مهلتی")} گذاشته نشد.", s?.Id);
            return null;
        }
        var k = f.Key;
        // (part of a day before a date is the day before it)
        if (f.Type == "date") days = days < 0 ? Math.Floor(days) : Math.Ceiling(days);
        var at = days == 0 ? k : $"addDays({k}, {Days(days)})";
        if (f.Type == "date" && !wait) at = days == 0 ? $"addDays({k}, 0) + \"T23:59\"" : at + " + \"T23:59\"";
        if (s is null || !Guaranteed(f, s)) at = $"(typeof {k} !== \"undefined\" && {k}) ? {at} : {(wait ? "now()" : "\"\"")}";
        var side = m.Before ? "پیش از" : "پس از";
        var text = number ? $"«{f.Label}»" : days == 0 ? f.Type == "date" && !wait ? $"تا پایان روز «{f.Label}»" : $"تا «{f.Label}»" : over && f.Type == "date" ? $"تا پایان روز «{f.Label}»" : $"تا {length} {side} «{f.Label}»";
        return new(at, text);
        // (hours as a share of the day: the helper counts days)
        static string Days(double n) => n == Math.Floor(n) ? n.ToString("0", CultureInfo.InvariantCulture) : (n * 24 is var h && h == Math.Floor(h) ? $"{h.ToString("0", CultureInfo.InvariantCulture)} / 24" : $"{Math.Round(n * 1440).ToString("0", CultureInfo.InvariantCulture)} / 1440");
    }

    /// <summary>What a timer of the model waits for: a length of time, or a day of the case (<see cref="BpmnWriter.DateValue"/>).</summary>
    private string WaitFor(StepInfo s)
    {
        if (PlanMoment.Of(s.Plan.Wait) is not { } m) return WaitDuration(s);
        if (Moment(m, s, $"زمان انتظار «{s.Name}»", wait: true) is not { } day)
        {
            // (a warning says why: nothing is waited for)
            return "PT0S";
        }
        s.DueText = day.Text;
        return BpmnWriter.DateValue("${" + day.Expr + "}");
    }

    /// <summary>
    /// «اگر تا ۵ روز نظر نداد، درخواست خودکار رد شود»، «… تأیید شده تلقی می‌شود»: a timer on the task itself. When it comes the task is taken back, and the case ends or goes on
    /// without it. It counts working time from the task's beginning, as the deadline does, or is the day the deadline is.
    /// </summary>
    private void Timeouts()
    {
        foreach (var s in _all.Where(x => x.Person && ByItself(x) is not null))
        {
            var e = s.Plan.Escalation!;
            var after = After(e, s, $"زمان پایان خودکار «{s.Name}»");
            if (after is null && !string.IsNullOrWhiteSpace(e.After) && PlanMoment.Of(e.After) is null) continue;
            if (s.DueBy is { } by)
            {
                if (after is not null) Warning($"«{s.Name}» در پایان مهلتش خودکار بسته می‌شود، نه {CompileText.Duration(after.Value, true)} پس از آن: مهلتش یک تاریخ است.", s.Id);
                s.Timeout = BpmnWriter.DateValue("${" + (Conditional(by) ? $"({by}) || addDays(now(), 3650)" : by) + "}");
            }
            else if (s.Due is { } due) s.Timeout = (after is { } a ? Sum(due, a) : due).ToString();
            else if (after is { } only) s.Timeout = only.ToString();
            else
            {
                Warning($"گفته شده «{s.Name}» اگر دیر شد {(ByItself(s) == "end" ? "پرونده بسته شود" : "بدون آن ادامه یابد")}، اما مهلتی ندارد؛ گذاشته نشد.", s.Id);
                continue;
            }
            s.Late.Add($"اگر {(s.DueBy is null && s.Due is null ? $"تا {CompileText.Duration(after!.Value, true)}" : "در مهلت")} انجام نشد، {(ByItself(s) == "end" ? "پرونده خودکار پایان می‌یابد" : "خودکار به مرحلهٔ بعد می‌رود")}");
        }
        static bool Conditional(string expr) => expr.StartsWith("(typeof ", StringComparison.Ordinal);
    }

    /// <summary>What the case does by itself when a step is late: «end» or «continue»; null where somebody is told or gets it.</summary>
    private static string? ByItself(StepInfo s) => (s.Plan.Escalation?.Action ?? "").Trim().ToLowerInvariant() switch { "end" => "end", "continue" => "continue", _ => null };

    private string? _late;

    /// <summary>The timer on a task that closes it by itself, and where the case goes then.</summary>
    private void Timer(StepInfo s, string taskId, List<Exit> exits, bool inParallel)
    {
        if (s.Timeout is not { } value) return;
        var timer = AddNode(Fresh($"Event_{s.Id}_late"), "boundaryTimer", "پایان مهلت", new System.Text.Json.Nodes.JsonObject { ["businessTime"] = true }, s);
        (timer.AttachedTo, timer.Value) = (taskId, value);
        if (ByItself(s) == "continue") { exits.Add(new Exit(timer.Id)); return; }
        var end = inParallel ? AddNode(Fresh($"EndEvent_{s.Id}_late"), "terminateEnd", "مهلت گذشت", null, null).Id : _late ??= AddNode(Fresh("EndEvent_Late"), "end", "مهلت گذشت", null, null).Id;
        Flow(timer.Id, end);
    }
}
