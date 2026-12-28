using System.Text.Json.Nodes;
using Raval.Modules.Automation.Model;

namespace Raval.Tests.Automation;

/// <summary>
/// Which history rows fire which triggers, without a database (Modules/Automation/Model/TriggerMatch.cs): a move to the
/// current version of a form is a change of the fields it gave values — with an edit of the person's own («update») or
/// without one («upgrade») — never of the version itself nor of a value it dropped.
/// </summary>
public class TriggerMatchTests
{
    private static TriggerDef T(string json) => TriggerDef.Parse(JsonNode.Parse(json)!.AsObject());
    private static JsonObject C(string json) => JsonNode.Parse(json)!.AsObject();

    private static readonly TriggerDef AnyUpdate = T("""{"type":"record.updated"}""");
    private static readonly TriggerDef TelUpdate = T("""{"type":"record.updated","fields":["tel"]}""");
    private static readonly TriggerDef StageNew = T("""{"type":"record.status","field":"stage","to":["new"]}""");
    private static readonly TriggerDef Archived = T("""{"type":"record.status","to":["archived"]}""");

    private static bool Fires(TriggerDef t, string action, JsonObject changes) => TriggerMatch.Matches(t, action, false, "submitted", changes);

    [Fact]
    public void AMoveIsAChangeOfTheFieldsItGaveValues()
    {
        var mapped = C("""{"phone":{"from":"0211","to":null},"tel":{"from":null,"to":"0211"},"$formVersion":{"from":1,"to":2}}""");
        Assert.True(Fires(AnyUpdate, "upgrade", mapped));
        Assert.True(Fires(TelUpdate, "upgrade", mapped));
        Assert.Equal(["tel"], TriggerMatch.ChangedFields("upgrade", mapped));

        // dropped values and the version alone: nothing of the current version changed
        var dropped = C("""{"memo":{"from":"x","to":null},"$formVersion":{"from":1,"to":2}}""");
        Assert.False(Fires(AnyUpdate, "upgrade", dropped));
        Assert.False(Fires(AnyUpdate, "upgrade", C("""{"$formVersion":{"from":1,"to":2}}""")));

        // a status field given a value by the move, not one whose value it dropped
        Assert.True(Fires(StageNew, "upgrade", C("""{"stage":{"from":null,"to":"new"},"$formVersion":{"from":1,"to":2}}""")));
        Assert.False(Fires(T("""{"type":"record.status","field":"stage"}"""), "upgrade",
            C("""{"stage":{"from":"new","to":null},"$formVersion":{"from":1,"to":2}}""")));
        // nor is a move ever a creation
        Assert.False(Fires(T("""{"type":"record.created"}"""), "upgrade", mapped));
    }

    [Fact]
    public void AnEditThatMovedTheRecordIsAnUpdateOfItsValuesNotOfItsVersion()
    {
        // a person's own edit: a value cleared is a change (the move's version is not)
        Assert.True(Fires(AnyUpdate, "update", C("""{"note":{"from":"x","to":null},"$formVersion":{"from":1,"to":2}}""")));
        // its status alone changed: a status change, no update of values
        var archived = C("""{"$status":{"from":"submitted","to":"archived"},"$formVersion":{"from":1,"to":2}}""");
        Assert.False(Fires(AnyUpdate, "update", archived));
        Assert.True(Fires(Archived, "update", archived));
        // rows that are no change of a record that exists
        Assert.False(Fires(AnyUpdate, "attach", C("""{"files":{"from":null,"to":"a"}}""")));
    }
}
