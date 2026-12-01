using System.Globalization;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>A half-open UTC interval [From, To) with its Persian name («ماه جاری (آذر ۱۴۰۵)»).</summary>
public sealed record Period(DateTime From, DateTime To, string Label);

/// <summary>
/// Jalali time ranges in Tehran time: presets (today … last year, last N days/weeks/months/years), a Jalali
/// year/quarter/month, or explicit dates (ISO or Jalali). Weeks start on Saturday.
/// </summary>
public static partial class Periods
{
    public static readonly string[] Presets =
    [
        "today", "yesterday", "this_week", "last_week", "this_month", "last_month", "this_quarter", "last_quarter",
        "this_year", "last_year", "last_7_days", "last_30_days", "last_90_days", "last_12_months", "last_n", "custom", "all",
    ];

    public static readonly string[] Seasons = ["بهار", "تابستان", "پاییز", "زمستان"];

    public static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));
    public static string FaDate(int y, int m, int d) => PersianText.ToPersianDigits($"{y:0000}/{m:00}/{d:00}");
    public static string MonthName(int m) => Jalali.MonthNames[Math.Clamp(m, 1, 12) - 1];

    public static DateTime LocalToday(DateTime nowUtc) => Jalali.ToTehran(nowUtc).Date;
    public static DateTime Utc(DateTime tehranLocal) => Jalali.FromTehran(tehranLocal);
    public static DateTime MonthStart(int y, int m) => Jalali.ToUtc(y, m, 1);

    /// <summary>Saturday = 0 … Friday = 6.</summary>
    public static int WeekdayIndex(DateTime local) => ((int)local.DayOfWeek + 1) % 7;

    public static (int Y, int M) AddMonths(int y, int m, int k)
    {
        var t = y * 12 + (m - 1) + k;
        return (t / 12, t % 12 + 1);
    }

    private static Period MonthPeriod(int y, int m, string label)
    {
        var (ny, nm) = AddMonths(y, m, 1);
        return new Period(MonthStart(y, m), MonthStart(ny, nm), label);
    }

    private static Period QuarterPeriod(int y, int q, string label)
    {
        var (ny, nm) = AddMonths(y, (q - 1) * 3 + 1, 3);
        return new Period(MonthStart(y, (q - 1) * 3 + 1), MonthStart(ny, nm), label);
    }

    public static string QuarterLabel(int y, int q) => $"{Seasons[Math.Clamp(q, 1, 4) - 1]} {Fa(y)}";

    /// <summary>The period a time-range spec means at <paramref name="nowUtc"/>; null = no time limit.</summary>
    public static Period? Resolve(TimeRangeSpec? tr, DateTime nowUtc)
    {
        if (tr is null) return null;
        var (y, m, _) = Jalali.Parts(nowUtc);
        var today = LocalToday(nowUtc);
        var q = (m - 1) / 3 + 1;
        if (tr.JalaliYear is int jy && jy is > 1200 and < 1600)
        {
            if (tr.JalaliMonth is int jm && jm is >= 1 and <= 12) return MonthPeriod(jy, jm, $"{MonthName(jm)} {Fa(jy)}");
            if (tr.JalaliQuarter is int jq && jq is >= 1 and <= 4) return QuarterPeriod(jy, jq, QuarterLabel(jy, jq));
            return new Period(MonthStart(jy, 1), MonthStart(jy + 1, 1), $"سال {Fa(jy)}");
        }
        var preset = tr.Preset ?? (tr.Last is not null ? "last_n" : tr.From is not null || tr.To is not null ? "custom" : null);
        switch (preset)
        {
            case null or "all": return null;
            case "today": return new Period(Utc(today), Utc(today.AddDays(1)), "امروز");
            case "yesterday": return new Period(Utc(today.AddDays(-1)), Utc(today), "دیروز");
            case "this_week":
            {
                var ws = today.AddDays(-WeekdayIndex(today));
                return new Period(Utc(ws), Utc(ws.AddDays(7)), "هفتهٔ جاری");
            }
            case "last_week":
            {
                var ws = today.AddDays(-WeekdayIndex(today));
                return new Period(Utc(ws.AddDays(-7)), Utc(ws), "هفتهٔ گذشته");
            }
            case "this_month": return MonthPeriod(y, m, $"ماه جاری ({MonthName(m)} {Fa(y)})");
            case "last_month":
            {
                var (py, pm) = AddMonths(y, m, -1);
                return MonthPeriod(py, pm, $"ماه گذشته ({MonthName(pm)} {Fa(py)})");
            }
            case "this_quarter": return QuarterPeriod(y, q, $"فصل جاری ({QuarterLabel(y, q)})");
            case "last_quarter":
            {
                var (py, pq) = q == 1 ? (y - 1, 4) : (y, q - 1);
                return QuarterPeriod(py, pq, $"فصل گذشته ({QuarterLabel(py, pq)})");
            }
            case "this_year": return new Period(MonthStart(y, 1), MonthStart(y + 1, 1), $"امسال ({Fa(y)})");
            case "last_year": return new Period(MonthStart(y - 1, 1), MonthStart(y, 1), $"پارسال ({Fa(y - 1)})");
            case "last_7_days": return LastN(7, "day", today, y, m);
            case "last_30_days": return LastN(30, "day", today, y, m);
            case "last_90_days": return LastN(90, "day", today, y, m);
            case "last_12_months": return LastN(12, "month", today, y, m);
            case "last_n": return LastN(Math.Clamp(tr.Last ?? 30, 1, 3650), tr.Unit ?? "day", today, y, m);
            case "custom":
            {
                DateTime from, to;
                var fromOk = TryParseInstant(tr.From, out from, out _);
                var toOk = TryParseInstant(tr.To, out to, out var toDateOnly);
                if (!fromOk && !toOk) return null;
                if (!fromOk) from = MonthStart(1300, 1);
                if (!toOk) to = Utc(today.AddDays(1));
                else if (toDateOnly) to = Utc(Jalali.ToTehran(to).Date.AddDays(1));
                if (to <= from) (from, to) = (to, from);
                return new Period(from, to, Describe(from, to));
            }
            default: return null;
        }
    }

    private static Period LastN(int n, string unit, DateTime today, int y, int m)
    {
        switch (unit)
        {
            case "week":
            {
                var ws = today.AddDays(-WeekdayIndex(today));
                return new Period(Utc(ws.AddDays(-7 * (n - 1))), Utc(ws.AddDays(7)), $"{Fa(n)} هفتهٔ اخیر");
            }
            case "month":
            {
                var (sy, sm) = AddMonths(y, m, -(n - 1));
                var (ey, em) = AddMonths(y, m, 1);
                return new Period(MonthStart(sy, sm), MonthStart(ey, em), $"{Fa(n)} ماه اخیر");
            }
            case "year": return new Period(MonthStart(y - n + 1, 1), MonthStart(y + 1, 1), $"{Fa(n)} سال اخیر");
            default: return new Period(Utc(today.AddDays(-(n - 1))), Utc(today.AddDays(1)), $"{Fa(n)} روز اخیر");
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")] private static partial Regex IsoDate();

    /// <summary>ISO date (Tehran midnight), Jalali date (1405/01/01, Persian digits too) or an ISO instant.</summary>
    public static bool TryParseInstant(string? s, out DateTime utc, out bool dateOnly)
    {
        utc = default;
        dateOnly = false;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var t = PersianText.ToLatinDigits(s.Trim());
        if (IsoDate().IsMatch(t) && int.Parse(t[..4], CultureInfo.InvariantCulture) > 1700)
        {
            if (!DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return false;
            utc = Utc(d);
            dateOnly = true;
            return true;
        }
        if (Jalali.TryParse(t, out var j))
        {
            utc = j;
            dateOnly = !t.Contains(':');
            return true;
        }
        if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var any))
        {
            utc = DateTime.SpecifyKind(any, DateTimeKind.Utc);
            return true;
        }
        return false;
    }

    private static bool IsMonthStart(DateTime utc)
    {
        var l = Jalali.ToTehran(utc);
        return l.TimeOfDay == TimeSpan.Zero && Jalali.Parts(utc).Day == 1;
    }

    private static int MonthIndex(DateTime utc)
    {
        var (y, m, _) = Jalali.Parts(utc);
        return y * 12 + m - 1;
    }

    /// <summary>The same Tehran wall-clock moment shifted by whole Jalali months (day clamped to the month's length).</summary>
    public static DateTime ShiftMonths(DateTime utc, int k)
    {
        var l = Jalali.ToTehran(utc);
        var (y, m, d) = Jalali.Parts(utc);
        var (ny, nm) = AddMonths(y, m, k);
        var nd = Math.Min(d, Jalali.DaysInMonth(ny, nm));
        return Jalali.ToUtc(ny, nm, nd) + l.TimeOfDay;
    }

    /// <summary>The period before <paramref name="p"/>: «previous_year» = the same dates a Jalali year earlier, «previous_period» =
    /// the preceding period of the same length (whole months stay whole months).</summary>
    public static Period Previous(Period p, string mode)
    {
        DateTime from, to;
        if (mode == "previous_year")
        {
            from = ShiftMonths(p.From, -12);
            to = ShiftMonths(p.To, -12);
        }
        else if (IsMonthStart(p.From) && IsMonthStart(p.To))
        {
            var months = MonthIndex(p.To) - MonthIndex(p.From);
            from = ShiftMonths(p.From, -months);
            to = p.From;
        }
        else
        {
            var len = p.To - p.From;
            from = p.From - len;
            to = p.From;
        }
        return new Period(from, to, Describe(from, to));
    }

    /// <summary>Persian name of an interval: a month, a season, a year or «از … تا …».</summary>
    public static string Describe(DateTime from, DateTime to)
    {
        if (IsMonthStart(from) && IsMonthStart(to))
        {
            var (y, m, _) = Jalali.Parts(from);
            var months = MonthIndex(to) - MonthIndex(from);
            if (months == 1) return $"{MonthName(m)} {Fa(y)}";
            if (months == 3 && (m - 1) % 3 == 0) return QuarterLabel(y, (m - 1) / 3 + 1);
            if (months == 12 && m == 1) return $"سال {Fa(y)}";
        }
        var (fy, fm, fd) = Jalali.Parts(from);
        var last = Jalali.ToTehran(to).TimeOfDay == TimeSpan.Zero ? to.AddDays(-1) : to;
        var (ty, tm, td) = Jalali.Parts(last);
        return fy == ty && fm == tm && fd == td ? FaDate(fy, fm, fd) : $"از {FaDate(fy, fm, fd)} تا {FaDate(ty, tm, td)}";
    }
}

