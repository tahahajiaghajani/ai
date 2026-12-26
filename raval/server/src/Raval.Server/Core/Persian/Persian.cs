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

    /// <summary>
    /// The search form of text, the same in SQL (core.fa_normalize) and the browser (web/src/lib/persian.ts normalize),
    /// which tests/Raval.Tests/Core/normalize-cases.json holds all three to: a hamza
    /// carrier folds into its letter, so «مسئول/مسؤول/مسوول», «رئیس/رییس», «مسائل/مسایل» and «پائیز/پاییز» find each
    /// other — «ئ» is «و» before a «و» (after any dropped marks) and «ی» elsewhere, «ؤ» is «و», «أ إ آ ٱ ٲ ٳ» are «ا», and
    /// a hamza on the line («ء») is dropped; Arabic yeh and kaf are Persian ones, «ۀ ة ۂ» are «ه», a ZWNJ is a space,
    /// vowel marks and the other Arabic combining marks (U+064B–U+065F, U+0670) and tatweel are dropped, Persian and
    /// Arabic digits are Latin, and letters are lower case. Invisible direction marks stay (the documents' search drops
    /// them too: DocText.IndexNormalize, docs.index_text). Stored and displayed text keeps its letters. Values stored or
    /// indexed with an earlier form are rebuilt by <see cref="SearchRebuildJob"/>.
    /// </summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (NormalizeAt(s, i) is { } c) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>The search form (<see cref="Normalize"/>) of the character at <paramref name="i"/>: null when it is
    /// dropped. One character gives at most one, so a snippet maps every normalised character back to its original.</summary>
    public static char? NormalizeAt(string s, int i)
    {
        var ch = s[i];
        switch (ch)
        {
            case '\u0626': return WawFollows(s, i) ? '\u0648' : '\u06CC';                  // ئ
            case '\u064A' or '\u0649': return '\u06CC';                                   // ي ى → ی
            case '\u0643': return '\u06A9';                                                // ك → ک
            case '\u06C0' or '\u0629' or '\u06C2': return '\u0647';                        // ۀ ة ۂ → ه
            case '\u0623' or '\u0625' or '\u0622' or '\u0671' or '\u0672' or '\u0673': return '\u0627'; // أ إ آ ٱ ٲ ٳ → ا
            case '\u0624': return '\u0648';                                                // ؤ → و
            case '\u200C': return ' ';                                                    // ZWNJ
        }
        if (Dropped(ch)) return null;
        var fi = FaDigits.IndexOf(ch);
        if (fi < 0) fi = ArDigits.IndexOf(ch);
        return fi >= 0 ? (char)('0' + fi) : char.ToLowerInvariant(ch);
    }

    /// <summary>Characters the search form leaves out: «ء», tatweel and the Arabic combining marks.</summary>
    private static bool Dropped(char ch) => ch is '\u0621' or '\u0640' or (>= '\u064B' and <= '\u065F') or '\u0670';

    /// <summary>Whether the next character that is not dropped is «و».</summary>
    private static bool WawFollows(string s, int i)
    {
        for (var j = i + 1; j < s.Length; j++)
        {
            if (s[j] == '\u0648') return true;
            if (!Dropped(s[j])) return false;
        }
        return false;
    }

    /// <summary>
    /// The characters whose search form changed with the hamza folding (a regular expression for .NET and PostgreSQL):
    /// text holding none of them normalises as before, so <see cref="SearchRebuildJob"/> recomputes only values that
    /// hold one.
    /// </summary>
    public const string ChangedCharacters = @"[\u0621\u0624\u0626\u0671-\u0673\u06C2\u0653-\u065F]";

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

/// <summary>
/// The Jalali (Solar Hijri) calendar in Tehran time, as SQL (core.g2j, core.j2g, core.tehran_time) and the browser
/// (web/src/lib/jalali.ts) have it: the 33-year arithmetic (jdf), never .NET's PersianCalendar (directly or through a
/// fa-IR culture), which differs from it in the leap years of 1502–1503, 1535–1536, 1601–1602, 1634–1635, 1667–1668 and 1700;
/// Tehran time is <see cref="TehranClock"/>'s embedded table, never the operating system's zone.
/// tests/Raval.Tests/Core/tehran-cases.json holds the instants and days all three convert alike.
/// </summary>
public static class Jalali
{
    /// <summary>The years the calendar converts both ways: those whose every day a <see cref="DateTime"/> holds (9378 ends
    /// in the Gregorian year 10000).</summary>
    public const int MinYear = 1, MaxYear = 9377;

