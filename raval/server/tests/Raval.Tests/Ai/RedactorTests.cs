using Raval.Modules.Ai.Providers;

namespace Raval.Tests.Ai;

/// <summary>Personal identifiers never leave for an external provider, also when other numbers stand right next to
/// them (table rows, amounts, dates), while ordinary numbers stay readable.</summary>
public class RedactorTests
{
    private const string M = Redactor.Mask;

    [Theory]
    [InlineData("علی رضایی 0012345679 09121234567", $"علی رضایی {M} {M}")]
    [InlineData("0012345679 1500000", $"{M} 1500000")]
    [InlineData("1500000 0012345679", $"1500000 {M}")]
    [InlineData("6037-9912-3456-7893 1500000", $"{M} 1500000")]
    [InlineData("6037 9912 3456 7893 - 0012345679", $"{M} - {M}")]
    [InlineData("12 0012345679 09121234567 1500000", $"12 {M} {M} 1500000")]
    [InlineData("1403-05-12 0012345679", $"1403-05-12 {M}")]
    [InlineData("IR160120020000009520866001 1500000", $"{M} 1500000")]
    [InlineData("+98 912 123 4567 25", $"{M} 25")]
    public void IdentifiersNextToOtherNumbersAreMasked(string input, string expected) =>
        Assert.Equal(expected, Redactor.Redact(input));

    [Fact]
    public void NationalCodesThatLostTheirLeadingZerosAreMasked()
    {
        // exported spreadsheets drop the zeros of Tehran codes: 0012345679 → 12345679
        Assert.Equal($"کد ملی {M}", Redactor.Redact("کد ملی 12345679"));
        Assert.Equal($"کد ملی {M}", Redactor.Redact("کد ملی ۱۲۳۴۵۶۷۹"));
        Assert.Equal($"ردیف ۳: {M} {M}", Redactor.Redact("ردیف ۳: 12345679 09121234567"));
    }

    [Fact]
    public void SeparatedFormsAndTheGatewaySentenceStayMasked()
    {
        Assert.Equal($"کارت {M}", Redactor.Redact("کارت 6037-9912-3456-7893"));
        Assert.Equal($"شبا {M}", Redactor.Redact("شبا IR16 0120 0200 0000 9520 8660 01"));
        Assert.Equal($"کد {M}", Redactor.Redact("کد 001-234567-9"));
        Assert.Equal($"همراه {M}", Redactor.Redact("همراه 0912 123 4567"));
        var sentence = Redactor.Redact("کد ملی 0012345679 و کارت 6037-9912-3456-7893 و شبا IR160120020000009520866001 و ایمیل a.b@bank.ir، مبلغ 1500000 ریال");
        Assert.Equal(4, sentence.Split(M).Length - 1);
        Assert.Contains("1500000", sentence);
    }

    [Theory]
    [InlineData("مبلغ 1500000 ریال")]
    [InlineData("مبلغ 15000000 ریال و 250000000 ریال")]
    [InlineData("تاریخ 1403-05-12 و 1403/05/12")]
    [InlineData("شمارهٔ نامه 1403-12-345 و پرونده 98-7654")]
    [InlineData("1500000 2500000 3500000 4500000 5500000 6500000")]
    public void OrdinaryNumbersStay(string input) => Assert.Equal(input, Redactor.Redact(input));

    [Fact]
    public void LongRunsOfNumbersAreHandledInLinearTime()
    {
        var row = string.Join(' ', Enumerable.Range(0, 20_000).Select(i => (1_000_000 + i * 7).ToString()));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var redacted = Redactor.Redact(row + " 0012345679");
        Assert.EndsWith(" " + M, redacted);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), started.Elapsed.ToString());
    }
}
