using System.Text.Json.Nodes;
using Raval.Core.Conditions;
using Raval.Core.Http;
using Raval.Modules.Documents;

namespace Raval.Tests.Documents;

public class MetadataTests
{
    private static readonly LibrarySettings Settings = new()
    {
        Columns =
        [
            new ColumnDef { Key = "owner", Label = "مسئول", Type = "user" },
            new ColumnDef { Key = "issued", Label = "تاریخ ابلاغ", Type = "date", Required = true },
            new ColumnDef { Key = "reviewers", Label = "بازبین‌ها", Type = "users" },
            new ColumnDef { Key = "amount", Label = "مبلغ", Type = "currency" },
            new ColumnDef { Key = "kind", Label = "نوع", Type = "select", Options = [new ColumnOption { Value = "c", Label = "بخشنامه" }] },
        ],
    };

    [Fact]
    public void ValuesKeepTheFormRendererShapes()
    {
        var id = Guid.NewGuid();
        var input = JsonNode.Parse($$"""
            {"owner":{"type":"user","id":"{{id}}","name":"علی رضایی"},"issued":"۱۴۰۵/۰۱/۰۱","reviewers":["{{id}}"],"amount":"۱٬۲۰۰","kind":"c","unknown":1}
            """)!.AsObject();
        var m = DocumentService.ValidateMetadata(Settings, input, requireAll: true);
        Assert.Equal(id.ToString(), m["owner"]!["id"]!.GetValue<string>());
        Assert.Equal("علی رضایی", m["owner"]!["name"]!.GetValue<string>());
        Assert.Equal("2026-03-21", m["issued"]!.GetValue<string>());
        Assert.Equal(id.ToString(), m["reviewers"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(1200m, m["amount"]!.GetValue<decimal>());
        Assert.False(m.ContainsKey("unknown"));

        // row filters read the same values in memory as in SQL (ids of people)
        var doc = new DocumentRow { Name = "a.pdf", Metadata = m };
        Assert.Equal(id.ToString(), DocAccess.FieldValue(doc, "owner")!.GetValue<string>());
        Assert.True(ConditionEvaluator.Evaluate(JsonNode.Parse("""{"field":"owner","op":"isMe"}"""), n => DocAccess.FieldValue(doc, n), new ConditionContext { UserId = id }));
        Assert.Contains("->>'id'", DocAccess.Field("owner", Settings)!.Value.Sql);
    }

    [Fact]
    public void ErrorsPerColumn()
    {
        var e = Assert.Throws<ApiException>(() => DocumentService.ValidateMetadata(Settings, JsonNode.Parse("""{"amount":"x","kind":"zz"}""")!.AsObject(), requireAll: true));
        Assert.Equal(422, e.Status);
        Assert.Contains("issued", e.Errors!.Keys);
        Assert.Contains("amount", e.Errors!.Keys);
        Assert.Contains("kind", e.Errors!.Keys);
        // uploads do not demand required columns
        Assert.Empty(DocumentService.ValidateMetadata(Settings, null, requireAll: false));
    }

    [Fact]
    public void LibrarySettingsAreValidated()
    {
        var bad = JsonNode.Parse("""{"versioning":"x","columns":[{"key":"name","label":"","type":"file"},{"key":"a","label":"الف","type":"select"}]}""")!.AsObject();
        var e = Assert.Throws<ApiException>(() => LibraryService.ValidateSettings(bad));
        Assert.Contains("versioning", e.Errors!.Keys);
        Assert.Contains("columns[0].key", e.Errors!.Keys);
        Assert.Contains("columns[0].type", e.Errors!.Keys);
        Assert.Contains("columns[1].options", e.Errors!.Keys);
        var ok = LibraryService.ValidateSettings(JsonNode.Parse("""{"allowedExtensions":["PDF",".docx"]}""")!.AsObject());
        Assert.Equal([".pdf", ".docx"], ok.AllowedExtensions);
        Assert.False(ok.AiEnabled); // a new library's AI is off until an administrator turns it on
        Assert.Equal("internal", ok.Sensitivity);
        Assert.Equal("major", ok.Versioning);
    }
}