    /// <summary>Tehran's clock as a <see cref="TimeZoneInfo"/> (Jint's Date objects): <see cref="TehranClock.Zone"/>, built from
    /// the embedded table, never the operating system's zone.</summary>
    public static readonly TimeZoneInfo Tehran = TehranClock.Zone;

    /// <summary>Tehran's wall-clock time (kind Unspecified) of an instant: <see cref="TehranClock.ToTehran"/>.</summary>
    public static DateTime ToTehran(DateTime utc) => TehranClock.ToTehran(utc);

    /// <summary>Tehran wall-clock time as UTC (<see cref="TehranClock.FromTehran"/>). A time the clocks skipped (00:00–01:00 on
    /// ۲ فروردین in the years of daylight saving, before 1401) reads with the offset before the change, i.e. as the change's
    /// instant — a day that lost its midnight still starts, at 01:00 — and a time they repeated (the hour before 31 Shahrivar
    /// 00:00) as the later of its two instants; nothing throws.</summary>
    public static DateTime FromTehran(DateTime local) => TehranClock.FromTehran(local);

    // ------------------------------------------------------------------ the calendar (the 33-year arithmetic)

    private static readonly int[] GregorianMonthStarts = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334];

    /// <summary>The Jalali date of a Gregorian day (core.g2j, web toJalaali).</summary>
    public static (int Year, int Month, int Day) ToJalali(int gy, int gm, int gd)
    {
        var gy2 = gm > 2 ? gy + 1 : gy;
        var days = 355666 + 365 * gy + (gy2 + 3) / 4 - (gy2 + 99) / 100 + (gy2 + 399) / 400 + gd + GregorianMonthStarts[gm - 1];
        var jy = -1595 + 33 * (days / 12053);
        days %= 12053;
        jy += 4 * (days / 1461);
        days %= 1461;
        if (days > 365)
        {
            jy += (days - 1) / 365;
            days = (days - 1) % 365;
        }
        return days < 186 ? (jy, 1 + days / 31, 1 + days % 31) : (jy, 7 + (days - 186) / 30, 1 + (days - 186) % 30);
    }

    /// <summary>The Jalali date of a day (the date part of <paramref name="date"/>, whatever its kind: a Tehran wall-clock time
    /// gives its Tehran day).</summary>
    public static (int Year, int Month, int Day) ToJalali(DateTime date) => ToJalali(date.Year, date.Month, date.Day);

    /// <summary>The Gregorian day (midnight, kind Unspecified) of a Jalali date (core.j2g, web toGregorian).</summary>
    /// <exception cref="ArgumentOutOfRangeException">No such day (1404/12/30, 1400/07/31) or a year outside
    /// <see cref="MinYear"/>–<see cref="MaxYear"/>.</exception>
    public static DateTime ToGregorian(int jy, int jm, int jd)
    {
        if (!IsValid(jy, jm, jd)) throw new ArgumentOutOfRangeException(nameof(jd), $"{jy}/{jm}/{jd} is no day of the Jalali calendar.");
        var y = jy + 1595;
        var days = -355668 + 365 * y + y / 33 * 8 + (y % 33 + 3) / 4 + jd + (jm < 7 ? (jm - 1) * 31 : (jm - 7) * 30 + 186);
        var gy = 400 * (days / 146097);
        days %= 146097;
        if (days > 36524)
        {
            gy += 100 * (--days / 36524);
            days %= 36524;
            if (days >= 365) days++;
        }
        gy += 4 * (days / 1461);
        days %= 1461;
        if (days > 365)
        {
            gy += (days - 1) / 365;
            days = (days - 1) % 365;
        }
        return new DateTime(gy, 1, 1).AddDays(days);
    }

    /// <summary>A leap year has 30 days in Esfand: 8 years of every 33 ((year + 1595) mod 33 is 0, 4, … 28).</summary>
    /// <exception cref="ArgumentOutOfRangeException">A year outside <see cref="MinYear"/>–<see cref="MaxYear"/>.</exception>
    public static bool IsLeap(int year)
    {
        if (year is < MinYear or > MaxYear) throw new ArgumentOutOfRangeException(nameof(year), year, "No year of the Jalali calendar.");
        var r = (year + 1595) % 33;
        return r % 4 == 0 && r != 32;
    }

    /// <exception cref="ArgumentOutOfRangeException">No such month or year.</exception>
    public static int DaysInMonth(int year, int month)
    {
        if (month is < 1 or > 12) throw new ArgumentOutOfRangeException(nameof(month), month, "No month of the Jalali calendar.");
        return month <= 6 ? 31 : month <= 11 ? 30 : IsLeap(year) ? 30 : 29;
    }

    public static bool IsValid(int year, int month, int day) =>
        year is >= MinYear and <= MaxYear && month is >= 1 and <= 12 && day >= 1 && day <= DaysInMonth(year, month);

    /// <summary>The same wall-clock time whole Jalali months later (or earlier), the day clamped to the last of a shorter
    /// month: 31 Shahrivar + 1 month = 30 Mehr, 30 Esfand 1403 + 12 months = 29 Esfand 1404. Kind and time of day stay.</summary>
    public static DateTime AddMonths(DateTime local, int months)
    {
        var (y, m, d) = ToJalali(local);
        var total = y * 12 + (m - 1) + months;
        var ny = (int)Math.Floor(total / 12.0);
        var nm = total - ny * 12 + 1;
        return DateTime.SpecifyKind(ToGregorian(ny, nm, Math.Min(d, DaysInMonth(ny, nm))) + local.TimeOfDay, local.Kind);
    }

    /// <summary>The same wall-clock time whole Jalali years later (30 Esfand of a leap year becomes 29 Esfand).</summary>
    public static DateTime AddYears(DateTime local, int years) => AddMonths(local, checked(years * 12));

    // ------------------------------------------------------------------ Tehran time as Jalali

    public static (int Year, int Month, int Day) Parts(DateTime utc) => ToJalali(ToTehran(utc));

    public static string Format(DateTime utc, bool withTime = false, bool persianDigits = false)
    {
        var l = ToTehran(utc);
        var (y, m, d) = ToJalali(l);
        var s = $"{y:0000}/{m:00}/{d:00}";
        if (withTime) s += " " + l.ToString("HH:mm", CultureInfo.InvariantCulture);
        return persianDigits ? PersianText.ToPersianDigits(s) : s;
    }

    /// <summary>Start of a Jalali day (Tehran midnight), or a time of it, as UTC.</summary>
    /// <exception cref="ArgumentOutOfRangeException">No such day or time.</exception>
    public static DateTime ToUtc(int year, int month, int day, int hour = 0, int minute = 0)
    {
        if (hour is < 0 or > 23) throw new ArgumentOutOfRangeException(nameof(hour), hour, "No hour of the day.");
        if (minute is < 0 or > 59) throw new ArgumentOutOfRangeException(nameof(minute), minute, "No minute of the hour.");
        return FromTehran(ToGregorian(year, month, day).AddHours(hour).AddMinutes(minute));
    }

    /// <summary>Parses 1405/09/10 or 1405-09-10 (Persian or Latin digits) as Tehran midnight in UTC, with an optional time
    /// (1405/09/10 14:30). A time that is no time of day (25:00, 10:99) makes the text no date.</summary>
    public static bool TryParse(string? s, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = PersianText.ToLatinDigits(s.Trim()).Split('/', '-', ' ', 'T');
        if (parts.Length < 3 || !int.TryParse(parts[0], out var y) || !int.TryParse(parts[1], out var m) || !int.TryParse(parts[2], out var d)) return false;
        if (y is < 1200 or > 1600 || !IsValid(y, m, d)) return false;
        int hh = 0, mm = 0;
        if (parts.Length > 3 && parts[3].Split(':') is { Length: >= 2 } t) { int.TryParse(t[0], out hh); int.TryParse(t[1], out mm); }
        if (hh is < 0 or > 23 || mm is < 0 or > 59) return false;
        utc = ToUtc(y, m, d, hh, mm);
        return true;
    }

    public static readonly string[] MonthNames =
        ["فروردین", "اردیبهشت", "خرداد", "تیر", "مرداد", "شهریور", "مهر", "آبان", "آذر", "دی", "بهمن", "اسفند"];

    public static readonly string[] WeekDayNames = ["یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه", "شنبه"];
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
        if (!s.StartsWith("IR", StringComparison.Ordinal)) s = "IR" + s;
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
        if (s.StartsWith("+98", StringComparison.Ordinal)) s = "0" + s[3..];
        else if (s.StartsWith("0098", StringComparison.Ordinal)) s = "0" + s[4..];
        else if (s.StartsWith("98", StringComparison.Ordinal) && s.Length == 12) s = "0" + s[2..];
        else if (s.StartsWith('9') && s.Length == 10) s = "0" + s;
        return s.Length == 11 && s.StartsWith("09", StringComparison.Ordinal) && s.All(char.IsAsciiDigit);
    }

    /// <summary>10 digits; the first five never contain 0 or 2, the fifth is not 5 (Iran Post's rule).</summary>
    public static bool PostalCode(string? value) => PostalRegex().IsMatch(Digits(value));

    [GeneratedRegex(@"^(?!(\d)\1{3})[13-9]{4}[1346-9][013-9]{5}$")] private static partial Regex PostalRegex();
}
