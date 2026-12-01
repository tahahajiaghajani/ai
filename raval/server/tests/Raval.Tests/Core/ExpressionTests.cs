using System.Text.Json.Nodes;
using Raval.Core.Expressions;

namespace Raval.Tests.Core;

public class ExpressionTests
{
    private readonly ExpressionEngine _e = new();

    [Fact]
    public void Arithmetic()
    {
        var v = _e.Evaluate("round(sum(items.map(x => x.qty * x.price)) * 1.09)", new Dictionary<string, JsonNode?>
        {
            ["items"] = JsonNode.Parse("""[{"qty":2,"price":100},{"qty":1,"price":50}]"""),
        });
        Assert.Equal(273, v!.GetValue<long>());
    }

    [Fact]
    public void Helpers()
    {
        Assert.True(_e.EvaluateBool("validNationalCode(code) && contains(name, 'علی')", new Dictionary<string, JsonNode?> { ["code"] = "0499370899", ["name"] = "علي رضایی" }));
        Assert.Equal("1405/09/10", _e.Evaluate("jalali('2026-12-01')", new Dictionary<string, JsonNode?>())!.GetValue<string>());
    }

    [Fact]
    public void GridColumnAggregates()
    {
        var vars = new Dictionary<string, JsonNode?> { ["items"] = JsonNode.Parse("""[{"amount":"۱۲۰"},{"amount":30},{"note":"x"},null]""") };
        Assert.Equal(150, _e.Evaluate("sumOf(items, 'amount')", vars)!.GetValue<long>());
        Assert.Equal(120, _e.Evaluate("maxOf(items, 'amount')", vars)!.GetValue<long>());
        Assert.Equal(0, _e.Evaluate("minOf(items, 'amount')", vars)!.GetValue<long>()); // the row without amount counts as 0
        Assert.Equal(0, _e.Evaluate("sumOf(empty, 'amount')", new Dictionary<string, JsonNode?> { ["empty"] = new JsonArray() })!.GetValue<long>());
    }

    [Fact]
    public void Sandbox()
    {
        Assert.Throws<ExpressionException>(() => _e.Evaluate("(() => { while(true){} })()", new Dictionary<string, JsonNode?>()));
        Assert.Throws<ExpressionException>(() => _e.Evaluate("System.IO.File", new Dictionary<string, JsonNode?>()));
    }

    [Fact]
    public void Script()
    {
        var vars = new JsonObject { ["amount"] = 1000 };
        var r = _e.RunScript("vars.fee = vars.amount * 0.01; return { level: vars.amount > 500 ? 'high' : 'low' };", vars);
        Assert.Equal(10, r["fee"]!.GetValue<double>());
        Assert.Equal("high", r["level"]!.GetValue<string>());
    }
}
