using System.Globalization;
using System.Runtime.CompilerServices;
using Raval.App;

namespace Raval.Tests.Infrastructure;

/// <summary>The tests run with the culture raval.exe pins in Program.Main (<see cref="ProcessCulture"/>): on a Windows
/// runner set to en-US, or a developer's Windows set to Persian, as on Linux CI (C.UTF-8: the invariant culture).</summary>
internal static class TestCulture
{
    [ModuleInitializer]
    internal static void Pin() => ProcessCulture.UseInvariant();
}

public class ProcessCultureTests
{
    [Fact]
    public void Dates_and_numbers_do_not_follow_the_accounts_regional_format()
    {
        string? persian = null, pinned = null, number = null, culture = null;
        var thread = new Thread(() =>
        {
            // the regional format of a bank server's account
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");
            persian = new DateTime(2026, 12, 5).ToString("yyyy-MM-dd");
            ProcessCulture.UseInvariant();
            culture = CultureInfo.CurrentCulture.Name;
            pinned = new DateTime(2026, 12, 5).ToString("yyyy-MM-dd");
            number = $"{1.5} {12345.678:N1}";
        });
        thread.Start();
        thread.Join();
        Assert.Equal("", culture);
        Assert.Equal("2026-12-05", pinned);
        Assert.Equal("1.5 12,345.7", number);
        // what the pin keeps away: with ICU (Linux, Windows 10 1903+ and Server 2022+) fa-IR's own calendar is the Persian one
        if (CultureInfo.GetCultureInfo("fa-IR").Calendar is PersianCalendar) Assert.Equal("1405-09-14", persian);
    }

    [Fact]
    public void Persian_text_sorts_in_Persian_order_with_the_invariant_culture()
    {
        // as the database's ICU fa-IR collation sorts them: «و» before «ه», Persian before Latin
        string[] names = ["هادی", "Ali", "وحید", "یاسر", "admin", "گلناز", "بهرام", "علی"];
        Assert.Equal(["بهرام", "علی", "گلناز", "وحید", "هادی", "یاسر", "admin", "Ali"], names.Order(ProcessCulture.PersianOrder));
        // the default comparer follows the pinned invariant culture: Unicode's root order is another one
        Assert.Equal("", CultureInfo.CurrentCulture.Name);
        Assert.NotEqual(names.Order(ProcessCulture.PersianOrder), names.Order());
    }
}
