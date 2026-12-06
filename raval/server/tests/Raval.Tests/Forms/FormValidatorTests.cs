using System.Text.Json.Nodes;
using Raval.Core.Expressions;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Tests.Forms;

/// <summary>The server copy of the web's validateForm/fieldMode/applyCalcs (FormValidator) and the value normalizer.</summary>
public class FormValidatorTests
{
    private readonly FormValidator _v = new(new ExprRunner(new ExpressionEngine()));

    private static ParsedSchema S(string json) => ParsedSchema.Parse(JsonNode.Parse(json)!.AsObject());
    private static JsonObject D(string json) => JsonNode.Parse(json)!.AsObject();

    private const string Iranian = """
        {"components":[
          {"type":"text","key":"name","label":"نام","required":true},
          {"type":"nationalCode","key":"nc","label":"کد ملی"},
          {"type":"legalId","key":"lid","label":"شناسهٔ ملی"},
          {"type":"sheba","key":"sheba","label":"شبا"},
          {"type":"card","key":"card","label":"کارت"},
          {"type":"mobile","key":"mobile","label":"همراه"},
          {"type":"postalCode","key":"postal","label":"کد پستی"},
          {"type":"email","key":"email","label":"ایمیل"},
          {"type":"phone","key":"phone","label":"تلفن"},
          {"type":"date","key":"day","label":"تاریخ"},
          {"type":"time","key":"at","label":"ساعت"},
          {"type":"number","key":"n","label":"عدد"}
        ]}
        """;

    [Fact]
    public void RequiredAndIranianValidators()
    {
        var s = S(Iranian);
        var errors = _v.Validate(s, D("""
            {"nc":"0499370898","lid":"10101234567","sheba":"IR820540102680020817909001","card":"6037991234567890",
             "mobile":"0912123456","postal":"0123456789","email":"a@b","phone":"12","day":"2026-13-01","at":"25:00","n":"abc"}
            """), null);
        Assert.Equal("«نام» لازم است.", errors["name"][0]);
        Assert.Equal("کد ملی درست نیست.", errors["nc"][0]);
        Assert.Equal("شناسهٔ ملی درست نیست.", errors["lid"][0]);
        Assert.Equal("شمارهٔ شبا درست نیست.", errors["sheba"][0]);
        Assert.Equal("شمارهٔ کارت درست نیست.", errors["card"][0]);
        Assert.Equal("شمارهٔ همراه درست نیست.", errors["mobile"][0]);
        Assert.Equal("کد پستی درست نیست.", errors["postal"][0]);
        Assert.Equal("ایمیل درست نیست.", errors["email"][0]);
        Assert.Equal("شمارهٔ تلفن درست نیست.", errors["phone"][0]);
        Assert.Equal("تاریخ درست نیست.", errors["day"][0]);
        Assert.Equal("ساعت درست نیست.", errors["at"][0]);
        Assert.Equal("عدد درست نیست.", errors["n"][0]);

        var ok = _v.Validate(s, D("""
            {"name":"علی","nc":"0499370899","lid":"10100331014","sheba":"IR820540102680020817909002","card":"6219861034529007",
             "mobile":"+989121234567","postal":"1193653471","email":"ali@bank.ir","phone":"021-88776655","day":"2026-12-01","at":"09:30","n":"۱۲٬۵۰۰"}
            """), null);
        Assert.Empty(ok);
    }

