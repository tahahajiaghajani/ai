using System.Globalization;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Bpm.Calendar;

/// <summary>An ISO 8601 duration (P1Y2M3W4DT5H6M7S). Years and months are calendar units; with business time,
/// days count working days and hours/minutes count working time.</summary>
public readonly partial record struct IsoDuration(int Years, int Months, int Weeks, int Days, int Hours, int Minutes, double Seconds)
{
    public bool IsZero => Years == 0 && Months == 0 && Weeks == 0 && Days == 0 && Hours == 0 && Minutes == 0 && Seconds == 0;

    /// <summary>Calendar approximation (months = 30 days) for comparisons and percentages.</summary>
    public TimeSpan Approximate => TimeSpan.FromDays(Years * 365 + Months * 30 + Weeks * 7 + Days) + TimeSpan.FromHours(Hours) + TimeSpan.FromMinutes(Minutes) + TimeSpan.FromSeconds(Seconds);

    public static bool TryParse(string? text, out IsoDuration d)
    {
        d = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = PersianText.ToLatinDigits(text.Trim()).ToUpperInvariant();
        var m = Pattern().Match(s);
        if (!m.Success || s == "P" || s.EndsWith('T')) return false;
        int I(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var sec = m.Groups["s"].Success ? double.Parse(m.Groups["s"].Value.Replace(',', '.'), CultureInfo.InvariantCulture) : 0;
        d = new IsoDuration(I("y"), I("mo"), I("w"), I("d"), I("h"), I("mi"), sec);
        return !d.IsZero || s.Contains('0');
    }

    public static IsoDuration Parse(string text) =>
        TryParse(text, out var d) ? d : throw new FormatException($"مدت «{text}» در قالب ISO 8601 (مثل P3D یا PT4H) نیست.");

    public static IsoDuration FromTimeSpan(TimeSpan t) => new(0, 0, 0, 0, 0, 0, Math.Max(0, t.TotalSeconds));

    public override string ToString()
    {
        var s = "P";
        if (Years > 0) s += Years + "Y";
        if (Months > 0) s += Months + "M";
        if (Weeks > 0) s += Weeks + "W";
        if (Days > 0) s += Days + "D";
        if (Hours > 0 || Minutes > 0 || Seconds > 0)
        {
            s += "T";
            if (Hours > 0) s += Hours + "H";
            if (Minutes > 0) s += Minutes + "M";
            if (Seconds > 0) s += Seconds.ToString(CultureInfo.InvariantCulture) + "S";
        }
        return s == "P" ? "PT0S" : s;
    }

    [GeneratedRegex(@"^P(?:(?<y>\d+)Y)?(?:(?<mo>\d+)M)?(?:(?<w>\d+)W)?(?:(?<d>\d+)D)?(?:T(?:(?<h>\d+)H)?(?:(?<mi>\d+)M)?(?:(?<s>\d+(?:[.,]\d+)?)S)?)?$")]
    private static partial Regex Pattern();
}

/// <summary>A repeating timer: R[n]/[start/]interval (n missing = forever).</summary>
public sealed record CycleSpec(int? Repeats, DateTime? Start, IsoDuration Interval)
{
    public static bool TryParse(string? text, out CycleSpec? c)
    {
        c = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = PersianText.ToLatinDigits(text.Trim()).Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !parts[0].StartsWith('R')) return false;
        int? repeats = parts[0].Length == 1 ? null : int.TryParse(parts[0][1..], out var n) && n >= 0 ? n : -1;
        if (repeats == -1) return false;
        DateTime? start = null;
        IsoDuration interval;
        if (parts.Length == 2)
        {
            if (!IsoDuration.TryParse(parts[1], out interval)) return false;
        }
        else if (parts.Length == 3)
        {
            if (IsoDuration.TryParse(parts[2], out interval) && TimerSpec.TryParseDate(parts[1], out var st)) start = st;
            else if (IsoDuration.TryParse(parts[1], out interval)) { /* R/PT1H/end: the end is ignored */ }
            else return false;
        }
        else return false;
        if (interval.IsZero) return false;
        c = new CycleSpec(repeats, start, interval);
        return true;
    }

    /// <summary>The cycle after one firing ("R3/PT1H" → "R2/PT1H"); null when nothing is left.</summary>
    public string? Next()
    {
        if (Repeats is { } r)
        {
            if (r <= 1) return null;
            return $"R{r - 1}/{Interval}";
        }
        return $"R/{Interval}";
    }
}

