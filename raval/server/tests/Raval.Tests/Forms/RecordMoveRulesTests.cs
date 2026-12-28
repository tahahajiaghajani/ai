using System.Text.Json.Nodes;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Tests.Forms;

/// <summary>
/// The rules a move to the current version decides by, without a database (RecordStore.Upgrade.cs): a version that masks a
/// sensitive value less (the last four characters of a value masked whole) lifts a mask as much as one that no longer marks
/// it sensitive, for a field, a table's cell and a pair of a mapping alike; a field hidden from the mover is decided without its
/// value; the rules that read a value the person does not read are found; and data read across versions keeps the strongest
/// mask of them.
/// </summary>
public class RecordMoveRulesTests
{
    private static ParsedSchema S(string json) => ParsedSchema.Parse(JsonNode.Parse(json)!.AsObject());
    private static JsonObject D(string json) => JsonNode.Parse(json)!.AsObject();

    private static readonly Dictionary<string, string> None = [];
    private static readonly RecordStore.Mover Clerk = new(None, None, CanSensitive: false, CanManage: false);
    private static readonly RecordStore.Mover Designer = new(None, None, CanSensitive: true, CanManage: true);

    private static readonly ParsedSchema Whole = S("""
        {"components":[{"type":"text","key":"account","label":"حساب","sensitive":true,"mask":"all"},
          {"type":"user","key":"officer","label":"کارشناس","sensitive":true,"mask":"all"},
          {"type":"text","key":"card","label":"کارت","sensitive":true,"mask":"all"},
          {"type":"grid","key":"pins","label":"رمزها","components":[{"type":"text","key":"bank","label":"بانک"},
            {"type":"text","key":"pin","label":"رمز","sensitive":true,"mask":"all"}]}]}
        """);

    private static readonly ParsedSchema LastFour = S("""
        {"components":[{"type":"text","key":"account","label":"حساب","sensitive":true},
          {"type":"user","key":"officer","label":"کارشناس","sensitive":true},
          {"type":"text","key":"cardNo","label":"شمارهٔ کارت","sensitive":true,"mask":"last4"},
          {"type":"text","key":"cardAll","label":"کارت کامل","sensitive":true,"mask":"all"},
          {"type":"grid","key":"pins","label":"رمزها","components":[{"type":"text","key":"bank","label":"بانک"},
            {"type":"text","key":"pin","label":"رمز","sensitive":true}]}]}
        """);

    [Fact]
    public void AWeakerMaskIsRefusedToAnyoneButADesignerWhoReadsTheValue()
    {
        var plain = D("""{"account":"AB-123456"}""");
        Assert.Contains("account", RecordStore.Plan(plain, Whole, LastFour, [], Clerk).Refusals.Keys);
        Assert.Empty(RecordStore.Plan(plain, Whole, LastFour, [], Designer).Refusals);
        // a designer who does not read sensitive values does not decide it either
        Assert.Contains("account", RecordStore.Plan(plain, Whole, LastFour, [], Designer with { CanSensitive = false }).Refusals.Keys);
        // a stronger mask, or the same one, shows no more: it moves
        Assert.Empty(RecordStore.Plan(plain, LastFour, Whole, [], Clerk).Refusals);
        // an empty value shows nothing, and a person is masked whole by either mask
        Assert.Empty(RecordStore.Plan(D("""{"account":""}"""), Whole, LastFour, [], Clerk).Refusals);
        Assert.Empty(RecordStore.Plan(D("""{"officer":{"id":"7a4c0e3e-6b7e-4d43-9a63-1b5f2a0b8c11","name":"علی"}}"""), Whole, LastFour, [], Clerk).Refusals);
    }

    [Fact]
    public void ATableCellMaskedLessIsAMaskLifted()
    {
        var rows = D("""{"pins":[{"bank":"ملی","pin":"98765"}]}""");
        Assert.Contains("pins", RecordStore.Plan(rows, Whole, LastFour, [], Clerk).Refusals.Keys);
        // the cell is empty in every row: nothing to show
        Assert.Empty(RecordStore.Plan(D("""{"pins":[{"bank":"ملی"}]}"""), Whole, LastFour, [], Clerk).Refusals);
        Assert.Empty(RecordStore.Plan(rows, Whole, LastFour, [], Designer).Refusals);
    }

    [Fact]
    public void AValueMaskedWholeGoesOnlyIntoAFieldThatMasksItWhole()
    {
        var data = D("""{"card":"6037991234567890"}""");
        var less = RecordStore.Plan(data, Whole, LastFour, [new FieldMove("card", "cardNo")], Designer);
        Assert.Contains("به همان اندازه بپوشاند", Assert.Single(less.Refusals["cardNo"]));
        var whole = RecordStore.Plan(data, Whole, LastFour, [new FieldMove("card", "cardAll")], Designer);
        Assert.Empty(whole.Refusals);
        Assert.Equal("6037991234567890", whole.Data["cardAll"]!.GetValue<string>());

        // the same rule over definitions, for a bulk move's mapping (before any record)
        Assert.True(RecordStore.ShowsMore(Whole.Field("card")!, LastFour.Field("cardNo")!));
        Assert.False(RecordStore.ShowsMore(Whole.Field("card")!, LastFour.Field("cardAll")!));
        Assert.False(RecordStore.ShowsMore(LastFour.Field("cardNo")!, LastFour.Field("cardAll")!));
        Assert.True(RecordStore.ShowsMore(Whole.Field("pins")!, LastFour.Field("pins")!));
        // people are masked whole by any mask
        Assert.False(RecordStore.ShowsMore(Whole.Field("officer")!, LastFour.Field("officer")!));
    }