    [Fact]
    public void ConditionsStatesAndContainers()
    {
        var s = S("""
            {"components":[
              {"type":"checkbox","key":"married","label":"متأهل"},
              {"type":"text","key":"spouse","label":"نام همسر","required":true,"visibleIf":"married"},
              {"type":"number","key":"amount","label":"مبلغ"},
              {"type":"text","key":"reason","label":"دلیل","requiredIf":"amount > 1000"},
              {"type":"text","key":"locked","label":"قفل","required":true,"readOnlyIf":"amount > 5"},
              {"type":"section","key":"extra","visibleIf":"amount > 100","components":[
                {"type":"text","key":"guarantor","label":"ضامن","required":true}
              ]},
              {"type":"checkbox","key":"agree","label":"قبول دارم","required":true}
            ]}
            """);
        // spouse hidden, reason not required (50 <= 1000), guarantor's section hidden, "locked" read-only (50 > 5)
        Assert.Empty(_v.Validate(s, D("""{"married":false,"amount":50,"agree":true}"""), null));
        // with amount <= 5 "locked" is editable and required
        var e1b = _v.Validate(s, D("""{"married":false,"amount":3,"agree":true}"""), null);
        Assert.Equal(["locked"], e1b.Keys);
        var e2 = _v.Validate(s, D("""{"married":true,"amount":2000,"agree":false}"""), null);
        Assert.Contains("spouse", e2.Keys);
        Assert.Contains("reason", e2.Keys);
        Assert.Contains("guarantor", e2.Keys);
        Assert.Equal("«قبول دارم» لازم است.", e2["agree"][0]);   // a required checkbox must be ticked
        Assert.DoesNotContain("locked", e2.Keys);                 // read-only: not validated

        // process step states override the schema
        var states = new Dictionary<string, string> { ["spouse"] = "hidden", ["guarantor"] = "readonly", ["locked"] = "editable", ["agree"] = "readonly", ["reason"] = "required" };
        var e3 = _v.Validate(s, D("""{"married":true,"amount":2000}"""), states);
        Assert.Equal(["locked", "reason"], e3.Keys.Order());
    }

    [Fact]
    public void Rules()
    {
        var s = S("""
            {"components":[
              {"type":"number","key":"age","label":"سن","validation":{"min":18,"max":65}},
              {"type":"text","key":"code","label":"کد","validation":{"minLength":3,"maxLength":5,"pattern":"^[A-Z]+\\d*$","patternMessage":"با حرف بزرگ شروع شود."}},
              {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"},{"value":"c","label":"ج"}],"validation":{"min":2}},
              {"type":"currency","key":"loan","label":"وام","validation":{"expr":"value <= age * 1000000","exprMessage":"وام بیش از سقف است."}},
              {"type":"select","key":"city","label":"شهر","options":[{"value":"thr","label":"تهران"}]}
            ]}
            """);
        var e = _v.Validate(s, D("""{"age":"۱۷","code":"ab","tags":["a"],"loan":30000000,"city":"shz"}"""), null);
        Assert.Equal("حداقل ۱۸ است.", e["age"][0]);
        Assert.Equal("دست‌کم ۳ نویسه لازم است.", e["code"][0]);
        Assert.Equal("دست‌کم ۲ مورد انتخاب کنید.", e["tags"][0]);
        Assert.Equal("وام بیش از سقف است.", e["loan"][0]);
        Assert.Equal("گزینهٔ انتخاب‌شده معتبر نیست.", e["city"][0]);
        var e2 = _v.Validate(s, D("""{"age":70,"code":"abc","tags":["a","x"]}"""), null);
        Assert.Equal("حداکثر ۶۵ است.", e2["age"][0]);
        Assert.Equal("با حرف بزرگ شروع شود.", e2["code"][0]);
        Assert.Equal("گزینهٔ انتخاب‌شده معتبر نیست.", e2["tags"][0]);
        Assert.Empty(_v.Validate(s, D("""{"age":30,"code":"AB12","tags":["a","c"],"loan":30000000,"city":"thr"}"""), null));
    }