/// <summary>Timer definitions of BPMN timer events: durations, dates (ISO or Jalali), cycles and Jalali cron.</summary>
public static class TimerSpec
{
    /// <summary>ISO 8601 instant (UTC or with offset; without one it is Tehran time) or a Jalali date (1405/09/10 08:00).</summary>
    public static bool TryParseDate(string? text, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = PersianText.ToLatinDigits(text.Trim());
        if (s.Length >= 4 && int.TryParse(s[..4], out var year) && year > 1700)
        {
            // RoundtripKind leaves a time without a zone as it is (Unspecified): Tehran's wall clock. With "Z" or an offset it
            // is the instant the text names, read with that offset — never through the operating system's zone, which
            // DateTimeStyles.None converted "2026-03-21 08:00+03:30" (no "T") to before
            if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)) return false;
            if (parsed.Kind == DateTimeKind.Unspecified)
            {
                utc = Jalali.FromTehran(parsed);
                return true;
            }
            if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) return false;
            utc = dto.UtcDateTime;
            return true;
        }
        return Jalali.TryParse(s, out utc);
    }

    /// <summary>Validation message for a timer definition (null = valid). Expressions (${…}) are checked when the timer starts.</summary>
    public static string? Validate(string type, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "مقدار زمان‌سنج خالی است.";
        if (IsExpression(value)) return null;
        return type switch
        {
            "duration" => IsoDuration.TryParse(value, out _) ? null : $"مدت «{value}» درست نیست (نمونه: P3D، PT4H، P1DT2H).",
            "date" => TryParseDate(value, out _) ? null : $"تاریخ «{value}» درست نیست (نمونه: 2026-03-21T08:00:00Z یا 1405/01/01 08:00).",
            "cycle" => CycleSpec.TryParse(value, out _) ? null : $"تکرار «{value}» درست نیست (نمونه: R3/PT1H یا R/P1D).",
            "cron" => JalaliCron.TryParse(value, out _, out var err) ? null : err,
            _ => "نوع زمان‌سنج شناخته نیست.",
        };
    }

    public static bool IsExpression(string value)
    {
        var v = value.Trim();
        return (v.StartsWith("${") || v.StartsWith("#{") || v.StartsWith("{{")) && v.EndsWith('}');
    }

    public static string StripExpression(string value)
    {
        var v = value.Trim();
        if (v.StartsWith("{{")) return v[2..^2].Trim();
        return v[2..^1].Trim();
    }
}

/// <summary>
/// Cron over the Jalali calendar in Tehran time: "minute hour day month weekday" with *, lists (1,15), ranges
/// (1-5) and steps (*/15). day/month are Jalali (month 1 = Farvardin); weekday 0 = Saturday … 6 = Friday. As in
/// classic cron, when both day and weekday are restricted either one matching is enough.
/// </summary>
public sealed class JalaliCron
{
    private readonly bool[] _minute = new bool[60], _hour = new bool[24], _day = new bool[32], _month = new bool[13], _weekday = new bool[7];
    private bool _dayAny, _weekdayAny;

    public static bool TryParse(string? expr, out JalaliCron? cron, out string? error)
    {
        cron = null;
        error = null;
        var parts = PersianText.ToLatinDigits(expr ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) { error = "عبارت زمان‌بندی باید پنج بخش داشته باشد: دقیقه ساعت روز ماه روزِهفته."; return false; }
        var c = new JalaliCron();
        if (!Field(parts[0], 0, 59, c._minute) || !Field(parts[1], 0, 23, c._hour) || !Field(parts[2], 1, 31, c._day) ||
            !Field(parts[3], 1, 12, c._month) || !Field(parts[4], 0, 6, c._weekday))
        {
            error = $"عبارت زمان‌بندی «{expr}» درست نیست.";
            return false;
        }
        c._dayAny = parts[2] == "*";
        c._weekdayAny = parts[4] == "*";
        cron = c;
        return true;
    }

    public static JalaliCron Parse(string expr) => TryParse(expr, out var c, out var e) ? c! : throw new FormatException(e);

    private static bool Field(string text, int min, int max, bool[] into)
    {
        foreach (var item in text.Split(','))
        {
            var step = 1;
            var range = item;
            var slash = item.IndexOf('/');
            if (slash >= 0)
            {
                if (!int.TryParse(item[(slash + 1)..], out step) || step < 1) return false;
                range = item[..slash];
            }
            int from, to;
            if (range == "*") { from = min; to = max; }
            else if (range.Contains('-'))
            {
                var p = range.Split('-');
                if (p.Length != 2 || !int.TryParse(p[0], out from) || !int.TryParse(p[1], out to)) return false;
            }
            else
            {
                if (!int.TryParse(range, out from)) return false;
                to = slash >= 0 ? max : from;
            }
            if (from < min || to > max || from > to) return false;
            for (var i = from; i <= to; i += step) into[i] = true;
        }
        return true;
    }

    private bool DayMatches(DateTime local)
    {
        var (_, jm, jd) = Jalali.ToJalali(local);
        if (!_month[jm]) return false;
        var wd = ((int)local.DayOfWeek + 1) % 7;
        if (_dayAny && _weekdayAny) return true;
        if (_dayAny) return _weekday[wd];
        if (_weekdayAny) return _day[jd];
        return _day[jd] || _weekday[wd];
    }

    /// <summary>The first matching minute strictly after <paramref name="afterUtc"/> (searches five years ahead).</summary>
    public DateTime? Next(DateTime afterUtc)
    {
        var start = Jalali.ToTehran(afterUtc);
        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0).AddMinutes(1);
        var day = start.Date;
        for (var i = 0; i < 366 * 5; i++, day = day.AddDays(1))
        {
            if (!DayMatches(day)) continue;
            for (var h = 0; h < 24; h++)
            {
                if (!_hour[h]) continue;
                for (var m = 0; m < 60; m++)
                {
                    if (!_minute[m]) continue;
                    var t = day.AddHours(h).AddMinutes(m);
                    if (t >= start) return Jalali.FromTehran(t);
                }
            }
        }
        return null;
    }
}