/// <summary>Time buckets of dimensions (Jalali, Tehran time): SQL expressions, keys, labels and gap-free sequences.</summary>
public static class Buckets
{
    public static readonly string[] All = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year", "hour", "weekday", "month_of_year"];
    /// <summary>Buckets that follow each other in time (gaps are filled with zero rows).</summary>
    public static readonly string[] Continuous = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"];
    public static readonly string[] WeekDays = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];

    public static bool IsContinuous(string? b) => b is not null && Continuous.Contains(b);

    public static string Name(string bucket) => bucket switch
    {
        "day" => "روز", "week" => "هفته", "jalali_month" => "ماه", "jalali_quarter" => "فصل", "jalali_year" => "سال",
        "hour" => "ساعت روز", "weekday" => "روز هفته", "month_of_year" => "ماه سال", _ => bucket,
    };

    public static string Sql(string bucket, string expr) => bucket switch
    {
        "day" => $"core.jalali_date({expr})",
        "week" => $"rpt.jalali_week({expr})",
        "jalali_month" => $"core.jalali_month({expr})",
        "jalali_quarter" => $"core.jalali_quarter({expr})",
        "jalali_year" => $"core.jalali_year({expr})::text",
        "hour" => $"rpt.hour({expr})",
        "weekday" => $"rpt.weekday({expr})",
        "month_of_year" => $"rpt.jalali_month_no({expr})",
        _ => throw new ArgumentException("unknown bucket " + bucket),
    };

    public static string KeyOf(string bucket, DateTime utc)
    {
        var (y, m, d) = Jalali.Parts(utc);
        switch (bucket)
        {
            case "day": return $"{y:0000}-{m:00}-{d:00}";
            case "week":
            {
                var l = Periods.LocalToday(utc);
                var ws = Periods.Utc(l.AddDays(-Periods.WeekdayIndex(l)));
                var (wy, wm, wd) = Jalali.Parts(ws);
                return $"{wy:0000}-{wm:00}-{wd:00}";
            }
            case "jalali_month": return $"{y:0000}-{m:00}";
            case "jalali_quarter": return $"{y:0000}-Q{(m - 1) / 3 + 1}";
            case "jalali_year": return y.ToString(CultureInfo.InvariantCulture);
            default: throw new ArgumentException("not a continuous bucket " + bucket);
        }
    }

    /// <summary>UTC start of the bucket a key names (null for malformed keys).</summary>
    public static DateTime? StartOf(string bucket, string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        try
        {
            switch (bucket)
            {
                case "day" or "week":
                {
                    var p = key.Split('-');
                    return Jalali.ToUtc(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture), int.Parse(p[2], CultureInfo.InvariantCulture));
                }
                case "jalali_month":
                {
                    var p = key.Split('-');
                    return Periods.MonthStart(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture));
                }
                case "jalali_quarter":
                {
                    var p = key.Split("-Q");
                    var q = int.Parse(p[1], CultureInfo.InvariantCulture);
                    return Periods.MonthStart(int.Parse(p[0], CultureInfo.InvariantCulture), (q - 1) * 3 + 1);
                }
                case "jalali_year": return Periods.MonthStart(int.Parse(key, CultureInfo.InvariantCulture), 1);
            }
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { }
        return null;
    }

    public static DateTime Next(string bucket, DateTime startUtc) => bucket switch
    {
        "day" => Periods.Utc(Periods.LocalToday(startUtc).AddDays(1)),
        "week" => Periods.Utc(Periods.LocalToday(startUtc).AddDays(7)),
        "jalali_month" => Periods.ShiftMonths(startUtc, 1),
        "jalali_quarter" => Periods.ShiftMonths(startUtc, 3),
        "jalali_year" => Periods.ShiftMonths(startUtc, 12),
        _ => throw new ArgumentException("not a continuous bucket " + bucket),
    };

    /// <summary>Every bucket key between two instants (the bucket containing <paramref name="fromUtc"/> up to, excluding, <paramref name="toUtc"/>).</summary>
    public static List<string> Sequence(string bucket, DateTime fromUtc, DateTime toUtc, int cap = 4000)
    {
        var keys = new List<string>();
        if (!IsContinuous(bucket) || toUtc <= fromUtc) return keys;
        var t = StartOf(bucket, KeyOf(bucket, fromUtc)) ?? fromUtc;
        while (t < toUtc && keys.Count <= cap)
        {
            keys.Add(KeyOf(bucket, t));
            t = Next(bucket, t);
        }
        return keys;
    }

    /// <summary>Display label of a bucket key: «آذر ۱۴۰۵», «پاییز ۱۴۰۵», «۱۴۰۵/۰۹/۱۰», «شنبه», «ساعت ۹».</summary>
    public static string KeyLabel(string bucket, object? key)
    {
        if (key is null) return "(خالی)";
        var s = Convert.ToString(key, CultureInfo.InvariantCulture) ?? "";
        try
        {
            switch (bucket)
            {
                case "day": return PersianText.ToPersianDigits(s.Replace('-', '/'));
                case "week": return "هفتهٔ " + PersianText.ToPersianDigits(s.Replace('-', '/'));
                case "jalali_month":
                {
                    var p = s.Split('-');
                    return $"{Periods.MonthName(int.Parse(p[1], CultureInfo.InvariantCulture))} {PersianText.ToPersianDigits(p[0])}";
                }
                case "jalali_quarter":
                {
                    var p = s.Split("-Q");
                    return Periods.QuarterLabel(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture));
                }
                case "jalali_year": return PersianText.ToPersianDigits(s);
                case "hour": return "ساعت " + PersianText.ToPersianDigits(s);
                case "weekday": return WeekDays[Math.Clamp(int.Parse(s, CultureInfo.InvariantCulture), 0, 6)];
                case "month_of_year": return Periods.MonthName(int.Parse(s, CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException or OverflowException) { }
        return PersianText.ToPersianDigits(s);
    }
}