    [Fact]
    public void CalculationsAndGrids()
    {
        var s = S("""
            {"components":[
              {"type":"text","key":"first","label":"نام"},
              {"type":"text","key":"last","label":"نام خانوادگی"},
              {"type":"calc","key":"full","label":"نام کامل","calc":"first + ' ' + last"},
              {"type":"currency","key":"amount","label":"مبلغ"},
              {"type":"percent","key":"rate","label":"نرخ"},
              {"type":"calc","key":"fee","label":"کارمزد","calc":"round(amount * rate / 100)"},
              {"type":"calc","key":"total","label":"جمع","calc":"amount + fee"},
              {"type":"calc","key":"managerName","label":"مدیر","calc":"manager.name"},
              {"type":"user","key":"manager","label":"مدیر"},
              {"type":"grid","key":"items","label":"اقلام","minRows":1,"maxRows":3,"components":[
                {"type":"text","key":"title","label":"شرح","required":true},
                {"type":"number","key":"qty","label":"تعداد"},
                {"type":"currency","key":"price","label":"قیمت"},
                {"type":"calc","key":"line","label":"جمع ردیف","calc":"qty * price"}
              ]}
            ]}
            """);
        var d = _v.ApplyCalcs(s, D("""{"first":"علی","amount":1000000,"rate":2.5,"items":[{"title":"میز","qty":2,"price":500},{"title":"صندلی","qty":4,"price":100}]}"""));
        Assert.Equal("علی ", d["full"]!.GetValue<string>());              // missing text reads as "" (same as the browser)
        Assert.Equal(25000, d["fee"]!.GetValue<long>());
        Assert.Equal(1025000, d["total"]!.GetValue<long>());               // depends on another calc (second pass)
        Assert.Null(d["managerName"]);                                     // member access on a missing object is null-safe
        Assert.Equal(1000, d["items"]![0]!["line"]!.GetValue<long>());
        Assert.Equal(400, d["items"]![1]!["line"]!.GetValue<long>());

        var e = _v.Validate(s, D("""{"items":[{"qty":1}]}"""), null);
        Assert.Equal("ردیف ۱: «شرح» لازم است.", e["items"][0]);
        var e2 = _v.Validate(s, D("""{"items":[]}"""), null);
        Assert.Equal("دست‌کم ۱ ردیف لازم است.", e2["items"][0]);         // a minimum holds on an empty grid, required or not
        var e3 = _v.Validate(s, D("""{"items":[{"title":"a"},{"title":"b"},{"title":"c"},{"title":"d"}]}"""), null);
        Assert.Equal("حداکثر ۳ ردیف مجاز است.", e3["items"][0]);
        var e4 = _v.Validate(s, D("""{"items":[{"title":"a","qty":"x"}]}"""), null);
        Assert.Equal("ردیف ۱: عدد درست نیست.", e4["items"][0]);
    }

