using System.Globalization;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>The Persian words of the preview: kinds of steps, durations, quoted names.</summary>
internal static class CompileText
{
    public static string KindLabel(string kind) => kind switch
    {
        StepKinds.Task => "کار",
        StepKinds.Approval => "تأیید",
        StepKinds.Notify => "اطلاع‌رسانی",
        StepKinds.Wait => "انتظار",
        StepKinds.Decision => "تصمیم",
        StepKinds.Parallel => "هم‌زمان",
        StepKinds.Operation => "عملیات سامانه",
        StepKinds.End => "پایان",
        "start" => "شروع",
        _ => kind,
    };

    public static string Digits(long n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    /// <summary>A number with Persian digits and separators, its fraction only when it has one.</summary>
    public static string Number(decimal n)
    {
        var plain = n / 1.0000000000000000000000000000m; // drops trailing zeros of the fraction
        return PersianText.FormatNumber(plain, Math.Min(6, (int)plain.Scale));
    }

    /// <summary>A duration in words: «۲ روز کاری», «۱ روز و ۴ ساعت». Working time is said once, at the end.</summary>
    public static string Duration(IsoDuration d, bool businessTime)
    {
        var parts = new List<string>();
        void Add(double n, string unit) { if (n > 0) parts.Add($"{PersianText.ToPersianDigits(n.ToString("0.##", CultureInfo.InvariantCulture))} {unit}"); }
        Add(d.Years, "سال");
        Add(d.Months, "ماه");
        Add(d.Weeks, "هفته");
        Add(d.Days, "روز");
        Add(d.Hours, "ساعت");
        Add(d.Minutes, "دقیقه");
        Add(d.Seconds, "ثانیه");
        if (parts.Count == 0) return "بی‌درنگ";
        var text = string.Join(" و ", parts);
        return businessTime && (d.Days > 0 || d.Weeks > 0 || d.Hours > 0 || d.Minutes > 0) ? text + " کاری" : text;
    }

    /// <summary>A list of quoted names: «الف»، «ب» و «ج».</summary>
    public static string Quoted(IEnumerable<string> names)
    {
        var list = names.Select(n => $"«{n}»").ToList();
        return list.Count switch
        {
            0 => "",
            1 => list[0],
            _ => string.Join("، ", list.SkipLast(1)) + " و " + list[^1],
        };
    }
}
