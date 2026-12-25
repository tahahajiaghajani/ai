using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>«مدیر واحد نمره‌ها را وارد می‌کند. کارمند آن‌ها را می‌بیند …»: the employee chosen in the start form does the step and is told, by the engine's rule that
/// reads a person from the case.</summary>
public class PersonOfTheCaseTests
{
    private static readonly PlanField Score = Field("نمره", "number", true, "start");
    private static PlanField Employee(string step = "start") => Field("کارمند", "user", true, step);
    private static PlanStep Told(string id, PlanActor to) => new() { Id = id, Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = to } };

    [Fact]
    public async Task Whoever_is_chosen_in_the_form_does_the_step_and_is_told()
    {
        var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند")), Told("n", Role("کارمند"))], Employee(), Score));
        Clean(c);
        var key = FieldOf(c, "کارمند").Key;
        var rule = Model(c).Nodes["Activity_s1"].Config["assignment"]!.AsObject();
        Assert.Equal(("variable", key), (rule["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>()));
        Assert.Contains("«کارمند»", Step(c, "s1").Actor);
        Assert.Equal(key, Model(c).Nodes["Activity_n"].Config["connector"]!["to"]!.GetValue<string>());
    }

    [Fact]
    public async Task Whoever_a_step_chooses_does_the_next_one()
    {
        // «رئیس اداره کارشناس مسئول را تعیین می‌کند. کارشناس مسئول …»، «… نام جانشین را ثبت می‌کند. جانشین …»
        foreach (var (label, called) in new[] { ("کارشناس مسئول", "کارشناس مسئول"), ("نام جانشین", "جانشین") })
        {
            var c = await Compile(Plan("رسیدگی", [Task("s1", "تعیین " + called, Person("احمدی"), label), Task("s2", "رسیدگی", Role(called))], Score, Field(label, "user", true, "s1")));
            Clean(c);
            var rule = Model(c).Nodes["Activity_s2"].Config["assignment"]!.AsObject();
            Assert.Equal(("variable", FieldOf(c, label).Key), (rule["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>()));
            Assert.Contains($"«{label}»", Step(c, "s2").Actor);
        }
    }

    [Fact]
    public async Task Without_a_person_field_of_that_name_the_person_is_asked()
    {
        // a text of that name is nobody the engine can give work to
        foreach (var field in new[] { Field("کارمند", "text", true, "start"), Field("همکار جایگزین", "user", true, "start") })
        {
            var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], field, Score));
            Assert.Equal("actor:s1", Assert.Single(c.Questions).Id);
        }
    }

    [Fact]
    public async Task A_person_who_is_chosen_later_or_kept_secret_does_no_step()
    {
        var later = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند")), Task("s2", "انتخاب کارمند", Person("احمدی"), "کارمند")], Score, Employee("s2")));
        Assert.Equal("actor:s1", Assert.Single(later.Questions).Id);
        var secret = Employee();
        secret.Sensitive = true;
        var hidden = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], secret, Score));
        Assert.Equal("actor:s1", Assert.Single(hidden.Questions).Id);
    }

    [Fact]
    public async Task An_answer_about_who_it_is_comes_before_the_field()
    {
        var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], Employee(), Score), answers: [Answer("actor:s1", "user:" + Ahmadi)]);
        Clean(c);
        Assert.Equal("user", Model(c).Nodes["Activity_s1"].Config["assignment"]!["rule"]!.GetValue<string>());
    }
}