    /// <summary>A designer's minimum number of rows or items (grid minRows; min of multiselect, checkboxes, users, files)
    /// holds when the value is empty too, not only when «required» is ticked; same cases as parity.test.ts.</summary>
    [Fact]
    public void MinimumItemsHoldOnEmptyValues()
    {
        var s = S("""
            {"components":[
              {"type":"checkbox","key":"guaranteed","label":"ضمانت دارد"},
              {"type":"grid","key":"guarantors","label":"ضامن‌ها","minRows":2,"visibleIf":"guaranteed","components":[
                {"type":"text","key":"name","label":"نام"},
                {"type":"checkboxes","key":"docs","label":"مدارک","options":[{"value":"id","label":"شناسنامه"},{"value":"pay","label":"فیش"}],"validation":{"min":1}}]},
              {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"}],"validation":{"min":2}},
              {"type":"users","key":"reviewers","label":"بازبین‌ها","validation":{"min":1}},
              {"type":"files","key":"scans","label":"اسکن‌ها","validation":{"min":1}},
              {"type":"grid","key":"notes","label":"یادداشت‌ها","validation":{"min":1},"components":[{"type":"text","key":"t","label":"متن"}]},
              {"type":"grid","key":"free","label":"آزاد","components":[{"type":"text","key":"t","label":"متن"}]},
              {"type":"multiselect","key":"zero","label":"صفر","options":[{"value":"a","label":"الف"}],"validation":{"min":0,"max":1}},
              {"type":"users","key":"locked","label":"قفل","validation":{"min":1},"readOnlyIf":"true"}
            ]}
            """);
        foreach (var data in new[] { """{"guaranteed":true}""", """{"guaranteed":true,"guarantors":[],"tags":[],"reviewers":null,"scans":[],"notes":[],"free":[],"zero":[]}""" })
        {
            var e = _v.Validate(s, D(data), null);
            Assert.Equal("دست‌کم ۲ ردیف لازم است.", e["guarantors"][0]);
            Assert.Equal("دست‌کم ۲ مورد انتخاب کنید.", e["tags"][0]);
            Assert.Equal("دست‌کم ۱ مورد انتخاب کنید.", e["reviewers"][0]);
            Assert.Equal("دست‌کم ۱ مورد انتخاب کنید.", e["scans"][0]);
            Assert.Equal("دست‌کم ۱ مورد انتخاب کنید.", e["notes"][0]);
            // no minimum, a zero minimum, a read-only field: no error
            Assert.Equal(["guarantors", "notes", "reviewers", "scans", "tags"], e.Keys.Order(StringComparer.Ordinal).ToArray());
        }
        // a hidden grid is not checked; a row's cell keeps its own minimum
        Assert.False(_v.Validate(s, D("""{"guaranteed":false}"""), null).ContainsKey("guarantors"));
        var cells = _v.Validate(s, D("""{"guaranteed":true,"guarantors":[{"name":"الف","docs":["id"]},{"name":"ب"}]}"""), null);
        Assert.Equal("ردیف ۲: دست‌کم ۱ مورد انتخاب کنید.", cells["guarantors"][0]);
        var ok = _v.Validate(s, D("""
            {"guaranteed":true,"guarantors":[{"name":"الف","docs":["id"]},{"name":"ب","docs":["pay"]}],"tags":["a","b"],
             "reviewers":[{"id":"0197a5a4-2d3a-7000-8000-000000000001","name":"x"}],"scans":[{"id":"0197a5a4-2d3a-7000-8000-000000000002","name":"a.pdf"}],"notes":[{"t":"x"}]}
            """), null);
        Assert.Empty(ok);
    }

    /// <summary>A row limit that is not a whole number (the linter refuses one; a schema saved before it may hold one)
    /// counts as the browser counts it: «at least 0.5 rows» is at least one, «at most 2.5» at most two; same cases as
    /// parity.test.ts.</summary>
    [Fact]
    public void FractionalRowLimitsCountAsInTheBrowser()
    {
        var s = S("""
            {"components":[
              {"type":"grid","key":"g","label":"ضامن‌ها","minRows":0.5,"maxRows":2.5,"components":[{"type":"text","key":"n","label":"نام"}]},
              {"type":"grid","key":"h","label":"اقلام","minRows":"1.5","components":[{"type":"text","key":"n","label":"نام"}]}
            ]}
            """);
        var empty = _v.Validate(s, D("{}"), null);
        Assert.Equal("دست‌کم ۱ ردیف لازم است.", Assert.Single(empty["g"]));
        Assert.Equal("دست‌کم ۲ ردیف لازم است.", Assert.Single(empty["h"]));
        var one = _v.Validate(s, D("""{"g":[{"n":"a"}],"h":[{"n":"a"}]}"""), null);
        Assert.Equal(["h"], one.Keys.ToArray());
        Assert.Equal("دست‌کم ۲ ردیف لازم است.", Assert.Single(one["h"]));
        var three = _v.Validate(s, D("""{"g":[{"n":"a"},{"n":"b"},{"n":"c"}],"h":[{"n":"a"},{"n":"b"}]}"""), null);
        Assert.Equal(["g"], three.Keys.ToArray());
        Assert.Equal("حداکثر ۲ ردیف مجاز است.", Assert.Single(three["g"]));

        // the designer is told to write whole numbers
        var issues = FormLinter.Lint(JsonNode.Parse("""{"components":[{"type":"grid","key":"g","label":"ضامن‌ها","minRows":0.5,"maxRows":2.5,"components":[{"type":"text","key":"n","label":"نام"}]}]}"""));
        Assert.Equal(2, issues.Count(i => i.Severity == "error" && i.Key == "g" && i.Message.Contains("عدد صحیح")));
        Assert.False(FormLinter.HasErrors(FormLinter.Lint(JsonNode.Parse("""{"components":[{"type":"grid","key":"g","label":"ضامن‌ها","minRows":1,"maxRows":3.0,"components":[{"type":"text","key":"n","label":"نام"}]}]}"""))));
    }

