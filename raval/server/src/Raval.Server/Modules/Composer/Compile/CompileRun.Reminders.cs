using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Compile;

/// <summary>Messages while a step waits to be done, in the engine's shapes (docs/spec/COMPOSER.md §3.4), and in words what happens when it is late.</summary>
internal sealed partial class CompileRun
{
    /// <summary>Most messages of one step.</summary>
    private const int MaxReminders = 6;
    /// <summary>«هر روز»: until the step is done — as many times as the engine lets one be said.</summary>
    private const int Again = 100;
    /// <summary>The longest a message is counted by, in days: ten years, as the engine takes a deadline given in days.</summary>
    private const int MostDays = 3650;

    /// <summary>When a message goes, as a level of the engine («goal» is the time the deadline is said to come near), and in words.</summary>
    private sealed record MessageTime(string On, IsoDuration? After, string Text);

    /// <summary>
    /// The plan's reminders: before the deadline at the task's goal (the engine tells whoever has the task then), so long after it began a reminder of the engine's or, for
    /// somebody else, an escalation level that only tells.
    /// </summary>
    private async Task Reminders()
    {
        foreach (var s in _all.Where(x => x.Person && x.Plan.Reminders.Count > 0))
            for (var i = 0; i < s.Plan.Reminders.Count && i < MaxReminders; i++)
            {
                ct.ThrowIfCancellationRequested();
                var r = s.Plan.Reminders[i];
                IsoDuration? every = null;
                if (!string.IsNullOrWhiteSpace(r.Every) && (every = Length(r.Every, $"فاصلهٔ یادآوری «{s.Name}»", s)) is null) continue;
                if (WhenOf(r, s, every) is not { } when) continue;
                // («هر روز» until it is done, or closed by itself: what begins as it is closed is said once)
                if (every is { } next && when.On == "deadline" && AfterClosing(s, new("pastDeadline", next, "")))
                {
                    (every, when) = (null, WhenOf(r, s, null)!);
                    Info($"«{s.Name}» {ClosesAt(s)} خودکار بسته می‌شود؛ پیام {when.Text} یک بار فرستاده می‌شود.", s.Id);
                }
                var again = every is { } e ? new JsonObject { ["repeat"] = e.ToString(), ["times"] = Again } : [];
                var holder = !r.Manager && IsSystemActor(r.To);
                if (AfterClosing(s, when))
                {
                    Warning($"«{s.Name}» {ClosesAt(s)} خودکار بسته می‌شود و از آن پس کار کسی نیست؛ {(holder ? "یادآوری به انجام‌دهنده" : r.Manager ? "خبر به مدیر انجام‌دهنده" : $"خبر به «{PlanParser.Said(r.To)}»")} ({when.Text}) هرگز فرستاده نمی‌شد و گذاشته نشد. اگر باید خبردار شود، زمانی تا همان هنگام بگویید.", s.Id);
                    continue;
                }
                if (holder)
                {
                    s.Late.Add($"{when.Text} به انجام‌دهنده یادآوری می‌شود");
                    // (the engine tells whoever has it that the deadline comes near)
                    if (when.On == "goal") continue;
                    var from = when.On == "start" ? when.After : s.Due is { } due ? when.After is { } past ? Sum(due, past) : due : null;
                    if (from is { } after)
                    {
                        var own = new JsonObject { ["after"] = after.ToString(), ["businessTime"] = true };
                        foreach (var (k, v) in again.ToList()) own[k] = v!.DeepClone();
                        (s.Reminders ??= []).Add(own);
                        continue;
                    }
                }
                else s.Late.Add($"{when.Text} به {(r.Manager ? TheirManager(s) : $"«{PlanParser.Said(r.To)}»")} خبر داده می‌شود");
                var level = new JsonObject { ["on"] = when.On, ["action"] = "notify", ["label"] = $"{(holder ? "یادآوری" : "اعلان")} {when.Text}" };
                if (when.After is { } a) level["after"] = a.ToString();
                foreach (var (k, v) in again) level[k] = v!.DeepClone();
                // (the engine tells the manager of whoever has the task where a level names nobody; in its queue, the manager its people share)
                foreach (var to in r.Manager ? [null] : holder ? [s.Assignment] : await Reached(r.To!, $"{s.Id}.reminder{i + 1}", s, over: false))
                {
                    var one = level.DeepClone().AsObject();
                    if (to is not null) one["to"] = to.DeepClone();
                    else one["queueManager"] = true;
                    (s.Escalations ??= []).Add(one);
                }
            }
    }