    private const string HiddenFromSome = """{"hiddenFor":[{"type":"user","id":"5d0e8a52-3f3a-4f7e-9a51-0c6e2b9d1a77","name":"r"}]}""";

    private static readonly ParsedSchema Hiding = S($$"""
        {"components":[{"type":"textarea","key":"memo","label":"یادداشت","access":{{HiddenFromSome}}},
          {"type":"text","key":"ref","label":"ارجاع","sensitive":true,"mask":"all","access":{{HiddenFromSome}}},
          {"type":"textarea","key":"old","label":"قدیمی","access":{{HiddenFromSome}}},
          {"type":"number","key":"salary","label":"حقوق","access":{{HiddenFromSome}}}]}
        """);

    private static readonly ParsedSchema Showing = S($$"""
        {"components":[{"type":"textarea","key":"memo","label":"یادداشت"},
          {"type":"text","key":"ref","label":"ارجاع","sensitive":true,"access":{{HiddenFromSome}}},
          {"type":"textarea","key":"note","label":"یادداشت تازه"},
          {"type":"number","key":"salary","label":"حقوق","access":{{HiddenFromSome}}}]}
        """);

    [Fact]
    public void AFieldHiddenFromTheMoverIsDecidedWithoutItsValue()
    {
        var hidden = new Dictionary<string, string> { ["memo"] = "hidden", ["ref"] = "hidden", ["old"] = "hidden", ["salary"] = "hidden" };
        var blind = Clerk with { FromAccess = hidden, ToAccess = new Dictionary<string, string> { ["ref"] = "hidden", ["salary"] = "hidden" } };
        foreach (var data in new[] { D("""{"memo":"اخطار","ref":"R-123456","old":"x","salary":5000}"""), D("{}") })
        {
            var plan = RecordStore.Plan(data, Hiding, Showing, [new FieldMove("old", "note")], blind);
            // shown to more people, masked less, carried by a pair: refused whether the record holds anything or not
            Assert.Equal(new[] { "memo", "note", "ref" }, plan.Refusals.Keys.Order(StringComparer.Ordinal));
            // a field the current version hides from the same people moves as it is, without anyone reading it
            Assert.Equal(data["salary"]?.ToJsonString(), plan.Data["salary"]?.ToJsonString());
        }
        // a designer who reads the values decides with them, as before
        Assert.Empty(RecordStore.Plan(D("""{"memo":"اخطار","ref":"R-123456"}"""), Hiding, Showing, [], Designer).Refusals);
    }

    [Fact]
    public void TheFieldsWhoseRulesReadAValueThePersonDoesNotReadAreFoundThroughCalculationsAndContainers()
    {
        var schema = S("""
            {"components":[{"type":"number","key":"salary","label":"حقوق"},{"type":"number","key":"tax","label":"مالیات","calc":"salary * 0.1"},
              {"type":"text","key":"band","label":"رده","requiredIf":"tax > 100"},
              {"type":"text","key":"note","label":"یادداشت","validation":{"expr":"value != '' || salary < 10"}},
              {"type":"section","key":"extra","label":"بیشتر","visibleIf":"salary > 0","components":[{"type":"text","key":"inside","label":"درون"}]},
              {"type":"grid","key":"rows","label":"ردیف‌ها","components":[{"type":"number","key":"share","label":"سهم","calc":"salary / 2"}]},
              {"type":"text","key":"free","label":"آزاد","requiredIf":"name != ''"},{"type":"text","key":"name","label":"نام"}]}
            """);
        Assert.Equal(new[] { "band", "inside", "note", "rows", "salary", "tax" },
            RecordStore.ReadingUnread(schema, ["salary"]).Order(StringComparer.Ordinal));
        Assert.Empty(RecordStore.ReadingUnread(schema, []));
    }

    [Fact]
    public void DataReadAcrossVersionsKeepsTheStrongestMaskOfThem()
    {
        var data = D("""{"account":"AB-123456","pins":[{"bank":"ملی","pin":"98765"}]}""");
        foreach (var order in new[] { new[] { LastFour, Whole }, new[] { Whole, LastFour } })
        {
            var masked = new List<string>();
            var shown = new RecordStore.VersionsReader(order, None).ForReader(data, canSensitive: false, masked);
            Assert.Equal("••••••", shown["account"]!.GetValue<string>());
            Assert.Equal("••••••", shown["pins"]![0]!["pin"]!.GetValue<string>());
            Assert.Equal("ملی", shown["pins"]![0]!["bank"]!.GetValue<string>());
            Assert.Equal(new[] { "account", "pins" }, masked.Order(StringComparer.Ordinal));
        }
        // under the masks that show the last four characters alone, as they do
        Assert.Equal("••••3456", new RecordStore.VersionsReader([LastFour], None).ForReader(data, false, [])["account"]!.GetValue<string>());
    }
}