    [Fact]
    public void TextHelpersReadValuesAsTheBrowserDoes()
    {
        // an empty hidden, number or user field is null in expressions (MissingValue), a member of a missing object undefined:
        // the text helpers read both as no text and a list as its items joined with commas, as the browser does
        // (String(v ?? "")), so the calc the person saw is the one stored (the same case in parity.test.ts)
        var s = S("""
            {"components":[
              {"type":"hidden","key":"ref"},
              {"type":"number","key":"n","label":"عدد"},
              {"type":"user","key":"manager","label":"مدیر"},
              {"type":"multiselect","key":"tags","label":"برچسب‌ها","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"}]},
              {"type":"calc","key":"code","label":"کد","calc":"upper(ref)"},
              {"type":"calc","key":"note","label":"یادداشت","calc":"trim(n)"},
              {"type":"calc","key":"isNew","label":"تازه","calc":"iif(contains(ref, 'n'), 'yes', 'no')"},
              {"type":"calc","key":"boss","label":"مدیر","calc":"lower(manager.name) + faDigits(n)"},
              {"type":"calc","key":"refLength","label":"طول","calc":"len(trim(ref))"},
              {"type":"calc","key":"tagText","label":"برچسب‌ها","calc":"toText(tags)"},
              {"type":"text","key":"title","label":"عنوان","visibleIf":"!startsWith(ref, 'n')"}
            ]}
            """);
        var d = _v.ApplyCalcs(s, D("{}"));
        Assert.Equal("", d["code"]!.GetValue<string>());
        Assert.Equal("", d["note"]!.GetValue<string>());
        Assert.Equal("no", d["isNew"]!.GetValue<string>());
        Assert.Equal("", d["boss"]!.GetValue<string>());
        Assert.Equal(0, d["refLength"]!.GetValue<long>());
        Assert.Equal("", d["tagText"]!.GetValue<string>());
        Assert.True(_v.Mode(s.Fields.Single(f => f.Key == "title"), FormValidator.Scope(s, d), null).Visible);

        var full = _v.ApplyCalcs(s, D("""{"ref":"new-7","n":12,"tags":["a","b"]}"""));
        Assert.Equal("NEW-7", full["code"]!.GetValue<string>());
        Assert.Equal("12", full["note"]!.GetValue<string>());
        Assert.Equal("yes", full["isNew"]!.GetValue<string>());
        Assert.Equal("۱۲", full["boss"]!.GetValue<string>());
        Assert.Equal("a,b", full["tagText"]!.GetValue<string>());
        Assert.False(_v.Mode(s.Fields.Single(f => f.Key == "title"), FormValidator.Scope(s, full), null).Visible);
    }

