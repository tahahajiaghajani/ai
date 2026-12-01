using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Core.Persian;

public static partial class PersianText
{
    private const string FaDigits = "۰۱۲۳۴۵۶۷۸۹";
    private const string ArDigits = "٠١٢٣٤٥٦٧٨٩";

    public static string ToLatinDigits(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var i = FaDigits.IndexOf(ch);
            if (i < 0) i = ArDigits.IndexOf(ch);
            sb.Append(i >= 0 ? (char)('0' + i) : ch);
        }
        return sb.ToString();
    }

    public static string ToPersianDigits(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch is >= '0' and <= '9' ? FaDigits[ch - '0'] : ch);
        return sb.ToString();
    }

    /// <summary>Same rules as SQL core.fa_normalize: Arabic yeh/kaf → Persian, diacritics and tatweel removed,
    /// digits to Latin, ZWNJ to space, alef variants to alef, lower case.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case 'ي' or 'ى': sb.Append('ی'); break;
                case 'ك': sb.Append('ک'); break;
                case 'ۀ' or 'ة': sb.Append('ه'); break;
                case 'أ' or 'إ' or 'آ': sb.Append('ا'); break;
                case '‌': sb.Append(' '); break;
                case 'ـ': break;
                case >= 'ً' and <= 'ْ': break;
                case 'ٰ': break;
                default:
                    var fi = FaDigits.IndexOf(ch);
                    if (fi < 0) fi = ArDigits.IndexOf(ch);
                    sb.Append(fi >= 0 ? (char)('0' + fi) : char.ToLowerInvariant(ch));
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Display cleanup for stored text: Arabic letters to Persian, trimmed, single spaces.</summary>
    public static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک');
        return MultiSpace().Replace(s.Trim(), " ");
    }

    /// <summary>Format a number with Persian digits and the Persian thousands separator.</summary>
    public static string FormatNumber(decimal n, int decimals = 0) =>
        ToPersianDigits(n.ToString("N" + decimals, CultureInfo.InvariantCulture)).Replace(",", "٬").Replace(".", "٫");

    [GeneratedRegex(@"\s+")] private static partial Regex MultiSpace();
}

/// <summary>Jalali (Solar Hijri) calendar on top of .NET's PersianCalendar; Tehran time (UTC+03:30, no DST since 1401).</summary>
public static class Jalali
{
    private static readonly PersianCalendar Cal = new();
    public static readonly TimeZoneInfo Tehran = FindTehran();

