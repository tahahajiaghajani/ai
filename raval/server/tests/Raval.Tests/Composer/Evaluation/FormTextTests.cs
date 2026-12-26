using System.Globalization;
using System.Runtime.CompilerServices;
using Raval.Core.Ai;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>The description of one form read by rules (<see cref="FormText"/>): each text of <c>readings/forms.txt</c> with what is read in it.</summary>
public class FormTextTests
{
    private static string Source([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "readings", "forms.txt");

    private static IEnumerable<(string Text, string Read)> Cases()
    {
        foreach (var block in File.ReadAllText(Source()).ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var at = block.IndexOf("\n   → ", StringComparison.Ordinal);
            if (at >= 0) yield return (block[..at].Trim(), block[(at + "\n   → ".Length)..].TrimEnd());
        }
    }

    private static string Told(FormOutline o)
    {
        var fields = string.Concat(o.Sections.Select(s => "\n     " + (s.Title is null ? "" : $"[{s.Title}] ") + string.Join("، ", s.Fields.Select(Field))));
        return (!o.Fields.Any() ? "TITLE ONLY " : o.Whole ? "whole " : $"PART({string.Join(" | ", o.Unread)}) ") + $"«{o.Title}»" + fields;
    }

    private static string Field(OutlineField f) => f.Label + ":" + f.Type + (f.Required ? "*" : "") + (f.Options is { Count: > 0 } ? "{" + string.Join("/", f.Options) + "}" : "") + (f.List is { } l ? "→" + l : "") + (f.Help is { } h ? $"({h})" : "") + Settings(f)
        + (f.Columns is { Count: > 0 } columns ? "{{" + string.Join("؛ ", columns.Select(Field)) + "}}" : "");

    /// <summary>From where to where, how long, what stands there at first, how it is worked out, and what it is held to.</summary>
    private static string Settings(OutlineField f) => string.Create(CultureInfo.InvariantCulture, $"{(f.Min is null && f.Max is null ? "" : $"<{f.Min}..{f.Max}>")}{(f.MinLength is null && f.MaxLength is null ? "" : $"#{f.MinLength}..{f.MaxLength}")}{(f.Default is { } first ? ":=" + first : "")}{(f.Formula is { } made ? " = " + made : "")}{(f.Check is { } held ? " " + held : "")}{(f.When is { } only ? " when " + only : "")}");

    [Fact]
    public void Every_description_of_a_form_is_read_as_it_says()
    {
        var cases = Cases().ToList();
        Assert.True(cases.Count > 30);
        var wrong = cases.Select(c => (c.Text, c.Read, Now: Told(FormText.Read(c.Text)))).Where(c => c.Now != c.Read).ToList();
        Assert.True(wrong.Count == 0, string.Join("\n\n", wrong.Select(w => $"{w.Text}\n   → {w.Read}\nnow{w.Now}")));
    }

    /// <summary>Whatever is written, something is read of it and nothing breaks.</summary>
    [Theory]
    [InlineData("؟")]
    [InlineData("فرم")]
    [InlineData("()()،،،:::")]
    [InlineData("فرم:\n\n\n-\n-\n")]
    [InlineData("بخش\nبخش:\nقسمت")]
    [InlineData("شامل شامل شامل را را را که که")]
    [InlineData("asdf qwer 123 ۴۵۶ ,,, ;;; «»")]
    public void No_text_breaks_the_reading(string text) => Assert.NotEmpty(FormText.Read(text).Title);

    /// <summary>The fields of a bank's big form, for lists of any length.</summary>
    private static readonly string[] Labels =
    [
        "نام", "نام خانوادگی", "نام پدر", "کد ملی", "شماره شناسنامه", "تاریخ تولد", "محل تولد", "جنسیت", "وضعیت تأهل", "شغل", "تحصیلات", "شماره همراه",
        "تلفن ثابت", "نشانی", "کد پستی", "ایمیل", "نوع حساب", "مبلغ افتتاح", "شعبه", "معرف", "نام وکیل", "امضا", "تصویر کارت ملی", "توضیحات",
        "نام شرکت", "شناسه ملی", "شماره ثبت", "تاریخ ثبت", "سرمایه", "نام مدیرعامل",
    ];

    /// <summary>
    /// A big form listed in parentheses is read as a list of twelve is, also when more is said after the bracket or it is never closed: a
    /// list of 22 fields was given up on after a second (its commas could be split in every way) and the form agent answered 500.
    /// </summary>
    [Theory]
    [InlineData(30, ").")]
    [InlineData(24, ") که مشتری در شعبه پر می‌کند.")]
    [InlineData(28, "")]
    public void A_long_list_in_parentheses_is_read_whatever_follows_it(int fields, string after)
    {
        string Text(int n) => $"فرم افتتاح حساب ({string.Join("، ", Labels.Take(n))}{after}";
        var read = FormText.Read(Text(fields));
        // a list that ends the text is the form's whole information
        if (after == ").") Assert.Equal(("whole", "فرم افتتاح حساب", string.Join("، ", Labels.Take(fields))), (read.Whole ? "whole" : "part", read.Title, string.Join("، ", read.Fields.Select(f => f.Label))));
        else Assert.Equal(Told(FormText.Read(Text(12))), Told(read));
    }
}