    [Fact]
    public void SingleValueFieldsTakeOneValue()
    {
        var s = S("""
            {"components":[
              {"type":"text","key":"name","label":"نام","validation":{"pattern":"^\\d{3}$","maxLength":3}},
              {"type":"nationalCode","key":"nc","label":"کد ملی"},
              {"type":"phone","key":"phone","label":"تلفن"},
              {"type":"select","key":"city","label":"شهر","options":[{"value":"thr","label":"تهران"}]},
              {"type":"checkbox","key":"vip","label":"ویژه"},
              {"type":"number","key":"n","label":"عدد"},
              {"type":"date","key":"day","label":"روز"}
            ]}
            """);
        // a list or an object slipped past the type check (String(["x"]) is "x"), the rules and the unique check
        var errors = _v.Validate(s, D("""{"name":{"x":1},"nc":["0499370899"],"phone":["02188776655"],"city":["thr"],"vip":["x"],"n":[1],"day":["2026-12-01"]}"""), null);
        Assert.Equal("مقدار درست نیست.", errors["name"][0]);
        Assert.Equal("کد ملی درست نیست.", errors["nc"][0]);
        Assert.Equal("شمارهٔ تلفن درست نیست.", errors["phone"][0]);
        Assert.Equal("گزینهٔ انتخاب‌شده معتبر نیست.", errors["city"][0]);
        Assert.Equal("مقدار درست نیست.", errors["vip"][0]);
        Assert.Equal("عدد درست نیست.", errors["n"][0]);
        Assert.Equal("تاریخ درست نیست.", errors["day"][0]);
        Assert.Equal("مقدار درست نیست.", _v.Validate(s, D("""{"name":true}"""), null)["name"][0]);
        // a mistyped Jalali date that overflowed centuries away is no date
        Assert.Equal("تاریخ درست نیست.", _v.Validate(s, D("""{"day":"2304-07-12"}"""), null)["day"][0]);
        Assert.Equal("تاریخ درست نیست.", _v.Validate(s, D("""{"day":"1799-12-31"}"""), null)["day"][0]);
        Assert.False(_v.Validate(s, D("""{"day":"1925-03-21"}"""), null).ContainsKey("day"));
        Assert.Equal("قالب مقدار درست نیست.", _v.Validate(s, D("""{"name":"12a"}"""), null)["name"][0]);
        Assert.Empty(_v.Validate(s, D("""{"name":"123","nc":"0499370899","phone":"02188776655","city":"thr","vip":true,"n":1,"day":"2026-12-01"}"""), null));
    }

    /// <summary>A lookup of several records is a list (missing: [], its fewest and most items, each item one record) and a
    /// field a lookup fills is derived — read-only and never required, as a calculation; same cases as parity.test.ts.</summary>
    [Fact]
    public void LookupsOfSeveralRecordsAndFilledFields()
    {
        var s = S("""
            {"components":[
              {"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"formKey":"c","valueField":"code","labelField":"name"},"fill":{"customerName":"name"}},
              {"type":"text","key":"customerName","label":"نام مشتری","required":true},
              {"type":"lookup","key":"items","label":"کالاها","multiple":true,"validation":{"min":1,"max":2},"optionsSource":{"formKey":"p","valueField":"code","labelField":"name"}},
              {"type":"calc","key":"n","label":"تعداد","calc":"len(items)"}
            ]}
            """);
        var scope = FormValidator.Scope(s, D("{}"));
        Assert.Equal(new FieldMode(true, false, true), _v.Mode(s.Field("customerName")!, scope, null));
        Assert.Equal(new FieldMode(true, false, false), _v.Mode(s.Field("customer")!, scope, null));
        Assert.True(JsonNode.DeepEquals(new JsonArray(), scope["items"]));
        Assert.Null(scope["customer"]);
        var empty = _v.Validate(s, D("{}"), null);
        Assert.Equal(["items"], empty.Keys.ToArray());
        Assert.Equal("دست‌کم ۱ مورد انتخاب کنید.", empty["items"][0]);
        Assert.Equal("حداکثر ۲ مورد مجاز است.", _v.Validate(s, D("""{"items":[{"value":"a"},{"value":"b"},{"value":"c"}]}"""), null)["items"][0]);
        Assert.Equal("مقدار درست نیست.", _v.Validate(s, D("""{"items":[["a"]]}"""), null)["items"][0]);
        Assert.Equal("مقدار درست نیست.", _v.Validate(s, D("""{"items":[{"value":"a"}],"customer":[{"value":"x"}]}"""), null)["customer"][0]);
        Assert.Empty(_v.Validate(s, D("""{"items":[{"value":"a"},{"value":"b"}],"customer":{"value":"x"}}"""), null));
        Assert.Equal(2, _v.ApplyCalcs(s, D("""{"items":[{"value":"a"},{"value":"b"}]}"""))["n"]!.GetValue<long>());

        // the value as stored: a record once, blanks dropped, and nothing the browser sends besides value, label and id
        var items = s.Field("items")!;
        void Same(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());
        Same("""[{"value":"a","label":null,"recordId":null},{"value":"b","label":"ب","recordId":null}]""",
            ValueNormalizer.Normalize(items, JsonNode.Parse("""["a", {"value":"b","label":"ب","fields":{"price":1}}, "a", "", null]""")));
        Same("""[{"value":"a","label":null,"recordId":null}]""", ValueNormalizer.Normalize(items, "a"));
        Same("""{"value":"x","label":null,"recordId":null}""", ValueNormalizer.Normalize(s.Field("customer")!, JsonNode.Parse("""{"value":"x","fields":{"y":1}}""")));
    }

