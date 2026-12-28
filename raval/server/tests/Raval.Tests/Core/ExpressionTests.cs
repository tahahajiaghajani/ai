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
    public void StartsWith_compares_as_the_browser_does()
    {
        // String.prototype.startsWith (web/src/lib/expr.ts) compares code units: a right-to-left mark copied along with
        // the text is no letter it skips. A culture-aware comparison skips it, and differs between ICU and older
        // Windows' NLS: the server re-validating what the browser computed must not.
        var vars = new Dictionary<string, JsonNode?> { ["t"] = "‏سلام دنیا", ["p"] = "سلام", ["marked"] = "‏سلام" };
        Assert.False(_e.EvaluateBool("startsWith(t, p)", vars));
        Assert.True(_e.EvaluateBool("startsWith(t, marked)", vars));
        Assert.True(_e.EvaluateBool("startsWith('سلام دنیا', p)", vars));
    }

    /// <summary>The text helpers read null and undefined as no text, as the browser's String(v ?? "") does
    /// (web/src/lib/expr.ts; the same cases in web/src/lib/expr.parity.test.ts), not as the words "null" and "undefined": an empty
    /// field that is not text-like (hidden, number, checkbox, user, calc …) is null in expressions, a null-safe member read
    /// of a missing property undefined.</summary>
    [Theory]
    [InlineData("x")]
    [InlineData("o.missing")]
    [InlineData("undefined")]
    public void Text_helpers_read_null_and_undefined_as_no_text(string missing)
    {
        var vars = new Dictionary<string, JsonNode?> { ["x"] = null, ["o"] = new JsonObject() };
        string Text(string expr) => _e.Evaluate(expr.Replace("$", missing), vars)!.GetValue<string>();
        bool Bool(string expr) => _e.EvaluateBool(expr.Replace("$", missing), vars);

        Assert.Equal("", Text("upper($)"));
        Assert.Equal("", Text("lower($)"));
        Assert.Equal("", Text("trim($)"));
        Assert.Equal("", Text("faDigits($)"));
        Assert.Equal("", Text("enDigits($)"));
        Assert.Equal(0, _e.Evaluate("len(trim($))".Replace("$", missing), vars)!.GetValue<long>());
        Assert.False(Bool("contains($, 'ul')"));
        Assert.False(Bool("contains($, 'def')"));
        Assert.True(Bool("contains('متن', $)"));            // "متن".includes("")
        Assert.False(Bool("startsWith($, 'n')"));
        Assert.False(Bool("startsWith($, 'u')"));
        Assert.True(Bool("startsWith('متن', $)"));
        Assert.Equal("no", Text("iif(contains($, 'n'), 'yes', 'no')"));
        Assert.False(Bool("validNationalCode($) || validLegalId($) || validSheba($) || validCard($) || validMobile($) || validPostalCode($)"));
        Assert.True(Bool("isEmpty($)"));
        Assert.Equal("", Text("toText($)"));
        // an array's items and the value looked for stay String(v), as the browser's h.map(String).includes(String(n))
        Assert.Equal(missing == "x", Bool("contains([null, 'a'], $)"));
    }

    /// <summary>Other values become text as JavaScript's String(v) makes them (the browser's helpers): a list is its items
    /// joined with commas (a multiselect field's value), not Jint's own "(2)[]".</summary>
    [Fact]
    public void Text_helpers_read_lists_as_the_browser_does()
    {
        var vars = new Dictionary<string, JsonNode?>
        {
            ["tags"] = new JsonArray("a", "b"), ["phones"] = new JsonArray("09121234567"), ["nested"] = JsonNode.Parse("[[1,2],[3]]"),
            ["due"] = new JsonArray("2026-12-01"),
        };
        Assert.Equal("a,b", _e.Evaluate("toText(tags)", vars)!.GetValue<string>());
        Assert.Equal("A,B", _e.Evaluate("upper(tags)", vars)!.GetValue<string>());
        Assert.Equal("a,b", _e.Evaluate("trim(tags)", vars)!.GetValue<string>());
        Assert.Equal("۱,۲,۳", _e.Evaluate("faDigits(nested)", vars)!.GetValue<string>());
        Assert.True(_e.EvaluateBool("startsWith(tags, 'a,') && contains(tags, 'b') && !contains(tags, 'a,b')", vars));
        Assert.True(_e.EvaluateBool("contains(nested, '1,2')", vars));
        Assert.True(_e.EvaluateBool("validMobile(phones)", vars));
        Assert.Equal("2026-12-03", _e.Evaluate("addDays(due, 2)", vars)!.GetValue<string>());
        Assert.Equal("1405/09/10", _e.Evaluate("jalali(due)", vars)!.GetValue<string>());
    }

    /// <summary>An argument a call leaves out is undefined, as in the browser. Jint hands the helper null for it, on which
    /// len, isEmpty and contains over a list threw a NullReferenceException that no fallback catches: a calc «len()» the
    /// browser shows as 0 failed the record's save.</summary>
    [Fact]
    public void A_left_out_argument_reads_as_undefined()
    {
        var none = new Dictionary<string, JsonNode?>();
        Assert.Equal(0, _e.Evaluate("len()", none)!.GetValue<long>());
        Assert.True(_e.EvaluateBool("isEmpty()", none));
        Assert.False(_e.EvaluateBool("contains([1])", none));
        Assert.True(_e.EvaluateBool("contains(['undefined'])", none));
        Assert.Equal("", _e.Evaluate("upper()", none)!.GetValue<string>());
        Assert.True(_e.EvaluateBool("startsWith('متن')", none));
        Assert.Equal(0, _e.Evaluate("diffDays('2026-12-01')", none)!.GetValue<long>());
    }

    /// <summary>lookupValue reads a column the server took with a lookup's choice (the value's own <c>fields</c> member), null
    /// when there is none; a lookup of several records gives the list of theirs. The same cases in web/src/lib/expr.parity.test.ts.</summary>
    [Fact]
    public void LookupValue_reads_the_columns_taken_with_the_choice()
    {
        var vars = new Dictionary<string, JsonNode?>
        {
            ["customer"] = JsonNode.Parse("""{"value":"C1","label":"علی","recordId":"r1","fields":{"creditLimit":100,"zero":0,"none":null}}"""),
            ["items"] = JsonNode.Parse("""[{"value":"P1","fields":{"price":100}},{"value":"P2","fields":{"price":250}},{"value":"P3"}]"""),
            ["plain"] = "C1", ["empty"] = null, ["odd"] = JsonNode.Parse("""{"fields":[1,2]}"""),
        };
        Assert.Equal(200, _e.Evaluate("lookupValue(customer, 'creditLimit') * 2", vars)!.GetValue<long>());
        Assert.Equal(0, _e.Evaluate("lookupValue(customer, 'zero')", vars)!.GetValue<long>());
        Assert.True(_e.EvaluateBool("lookupValue(customer, 'none') === null && lookupValue(customer, 'missing') === null", vars));
        Assert.True(_e.EvaluateBool("lookupValue(customer, 'toString') === null && lookupValue(customer) === null", vars));
        Assert.True(_e.EvaluateBool("lookupValue(plain, 'creditLimit') === null && lookupValue(empty, 'creditLimit') === null && lookupValue(odd, '0') === null", vars));
        Assert.Equal(350, _e.Evaluate("sum(lookupValue(items, 'price'))", vars)!.GetValue<long>());
        Assert.Equal(2, _e.Evaluate("count(lookupValue(items, 'price'))", vars)!.GetValue<long>());
        Assert.True(_e.EvaluateBool("lookupValue(items, 'price')[2] === null && len(lookupValue(items, 'price')) === 3", vars));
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
