using System.Globalization;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>Deadlines and waits by a day the case knows, and what a case does by itself when somebody is late (docs/spec/COMPOSER.md §3.4).</summary>
internal sealed partial class CompileRun
{
    /// <summary>A moment as the engine works it out (an expression over the case's variables), and in words for the preview.</summary>
    /// <param name="Length">Of a deadline that is so many days: the same as a length of time, which is what a timer takes.</param>
    private sealed record WorkedDay(string Expr, string Text, string? Length = null);

    /// <summary>Most days a moment may lie before or after a day of the case, and a message may be counted by (what the engine takes as a number of days): more is no time anybody means, and no date.</summary>
    private const int MostDays = 3650;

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
            if (!IsoDuration.TryParse(m.Shift, out var by) || by.IsZero || by.Years * 365d + by.Months * 30d + by.Weeks * 7d + by.Days + by.Hours / 24d + by.Minutes / 1440d + by.Seconds / 86400 > MostDays)
            {
                Error("bad_duration", $"{what} «{m}» درست نیست؛ پیش یا پس از یک تاریخ با مدتی به قالب ISO 8601 نوشته می‌شود (مثل «[تاریخ سفر] - P3D») و از ده سال بیشتر نیست.", s?.Id);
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
        var (f, hour) = DayNamed(m.Label);
        if (f is null)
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
        // (a time of the day that is not known by then says nothing: the whole day is meant)
        if (hour is not null && !hour.AtStart && (s is null || !hour.FilledBy.Any(s.Before.Contains))) hour = null;
        var day = f.Type == "date" && hour is null;
        // (part of a day before a date is the day before it)
        if (day) days = days < 0 ? Math.Floor(days) : Math.Ceiling(days);
        var from = hour is null ? k : $"addDays({k}, 0) + \"T\" + {(s is not null && Guaranteed(hour, s) ? hour.Key : $"((typeof {hour.Key} !== \"undefined\" && {hour.Key}) || \"{(wait ? "00:00" : "23:59")}\")")}";
        var at = days == 0 ? from : $"addDays({from}, {Days(days)})";
        if (day && !wait) at = days == 0 ? $"addDays({k}, 0) + \"T23:59\"" : at + " + \"T23:59\"";
        var sure = s is not null && Guaranteed(f, s);
        string Known(string value, string none) => sure ? value : $"(typeof {k} !== \"undefined\" && {k}) ? {value} : {none}";
        var side = m.Before ? "پیش از" : "پس از";
        var name = hour is null ? f.Label : PersianText.Clean(m.Label);
        var text = number ? $"«{name}»" : days == 0 ? day && !wait ? $"تا پایان روز «{name}»" : $"تا «{name}»" : over && day ? $"تا پایان روز «{name}»" : $"تا {length} {side} «{name}»";
        // (whole days, none fewer than none: as the engine reads a number)
        return new(Known(at, wait ? "now()" : "\"\""), text, number ? Known($"\"P\" + Math.max(0, Math.ceil({k})) + \"D\"", $"\"P{MostDays}D\"") : null);
        // (hours as a share of the day: the helper counts days)
        static string Days(double n) => n == Math.Floor(n) ? n.ToString("0", CultureInfo.InvariantCulture) : (n * 24 is var h && h == Math.Floor(h) ? $"{h.ToString("0", CultureInfo.InvariantCulture)} / 24" : $"{Math.Round(n * 1440).ToString("0", CultureInfo.InvariantCulture)} / 1440");
    }