    /// <summary>
    /// Whom the engine tells where a level names nobody, in words: the manager of whoever has the work. Work that still waits for one of a role, a group or a unit to take it is nobody's
    /// yet: then it is the manager they share, and where they share none the manager of whoever asked.
    /// </summary>
    private string TheirManager(StepInfo s) => "مدیر انجام‌دهنده" + (Rule(s.Assignment) is "candidates" or "roleInUnit" or "initiatorRole"
        || Rule(s.Assignment) == "variable" && _forms.SelectMany(f => f.Fields).Any(f => f.Type == "orgUnit" && f.Key == s.Assignment!["variable"]?.GetValue<string>())
            ? " (تا کسی کار را برنداشته، مدیر مشترک آن افراد و اگر مدیر مشترکی ندارند مدیر درخواست‌دهنده)" : "");

    /// <summary>
    /// Whether a message would only come once its step is closed by itself (<see cref="Timeouts"/>): «اگر تا ۵ روز تأیید نکرد خودکار رد شود. اگر ۲ روز از مهلت گذشت به بازرس اطلاع داده شود».
    /// The task is taken back by then, and nothing that waits for it goes. What comes at that very moment still does.
    /// </summary>
    private static bool AfterClosing(StepInfo s, MessageTime when)
    {
        if (s.Timeout is null) return false;
        // (closed on the day its deadline is: how long since the step began that is nobody knows)
        if (s.ClosedAfter is not { } closed) return when.On == "pastDeadline";
        return when.On switch
        {
            "start" => Days(when.After),
            "pastDeadline" => Days(s.Due) + Days(when.After),
            _ => 0,
        } > Days(closed);

        // in working days, near enough to tell which comes first: a week is six of them, a day eight hours
        static double Days(IsoDuration? d) => d is not { } x ? 0 : x.Years * 365d + x.Months * 30d + x.Weeks * 6d + x.Days + (x.Hours + x.Minutes / 60d + x.Seconds / 3600) / 8;
    }

    /// <summary>When a step is closed by itself, in words.</summary>
    private static string ClosesAt(StepInfo s) => s.Due is null && s.DueBy is null ? $"{CompileText.Duration(s.ClosedAfter!.Value, true)} پس از رسیدن کار"
        : s is { Due: { } due, ClosedAfter: { } closed } && Less(closed, due) is { } more ? $"{CompileText.Duration(more, true)} پس از پایان مهلتش" : "در پایان مهلتش";

    /// <summary>How long before or after something a message goes; what is longer than <see cref="MostDays"/> is told as what is no length of time.</summary>
    private IsoDuration? Length(string text, string what, StepInfo s)
    {
        var by = Duration(text, what, s.Id);
        if (by is not { } length || length.Approximate.TotalDays <= MostDays) return by;
        Error("bad_duration", $"{what} «{text}» درست نیست؛ از ده سال بیشتر است.", s.Id);
        return null;
    }

    private MessageTime? WhenOf(PlanReminder r, StepInfo s, IsoDuration? every)
    {
        var again = every is { } e ? $"هر {(CompileText.Duration(e, true) is var said && said.StartsWith("۱ ", StringComparison.Ordinal) && !said.Contains(" و ", StringComparison.Ordinal) ? said[2..] : said)}" : "";
        string Then(string from) => every is null ? from : $"{from}، {again}";
        if (PlanMoment.Of(r.At) is not { } m)
        {
            if (string.IsNullOrWhiteSpace(r.At))
            {
                if (every is null) Warning($"گفته نشده یادآوری «{s.Name}» کی فرستاده شود؛ گذاشته نشد.", s.Id);
                return every is null ? null : new("start", every, again);
            }
            return Length(r.At, $"زمان یادآوری «{s.Name}»", s) is { } after ? new("start", after, Then($"{CompileText.Duration(after, true)} پس از رسیدن کار")) : null;
        }
        // («[مهلت پاسخ] - P2D» of a step that is due by «مهلت پاسخ»: two days before its deadline)
        if (ComposerText.Norm(m.Label) != PlanMoment.Deadline && s.DueBy is not null && PlanMoment.Of(s.Plan.Due) is { } own && (PlanParser.SameLabel(own.Label, m.Label) || FieldNamed(m.Label, out _) is { } day && day == FieldNamed(own.Label, out _)) && m.FromDeadline(own) is { } its) m = its;
        if (ComposerText.Norm(m.Label) != PlanMoment.Deadline)
        {
            Warning($"یادآوری «{s.Name}» به «{m.Label}» بسته شده؛ یادآوری از رسیدن کار یا از پایان مهلت آن شمرده می‌شود و این یکی گذاشته نشد.", s.Id);
            return null;
        }
        if (s.Due is null && s.DueBy is null)
        {
            Warning($"«{s.Name}» مهلت ندارد؛ یادآوری {(m is { Shift: not null, Before: true } ? "پیش از پایان مهلت" : "پایان مهلت")} گذاشته نشد.", s.Id);
            return null;
        }
        if (m.Shift is null) return new("deadline", null, Then("در پایان مهلت"));
        if (Length(m.Shift, $"زمان یادآوری «{s.Name}»", s) is not { } by) return null;
        var words = $"{CompileText.Duration(by, true)} {(m.Before ? "پیش" : "پس")} از پایان مهلت";
        if (!m.Before) return new("pastDeadline", by, Then(words));
        if (s.Due is { } whole && by.Approximate >= whole.Approximate) Warning($"مهلت «{s.Name}» {CompileText.Duration(whole, true)} است؛ یادآوری {words} همان ابتدای کار فرستاده می‌شود.", s.Id);
        // the deadline comes near once: a second message before it counts from the beginning, where that is known
        if (s.WarnBefore is null || s.WarnBefore.Value.Equals(by))
        {
            s.WarnBefore = by;
            if (every is not null) Info($"یادآوری «{s.Name}» {words} یک بار فرستاده می‌شود.", s.Id);
            return new("goal", null, words);
        }
        if (s.Due is { } due && Less(due, by) is { } rest) return new("start", rest, words);
        Warning($"برای «{s.Name}» یک یادآوری پیش از پایان مهلت گذاشته شد؛ یادآوری {words} گذاشته نشد.", s.Id);
        return null;
    }

