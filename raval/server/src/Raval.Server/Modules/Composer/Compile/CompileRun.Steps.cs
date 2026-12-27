using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Compile;

// The process key and what each operation step becomes (§3.4: record → formRecord, decision → businessRuleTask, inquiry → a
// task done by hand).
internal sealed partial class CompileRun
{
    [GeneratedRegex("^[a-z][a-z0-9_-]{1,60}$", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex KeyPattern();

    /// <summary>
    /// The process key: the one the person chose when it is a valid key, else made from the name as the form designer
    /// makes keys («درخواست وام» → darkhast-vam); never one commit found taken nor a process the person can see.
    /// </summary>
    private string ProcessKey(string name)
    {
        var taken = new HashSet<string>(options.TakenProcessKeys ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var p in catalog.Processes) taken.Add(p.Key);
        var chosen = (options.ProcessKey ?? "").Trim();
        if (chosen.Length > 0)
        {
            if (KeyPattern().IsMatch(chosen))
            {
                if (!taken.Contains(chosen))
                {
                    taken.Add(chosen);
                    return chosen;
                }
                var other = UniqueText(chosen, taken, 61);
                Warning($"کلید «{chosen}» را فرایند دیگری دارد؛ «{other}» پیشنهاد شد.");
                return other;
            }
            Warning($"کلید «{chosen}» درست نیست (با حرف کوچک لاتین شروع می‌شود و فقط حرف، عدد، - و _ دارد)؛ کلید از نام فرایند ساخته شد.");
        }
        var key = Kebab(FormAi.KeyFrom(name));
        if (!KeyPattern().IsMatch(key) || key.StartsWith("field", StringComparison.Ordinal)) key = "process";
        if (key.Length > 50) key = key[..50].TrimEnd('-', '_');
        return UniqueText(key, taken, 55);
    }

    /// <summary>camelCase → kebab-case, lower-case (process and form keys are lower-case).</summary>
    private static string Kebab(string camel)
    {
        var sb = new StringBuilder(camel.Length + 4);
        foreach (var ch in camel)
        {
            if (char.IsAsciiLetterUpper(ch))
            {
                if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// What each step is at run time: tasks and approvals are done by a person; an operation is automatic when the plan
    /// names exactly one form (record) or decision table (decision) the person can see — or the one they chose among several
    /// (operation:&lt;stepId&gt;) — and otherwise a task done by hand («انجام دستی: …»), so nothing is written to a form
    /// nobody chose. An inquiry is always by hand: a web service call needs an address and a mapping the designer sets.
    /// </summary>
    private void ResolveOperations()
    {
        foreach (var s in _all)
        {
            if (IsPersonKind(s.Kind))
            {
                s.Person = true;
                continue;
            }
            if (s.Kind != StepKinds.Operation) continue;
            var op = s.Plan.Operation;
            var type = (op?.Type ?? "").Trim().ToLowerInvariant();
            var target = PersianText.Clean(op?.Name);
            switch (type)
            {
                case "record":
                case "decision":
                {
                    var record = type == "record";
                    var found = record ? FormsNamed(target) : DecisionsNamed(target);
                    var what = record ? "فرم" : "جدول تصمیم";
                    var qid = "operation:" + s.Id;
                    string? chosen = null;
                    if (found.Count > 1)
                    {
                        chosen = Ask(new ComposerQuestion
                        {
                            Id = qid, Kind = "operation", About = s.Id,
                            Text = $"«{s.Name}» در کدام {what} انجام شود؟ چند {what} به نام «{target}» هست.",
                            Options = [.. found.Select(f => new QuestionOption(f.Key, f.Title, f.Key)), new QuestionOption("manual", "انجام دستی", "کسی آن را خودش انجام می‌دهد و در کارتابل تأیید می‌کند.")],
                            Answer = Answer(qid, found.Select(f => f.Key).Append("manual")),
                        });
                    }
                    else if (found.Count == 1) chosen = found[0].Key;
                    var hit = found.FirstOrDefault(f => f.Key == chosen);
                    if (hit.Key is not null)
                    {
                        s.OperationKey = hit.Key;
                        s.OperationTitle = hit.Title;
                        break;
                    }
                    Manual(s);
                    if (chosen == "manual") Info($"«{s.Name}» دستی انجام می‌شود (پاسخ شما).", s.Id);
                    else if (found.Count == 0)
                        Warning(target.Length == 0
                            ? $"برای «{s.Name}» {what}ی گفته نشده است؛ مرحله دستی شد."
                            : $"{what}ی به نام «{target}» در آنچه می‌بینید نیست؛ «{s.Name}» دستی شد.", s.Id);
                    break;
                }
                case "inquiry":
                {
                    Manual(s);
                    var connection = target.Length == 0 ? null
                        : catalog.Connections.FirstOrDefault(c => ComposerText.Norm(c.Key) == ComposerText.Norm(target) || ComposerText.Norm(c.Name) == ComposerText.Norm(target)
                            || ComposerText.ContainsWords(c.Name, target) || ComposerText.ContainsWords(target, c.Name));
                    Warning(connection is null
                        ? $"استعلام «{s.Name}» دستی شد: فراخوانی سامانهٔ بیرونی نشانی و نگاشتی می‌خواهد که در طراح فرایند تعیین می‌شود."
                        : $"استعلام «{s.Name}» دستی شد؛ با اتصال «{connection.Name}» می‌توانید آن را در طراح فرایند خودکار کنید.", s.Id);
                    break;
                }
                default:
                    Error("bad_kind", $"عملیات «{op?.Type}» برای «{s.Name}» شناخته نیست (ثبت رکورد، جدول تصمیم یا استعلام).", s.Id);
                    Manual(s);
                    break;
            }
        }
    }

    private static void Manual(StepInfo s)
    {
        s.Person = true;
        s.Manual = true;
    }

    /// <summary>The name of the user task of a step (an operation done by hand says so).</summary>
    private static string TaskName(StepInfo s) => s.Manual ? $"انجام دستی: {s.Name}" : s.Name;

    /// <summary>Forms the person can see by key or title: exact first, then by words.</summary>
    private List<(string Key, string Title)> FormsNamed(string name)
    {
        if (name.Length == 0) return [];
        var n = ComposerText.Norm(name);
        var exact = catalog.Forms.Where(f => string.Equals(f.Key, name, StringComparison.OrdinalIgnoreCase) || ComposerText.Norm(f.Title) == n).ToList();
        if (exact.Count == 0)
            exact = catalog.Forms.Where(f => ComposerText.ContainsWords(f.Title, name) || ComposerText.ContainsWords(name, f.Title)).ToList();
        return exact.DistinctBy(f => f.Key).OrderBy(f => f.Title, StringComparer.Ordinal).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => (f.Key, f.Title)).ToList();
    }

    /// <summary>Decision tables of the workspace by key or name: exact first, then by words.</summary>
    private List<(string Key, string Title)> DecisionsNamed(string name)
    {
        if (name.Length == 0) return [];
        var n = ComposerText.Norm(name);
        var exact = catalog.Decisions.Where(d => string.Equals(d.Key, name, StringComparison.OrdinalIgnoreCase) || ComposerText.Norm(d.Name) == n).ToList();
        if (exact.Count == 0)
            exact = catalog.Decisions.Where(d => ComposerText.ContainsWords(d.Name, name) || ComposerText.ContainsWords(name, d.Name)).ToList();
        return exact.DistinctBy(d => d.Key).OrderBy(d => d.Name, StringComparer.Ordinal).ThenBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => (d.Key, d.Name)).ToList();
    }
}
