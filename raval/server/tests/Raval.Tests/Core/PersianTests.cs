using Raval.Core.Persian;

namespace Raval.Tests.Core;

public class PersianTests
{
    [Theory]
    [InlineData("0499370899", true)]
    [InlineData("۰۴۹۹۳۷۰۸۹۹", true)]
    [InlineData("0499370898", false)]
    [InlineData("1111111111", false)]
    public void NationalCode(string code, bool ok) => Assert.Equal(ok, IranValidators.NationalCode(code));

    [Fact]
    public void Sheba() { Assert.True(IranValidators.Sheba("IR062960000000100324200001")); Assert.False(IranValidators.Sheba("IR062960000000100324200002")); }

    [Fact]
    public void Card() { Assert.True(IranValidators.CardNumber("6037991234567893")); Assert.False(IranValidators.CardNumber("6037991234567894")); }

    [Theory]
    [InlineData("09121234567", true)]
    [InlineData("+989121234567", true)]
    [InlineData("9121234567", true)]
    [InlineData("0812345678", false)]
    public void Mobile(string m, bool ok) => Assert.Equal(ok, IranValidators.Mobile(m));

    [Fact]
    public void Normalize() => Assert.Equal("کیف حال 123", PersianText.Normalize("كيف‌حال ۱۲۳"));

    [Fact]
    public void JalaliRoundTrip()
    {
        var utc = Jalali.ToUtc(1405, 9, 10);
        Assert.Equal((1405, 9, 10), Jalali.Parts(utc));
        Assert.Equal("1405/09/10", Jalali.Format(utc));
        Assert.True(Jalali.TryParse("۱۴۰۵/۰۹/۱۰", out var p));
        Assert.Equal(utc, p);
        Assert.Equal((1403, 1, 1), Jalali.Parts(new DateTime(2024, 3, 20, 12, 0, 0, DateTimeKind.Utc)));
    }
}

public class JsonContractTests
{
    /// <summary>Dictionary keys are data (field keys, process variables): the API serializer must not rename them.</summary>
    [Fact]
    public void DictionaryKeysAreKeptAsWritten()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, int> { ["national_code"] = 1, ["LoanAmount"] = 2 }, Raval.Core.Http.Json.Options);
        Assert.Equal("""{"national_code":1,"LoanAmount":2}""", json);
    }
}