    private static TimeZoneInfo FindTehran()
    {
        foreach (var id in new[] { "Asia/Tehran", "Iran Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { /* try next */ }
        return TimeZoneInfo.CreateCustomTimeZone("Tehran", TimeSpan.FromMinutes(210), "Tehran", "Tehran");
    }

    public static DateTime ToTehran(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Tehran);

    /// <summary>Tehran wall-clock time as UTC. A time the clocks skipped (00:00–01:00 on ۲ فروردین in the years of daylight
    /// saving, before 1401) reads with the offset before the change, i.e. as the change's instant — a day that lost its
    /// midnight still starts, at 01:00 — instead of throwing.</summary>
    public static DateTime FromTehran(DateTime local)
    {
        var l = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (Tehran.IsInvalidTime(l)) return DateTime.SpecifyKind(l - Tehran.GetUtcOffset(l.AddDays(-1)), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(l, Tehran);
    }

    public static (int Year, int Month, int Day) Parts(DateTime utc)
    {
        var l = ToTehran(utc);
        return (Cal.GetYear(l), Cal.GetMonth(l), Cal.GetDayOfMonth(l));
    }

    public static string Format(DateTime utc, bool withTime = false, bool persianDigits = false)
    {
        var l = ToTehran(utc);
        var s = $"{Cal.GetYear(l):0000}/{Cal.GetMonth(l):00}/{Cal.GetDayOfMonth(l):00}";
        if (withTime) s += $" {l:HH:mm}";
        return persianDigits ? PersianText.ToPersianDigits(s) : s;
    }

    /// <summary>Start of a Jalali day (Tehran midnight) as UTC.</summary>
    public static DateTime ToUtc(int year, int month, int day, int hour = 0, int minute = 0) =>
        FromTehran(Cal.ToDateTime(year, month, day, hour, minute, 0, 0));

    /// <summary>Parses 1405/09/10 or 1405-09-10 (Persian or Latin digits) as Tehran midnight in UTC, with an optional time
    /// (1405/09/10 14:30). A time that is no time of day (25:00, 10:99) makes the text no date.</summary>
    public static bool TryParse(string? s, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = PersianText.ToLatinDigits(s.Trim()).Split('/', '-', ' ', 'T');
        if (parts.Length < 3 || !int.TryParse(parts[0], out var y) || !int.TryParse(parts[1], out var m) || !int.TryParse(parts[2], out var d)) return false;
        if (y < 1200 || y > 1600 || m is < 1 or > 12 || d < 1 || d > Cal.GetDaysInMonth(y, m)) return false;
        int hh = 0, mm = 0;
        if (parts.Length > 3 && parts[3].Split(':') is { Length: >= 2 } t) { int.TryParse(t[0], out hh); int.TryParse(t[1], out mm); }
        if (hh is < 0 or > 23 || mm is < 0 or > 59) return false;
        utc = ToUtc(y, m, d, hh, mm);
        return true;
    }

    public static readonly string[] MonthNames =
        ["فروردین", "اردیبهشت", "خرداد", "تیر", "مرداد", "شهریور", "مهر", "آبان", "آذر", "دی", "بهمن", "اسفند"];

    public static readonly string[] WeekDayNames = ["یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه", "شنبه"];

    public static int DaysInMonth(int year, int month) => Cal.GetDaysInMonth(year, month);
    public static bool IsLeap(int year) => Cal.IsLeapYear(year);
}

/// <summary>Iranian identifiers: national code (کد ملی), legal national ID (شناسه ملی), Sheba (IBAN), bank card,
/// mobile number, postal code.</summary>
public static partial class IranValidators
{
    private static string Digits(string? s) => PersianText.ToLatinDigits(s ?? "").Replace(" ", "").Replace("-", "").Trim();

    public static bool NationalCode(string? value)
    {
        var s = Digits(value);
        if (s.Length is < 8 or > 10 || !s.All(char.IsAsciiDigit)) return false;
        s = s.PadLeft(10, '0');
        if (s.Distinct().Count() == 1) return false;
        var sum = 0;
        for (var i = 0; i < 9; i++) sum += (s[i] - '0') * (10 - i);
        var r = sum % 11;
        var check = s[9] - '0';
        return (r < 2 && check == r) || (r >= 2 && check == 11 - r);
    }

    public static bool LegalNationalId(string? value)
    {
        var s = Digits(value);
        if (s.Length != 11 || !s.All(char.IsAsciiDigit)) return false;
        int[] coef = [29, 27, 23, 19, 17, 29, 27, 23, 19, 17];
        var d = (s[9] - '0') + 2;
        var sum = 0;
        for (var i = 0; i < 10; i++) sum += ((s[i] - '0') + d) * coef[i];
        var r = sum % 11;
        if (r == 10) r = 0;
        return r == s[10] - '0';
    }

    /// <summary>IR + 24 digits, ISO 13616 mod-97 check.</summary>
    public static bool Sheba(string? value)
    {
        var s = Digits(value).ToUpperInvariant();
        if (!s.StartsWith("IR")) s = "IR" + s;
        if (s.Length != 26 || !s[2..].All(char.IsAsciiDigit)) return false;
        var rearranged = s[4..] + "1827" + s[2..4]; // I=18, R=27
        var mod = 0;
        foreach (var ch in rearranged) mod = (mod * 10 + (ch - '0')) % 97;
        return mod == 1;
    }

    /// <summary>16-digit Iranian bank card (Luhn).</summary>
    public static bool CardNumber(string? value)
    {
        var s = Digits(value);
        if (s.Length != 16 || !s.All(char.IsAsciiDigit)) return false;
        var sum = 0;
        for (var i = 0; i < 16; i++)
        {
            var n = s[i] - '0';
            if (i % 2 == 0) { n *= 2; if (n > 9) n -= 9; }
            sum += n;
        }
        return sum % 10 == 0;
    }

    public static bool Mobile(string? value)
    {
        var s = Digits(value);
        if (s.StartsWith("+98")) s = "0" + s[3..];
        else if (s.StartsWith("0098")) s = "0" + s[4..];
        else if (s.StartsWith("98") && s.Length == 12) s = "0" + s[2..];
        else if (s.StartsWith('9') && s.Length == 10) s = "0" + s;
        return s.Length == 11 && s.StartsWith("09") && s.All(char.IsAsciiDigit);
    }

    /// <summary>10 digits; the first five never contain 0 or 2, the fifth is not 5 (Iran Post's rule).</summary>
    public static bool PostalCode(string? value) => PostalRegex().IsMatch(Digits(value));

    [GeneratedRegex(@"^(?!(\d)\1{3})[13-9]{4}[1346-9][013-9]{5}$")] private static partial Regex PostalRegex();
}