    [Fact]
    public void RedactionFindsIdentifiersAsPeoplePrintThem()
    {
        var s = S("""
            {"components":[
              {"type":"nationalCode","key":"nc","label":"کد ملی","sensitive":true},
              {"type":"mobile","key":"m","label":"همراه","sensitive":true},
              {"type":"postalCode","key":"p","label":"کد پستی","sensitive":true},
              {"type":"currency","key":"amount","label":"مبلغ"}
            ]}
            """);
        string R(string text) => Raval.Modules.Forms.Services.FormAi.Redact(text, s);
        Assert.Equal("کد ملی: [محرمانه]", R("کد ملی: ۰۰۱-۲۳۴۵۶۷-۹"));          // the ID-card layout
        Assert.Equal("کد ملی [محرمانه].", R("کد ملی 12345679."));               // eight digits, no leading zeros
        Assert.Equal("همراه [محرمانه]", R("همراه 0912 345 6789"));
        Assert.Equal("همراه [محرمانه]", R("همراه +98 912 345 6789"));
        Assert.Equal("کد پستی [محرمانه]", R("کد پستی 11936-53471"));
        Assert.Equal("[محرمانه] [محرمانه]", R("0012345679 09121234567"));     // adjacent identifiers apart
        Assert.Equal("مبلغ 75,000,000 ریال، 2000 عدد", R("مبلغ ۷۵,۰۰۰,۰۰۰ ریال، 2000 عدد"));
    }

    [Fact]
    public void Normalizer()
    {
        FieldDef F(string type, int? decimals = null) => new() { Type = type, Key = "k", Label = "k", Decimals = decimals };
        Assert.Equal("0499370899", ValueNormalizer.Normalize(F("nationalCode"), "۰۴۹۹۳۷۰۸۹۹")!.GetValue<string>());
        Assert.Equal("0499370899", ValueNormalizer.Normalize(F("nationalCode"), "499370899")!.GetValue<string>());   // 9 digits padded
        Assert.Equal("09121234567", ValueNormalizer.Normalize(F("mobile"), "+98 912 123 4567")!.GetValue<string>());
        Assert.Equal("IR820540102680020817909002", ValueNormalizer.Normalize(F("sheba"), "820540102680020817909002")!.GetValue<string>());
        Assert.Equal(1500000, ValueNormalizer.Normalize(F("currency"), "۱٬۵۰۰٬۰۰۰")!.GetValue<long>());
        Assert.Equal(2.35, ValueNormalizer.Normalize(F("number", 2), 2.346)!.GetValue<double>());
        Assert.Equal("2026-12-01", ValueNormalizer.Normalize(F("date"), "۱۴۰۵/۰۹/۱۰")!.GetValue<string>());
        Assert.Equal("2026-12-01T11:00:00.000Z", ValueNormalizer.Normalize(F("datetime"), "1405/09/10 14:30")!.GetValue<string>());
        Assert.Equal("09:05", ValueNormalizer.Normalize(F("time"), "9:05")!.GetValue<string>());
        Assert.True(ValueNormalizer.Normalize(F("checkbox"), "بله")!.GetValue<bool>());
        Assert.Equal("علی رضایی", ValueNormalizer.Normalize(F("text"), "  علي   رضايی ")!.GetValue<string>());
        Assert.Null(ValueNormalizer.Normalize(F("text"), "   "));
        Assert.True(JsonNode.DeepEquals(new JsonArray("a"), ValueNormalizer.Normalize(F("multiselect"), "a")));
    }