    /// <summary>
    /// The field some words name as a day. «تاریخ و ساعت حرکت» of a form that asks «تاریخ حرکت» and «ساعت حرکت» apart is that day, with the time of it beside; everything else is what
    /// a condition would find by the name.
    /// </summary>
    private (FieldInfo? Day, FieldInfo? Hour) DayNamed(string label)
    {
        var one = FieldNamed(label, out _);
        if (one is { Type: "datetime" } || ComposerText.Words(label) is not [var a, "و", var b, .. var of] || !(a is "تاریخ" or "روز" && b is "ساعت" or "زمان" || a is "ساعت" or "زمان" && b is "تاریخ" or "روز")) return (one, null);
        FieldInfo? Of(string type, params string[] called) => called.Select(x => FieldNamed(string.Join(' ', [x, .. of]), out _)).FirstOrDefault(f => f?.Type == type);
        return Of("date", "تاریخ", "روز") is { } day ? (day, Of("time", "ساعت", "زمان")) : (one, null);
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
    /// without it. It counts working time from the task's beginning, as the deadline does (also one that is as many days as were entered), or is the day the deadline is.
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
                if (after is not null) Warning($"«{s.Name}» در پایان مهلتش خودکار بسته می‌شود، نه {CompileText.Duration(after.Value, true)} پس از آن: مهلتش {(s.DueIn is null ? "یک تاریخ" : "تعداد روزی")} است{(s.DueIn is null ? "" : " که وارد می‌شود")}.", s.Id);
                s.Timeout = s.DueIn is { } days ? "${" + days + "}" : BpmnWriter.DateValue("${" + (Conditional(by) ? $"({by}) || addDays(now(), {MostDays})" : by) + "}");
            }
            else if ((s.Due is { } due ? after is { } a ? Sum(due, a) : due : after) is { } closed) (s.Timeout, s.ClosedAfter) = (closed.ToString(), closed);
            else
            {
                Warning($"گفته شده «{s.Name}» اگر دیر شد {(ByItself(s) == "end" ? "پرونده بسته شود" : "بدون آن ادامه یابد")}، اما مهلتی ندارد؛ گذاشته نشد.", s.Id);
                continue;
            }
            s.Late.Add($"اگر {(s.DueBy is null && s.Due is null ? $"تا {CompileText.Duration(after!.Value, true)}" : "در مهلت")} انجام نشد، {(Deemed(s), ByItself(s)) switch { ("reject", _) => "ردشده به شمار می‌آید و همان راهِ رد را می‌رود", (_, "end") => "پرونده خودکار پایان می‌یابد", ("approve", _) => "تأییدشده به شمار می‌آید و خودکار به مرحلهٔ بعد می‌رود", _ => "خودکار به مرحلهٔ بعد می‌رود" }}");
        }
        static bool Conditional(string expr) => expr.StartsWith("(typeof ", StringComparison.Ordinal);
    }

    /// <summary>What the case does by itself when a step is late: «end» or «continue»; null where somebody is told or gets it.</summary>
    private static string? ByItself(StepInfo s) => (s.Plan.Escalation?.Action ?? "").Trim().ToLowerInvariant() switch { "end" => "end", "continue" => "continue", _ => null };

    /// <summary>
    /// «تأیید شده تلقی شود»، «خودکار رد شود» where the text also says what a yes or a no leads to («در صورت تأیید …»، «اگر رد شد …»): nobody has answered, and the steps that ask for the
    /// answer are to find the one silence is taken for («approve»، «reject»). Null where nothing asks, and where a refusal is no way on: then the case ends, or goes on without them.
    /// </summary>
    private string? Deemed(StepInfo s) => s.Kind != StepKinds.Approval
        || !Reading.TextEvidence.Conditions(PlanParser.Flatten(plan.Steps)).Any(c => !string.IsNullOrWhiteSpace(c.Step) && StepById(c.Step) == s) ? null
        : ByItself(s) == "continue" ? "approve" : ByItself(s) == "end" && (s.Plan.OnReject ?? "").Trim().ToLowerInvariant() == "continue" ? "reject" : null;

    /// <summary>What the engine keeps of an answer somebody gave, of one nobody gave in time: read by the conditions as any other.</summary>
    private static string TakenAs(string answer, string taskId) =>
        $"return {{ outcome: \"{answer}\", tasks: Object.assign({{}}, vars.tasks, {{ {taskId}: {{ outcome: \"{answer}\", by: null, onBehalfOf: null, at: now(), comment: null, timedOut: true }} }}) }};";

    private string? _late;

    /// <summary>The timer on a task that closes it by itself, and where the case goes then.</summary>
    private void Timer(StepInfo s, string taskId, List<Exit> exits, bool inParallel)
    {
        if (s.Timeout is not { } value) return;
        var timer = AddNode(Fresh($"Event_{s.Id}_late"), "boundaryTimer", "پایان مهلت", new System.Text.Json.Nodes.JsonObject { ["businessTime"] = true }, s);
        (timer.AttachedTo, timer.Value) = (taskId, value);
        var answer = Deemed(s);
        if (answer is not null || ByItself(s) == "continue")
        {
            var last = timer.Id;
            if (answer is not null)
            {
                var taken = AddNode(Fresh($"Activity_{s.Id}_late"), "scriptTask", answer == "approve" ? "بی‌پاسخ: تأییدشده" : "بی‌پاسخ: ردشده", null, s);
                taken.Value = TakenAs(answer, taskId);
                Flow(timer.Id, last = taken.Id);
            }
            exits.Add(new Exit(last));
            return;
        }
        var end = inParallel ? AddNode(Fresh($"EndEvent_{s.Id}_late"), "terminateEnd", "مهلت گذشت", null, null).Id : _late ??= AddNode(Fresh("EndEvent_Late"), "end", "مهلت گذشت", null, null).Id;
        Flow(timer.Id, end);
    }
}