    /// <summary>So much less, where both are counted alike («۵ روز» less «۲ روز»); null for anything else.</summary>
    private static IsoDuration? Less(IsoDuration all, IsoDuration by)
    {
        var rest = new IsoDuration(all.Years - by.Years, all.Months - by.Months, all.Weeks - by.Weeks, all.Days - by.Days, all.Hours - by.Hours, all.Minutes - by.Minutes, all.Seconds - by.Seconds);
        return rest is { Years: >= 0, Months: >= 0, Weeks: >= 0, Days: >= 0, Hours: >= 0, Minutes: >= 0, Seconds: >= 0 } && !rest.IsZero ? rest : null;
    }

    /// <summary>
    /// Whom something about a late step reaches, as rules of the engine: one for each who is told («به مدیر مالی و معاون شعبه»), one for whoever of them takes the work over;
    /// null: nobody named, or found — the performer's manager.
    /// </summary>
    private async Task<List<JsonObject?>> Reached(PlanActor to, string key, StepInfo s, bool over)
    {
        if (!over && to.Or is { Count: > 0 })
        {
            var each = new List<JsonObject?>();
            var asked = false;
            foreach (var one in Alternatives(to, s))
            {
                var r = await Each(one, key, s, asked);
                if (r.Rule is { } its) each.Add(its);
                else asked = true;
            }
            if (each.Count == 0) Warning($"«{PlanParser.Said(to)}» برای پیگیری «{s.Name}» پیدا نشد؛ به مدیر انجام‌دهنده می‌رسد.", s.Id);
            return each.Count > 0 ? each : [null];
        }
        // «اگر پاسخ نداد به مدیر آن واحد هشدار داده شود»: of the unit the case names
        if (to.Or is not { Count: > 0 } && (await InUnitOfField(s, to, key) ?? OfField(s, to, key) ?? ManagerOfField(s, to, key)) is { } ofCase) return [ofCase.Rule];
        var resolution = to.Or is { Count: > 0 } ? await OneOf(to, key, s, $"شرح می‌گوید اگر «{s.Name}» دیر شد به «{{0}}» سپرده شود. ", "کار را بگیرد") : await Resolve(to, key, s);
        if (resolution.Rule is { } rule && Rule(rule) == "sameAs" && s.Before.All(b => !b.Person || b.NodeId != (rule["nodeId"] is JsonValue nv && nv.TryGetValue<string>(out var nid) ? nid : null)))
            Warning($"پیگیری «{s.Name}» به انجام‌دهندهٔ مرحله‌ای سپرده شده که پیش از آن انجام نمی‌شود؛ به مدیر انجام‌دهنده می‌رسد.", s.Id);
        else if (resolution.Rule is { } found) return [found];
        else Warning($"«{PersianText.Clean(to.Text)}» برای پیگیری «{s.Name}» پیدا نشد؛ به مدیر انجام‌دهنده می‌رسد.", s.Id);
        return [null];
    }
}