    [Fact]
    public void ExpressionsMatchTheBrowserSubset()
    {
        Assert.Null(ExprRunner.Check("sum(amount, fee) > 10 && !isEmpty(name) ? 'a' : manager.name"));
        Assert.NotNull(ExprRunner.Check("items.map(x => x.qty)"));          // arrow functions: the web interpreter cannot run them
        Assert.NotNull(ExprRunner.Check("`${name}`"));                       // template literals
        Assert.NotNull(ExprRunner.Check("a = 1"));
        Assert.NotNull(ExprRunner.Check("foo(1)"));                          // unknown helper
        Assert.NotNull(ExprRunner.Check("Math.max(1, 2)"));                  // member calls
        Assert.NotNull(ExprRunner.Check("1 +"));                             // syntax
        Assert.NotNull(ExprRunner.Check("a & b"));
    }

    [Fact]
    public void Lint()
    {
        var issues = FormLinter.Lint(JsonNode.Parse("""
            {"components":[
              {"type":"text","key":"name","label":"نام"},
              {"type":"text","key":"name","label":"تکراری"},
              {"type":"text","key":"sum","label":"رزرو"},
              {"type":"text","key":"9bad","label":"بد"},
              {"type":"select","key":"city","label":"شهر"},
              {"type":"text","key":"c1","label":"الگو","validation":{"pattern":"(["}},
              {"type":"calc","key":"c2","label":"فرمول","calc":"items.map(x => x)"},
              {"type":"text","key":"c3","label":"شرط","visibleIf":"unknownField > 1"},
              {"type":"grid","key":"g","label":"جدول","components":[{"type":"grid","key":"inner","label":"درونی"}]},
              {"type":"calc","key":"a1","label":"الف","calc":"a2 + 1"},
              {"type":"calc","key":"a2","label":"ب","calc":"a1 + 1"},
              {"type":"files","key":"docs","label":"مدارک","unique":true},
              {"type":"unknownType","key":"z","label":"ناشناخته"}
            ]}
            """));
        string[] Errors(string? key) => issues.Where(i => i.Severity == "error" && i.Key == key).Select(i => i.Message).ToArray();
        Assert.NotEmpty(Errors("name"));        // duplicate
        Assert.NotEmpty(Errors("sum"));         // reserved
        Assert.NotEmpty(Errors("9bad"));        // invalid key
        Assert.NotEmpty(Errors("city"));        // no options
        Assert.NotEmpty(Errors("c1"));          // bad regex
        Assert.NotEmpty(Errors("c2"));          // outside the subset
        Assert.NotEmpty(Errors("g"));           // grid in grid
        Assert.NotEmpty(Errors("docs"));        // unique on a list type
        Assert.NotEmpty(Errors("z"));           // unknown type
        Assert.Contains(issues, i => i.Severity == "warning" && i.Key == "c3" && i.Message.Contains("unknownField"));
        Assert.Contains(issues, i => i.Severity == "warning" && i.Message.Contains("حلقه"));
        Assert.True(FormLinter.HasErrors(issues));

        var clean = FormLinter.Lint(JsonNode.Parse("""{"components":[{"type":"text","key":"title","label":"عنوان","required":true}],"settings":{"numbering":{"prefix":"REQ-","digits":4}}}"""));
        Assert.False(FormLinter.HasErrors(clean));
    }
}
