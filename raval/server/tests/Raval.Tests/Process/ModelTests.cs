using Raval.Core.Expressions;
using Raval.Modules.Bpm.Model;

namespace Raval.Tests.Bpm;

public class ModelTests
{
    private static readonly ExpressionEngine Expr = new();

    private sealed class Refs : IReferenceChecker
    {
        public bool FormsAvailable => true;
        public Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<string>?>(key == "loan" ? ["amount", "nationalCode"] : null);
        public Task<bool> DecisionExists(string key, CancellationToken ct) => Task.FromResult(key == "authority");
        public Task<int[]?> ProcessVersions(string key, CancellationToken ct) => Task.FromResult<int[]?>(key == "child" ? [1, 2] : null);
    }

    private static readonly Guid U = Guid.NewGuid();

    [Fact]
    public void ParsesEventsGatewaysMultiInstanceBoundariesAndConfig()
    {
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "loan" } })}}
            {{B.User("review", new { assignment = B.ToUser(U), approval = true, due = new { duration = "P2D" } }, "بررسی", B.Mi(false, null, "nrOfCompletedInstances >= 2"))}}
            {{B.BoundaryTimer("late", "review", "P3D", interrupting: false)}}
            {{B.Xor("gw", "f_gw_end")}}
            {{B.Sub("sub", B.Start("s2") + B.Task("inner") + B.End("e2") + B.Flows("s2", "inner", "e2"))}}
            {{B.End("end")}}
            {{B.End("lateEnd")}}
            {{B.Flows("start", "review", "gw")}}
            {{B.Flow("gw", "sub", "amount > 1000")}}
            {{B.Flow("gw", "end")}}
            {{B.Flows("sub", "end")}}
            {{B.Flow("late", "lateEnd")}}
            """, config: new { numbering = new { prefix = "LN" } });
        var r = BpmnParser.Parse(xml);
        Assert.True(r.Ok, string.Join(" | ", r.Issues.Select(i => i.Message)));
        var m = r.Model!;
        Assert.Equal("LN", m.Config["numbering"]!["prefix"]!.GetValue<string>());
        var review = m.Node("review");
        Assert.Equal("بررسی", review.Name);
        Assert.NotNull(review.MultiInstance);
        Assert.False(review.MultiInstance!.Sequential);
        Assert.Equal("nrOfCompletedInstances >= 2", review.MultiInstance.CompletionCondition);
        Assert.Contains("late", review.Boundaries);
        Assert.False(m.Node("late").CancelActivity);
        Assert.Equal("P3D", m.Node("late").Event!.Timer!.Value);
        Assert.Equal("f_gw_end", m.Node("gw").DefaultFlow);
        Assert.Equal("amount > 1000", m.Flow("f_gw_sub").Expression);
        Assert.Equal("sub", m.Node("inner").Scope);
        Assert.Single(m.NoneStarts("sub"));
        Assert.Equal("loan", m.Node("start").Obj("form")!["key"]!.GetValue<string>());
        // the model survives the JSON round trip of process_versions.model
        var copy = ProcessModel.FromJson(m.ToJson());
        Assert.Equal(m.Nodes.Count, copy.Nodes.Count);
        Assert.Equal("P2D", copy.Node("review").Obj("due")!["duration"]!.GetValue<string>());
    }

    [Fact]
    public void RefusesDtdsAndNonBpmn()
    {
        var xxe = """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL">&e;</bpmn:definitions>""";
        var r = BpmnParser.Parse(xxe);
        Assert.Null(r.Model);
        Assert.Equal("xml", r.Issues[0].Code);
        Assert.Equal("not_bpmn", BpmnParser.Parse("<a/>").Issues[0].Code);
        Assert.Equal("empty", BpmnParser.Parse("").Issues[0].Code);
    }

    [Fact]
    public async Task LintMessagesArePersianAndPointIntoThePersonsText()
    {
        var u = Guid.NewGuid();
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.Xor("gw", "f_gw_b")}}{{B.Script("calc", "vars.total = 1;\nvars.a = ;")}}
            {{B.User("b", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "gw")}}{{B.Flow("gw", "calc", "amount >", name: "شرط ناقص")}}{{B.Flow("gw", "b", id: "f_gw_b")}}{{B.Flows("calc", "end")}}{{B.Flows("b", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, null);
        var condition = Assert.Single(r.Issues, i => i.ElementId == "f_gw_calc").Message;
        var script = Assert.Single(r.Issues, i => i.Code == "script_syntax").Message;
        foreach (var m in new[] { condition, script })
        {
            Assert.Contains("خطای نگارشی", m);
            Assert.DoesNotContain("<anonymous>", m);
            Assert.DoesNotContain("Could not prepare", m);
        }
        Assert.Contains("ناتمام", condition); // the person typed no ')' — the expression just ends too early
        Assert.Contains("سطر ۲", script); // the second line of the script, not of a wrapper around it
        Assert.Contains("«;»", script);

        // XML that cannot be read: Persian, with the place in the file
        var truncated = BpmnParser.Parse(xml[..(xml.Length / 2)]).Issues.Single();
        Assert.Equal("xml", truncated.Code);
        Assert.Contains("سطر", truncated.Message);
        Assert.DoesNotContain("Unexpected", truncated.Message);
        var dtd = BpmnParser.Parse("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e "x">]><bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"/>""").Issues.Single();
        Assert.Contains("DTD", dtd.Message);
        Assert.DoesNotContain("XmlReaderSettings", dtd.Message);
    }

    [Fact]
    public async Task LintFindsTheUsualMistakes()
    {
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "unknownForm" } })}}
            <bpmn:userTask id="noAssign" name="بی‌انجام‌دهنده"/>
            {{B.Xor("gw")}}
            {{B.Service("http", new { connector = new { type = "http", url = "https://esb.bank/api" } })}}
            {{B.Script("bad", "return {")}}
            {{B.Rule("rule", new { decisionKey = "nope" })}}
            {{B.Call("call", "missing")}}
            {{B.Timer("wait", "Pnonsense")}}
            {{B.User("approve", new { assignment = new { rule = "initiator" }, approval = true })}}
            <bpmn:complexGateway id="cx"/>
            {{B.And("dead")}}
            {{B.End("end")}}
            {{B.Flows("start", "noAssign", "gw")}}
            {{B.Flow("gw", "http", "amount > 10")}}
            {{B.Flow("gw", "bad")}}
            {{B.Flows("http", "rule", "call", "wait", "approve", "dead")}}
            {{B.Flows("bad", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        var codes = r.Issues.Select(i => (i.Code, i.ElementId)).ToList();
        Assert.False(r.CanPublish);
        Assert.Contains(("no_assignment", "noAssign"), codes);
        Assert.Contains(("no_condition", "gw"), codes);
        Assert.Contains(("no_default", "gw"), codes);
        Assert.Contains(("no_error_path", "http"), codes);
        Assert.Contains(("script_syntax", "bad"), codes);
        Assert.Contains(("unknown_decision", "rule"), codes);
        Assert.Contains(("unknown_process", "call"), codes);
        Assert.Contains(("timer", "wait"), codes);
        Assert.Contains(("maker_checker", "approve"), codes);
        Assert.Contains(("unsupported", "cx"), codes);
        Assert.Contains(("dead_end", "dead"), codes);
        Assert.Contains(("unknown_form", "start"), codes);
        Assert.Contains(r.Issues, i => i.Code == "no_due" && i.ElementId == "approve" && !i.IsError);
        Assert.All(r.Issues, i => Assert.False(string.IsNullOrWhiteSpace(i.Message)));
    }

    [Fact]
    public async Task LintChecksTheRoutingRules()
    {
        object Step(string id, object assignment) => new { assignment, due = new { duration = "P1D" } };
        var role = Guid.NewGuid();
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("noUnitVar", Step("noUnitVar", new { rule = "roleInUnit", roleId = role, unitFrom = "variable" }))}}
            {{B.User("badSource", Step("badSource", new { rule = "unitManager", unitFrom = "elsewhere" }))}}
            {{B.User("badUnitExpr", Step("badUnitExpr", new { rule = "roleInUnit", roleId = role, unitFrom = "expression", unitExpression = "branch +" }))}}
            {{B.User("noSkill", Step("noSkill", new { rule = "skill", skills = Array.Empty<object>() }))}}
            {{B.User("badLevel", Step("badLevel", new { rule = "skill", skills = new[] { new { skillId = Guid.NewGuid(), minLevel = 9 } } }))}}
            {{B.User("ok1", Step("ok1", new { rule = "roleInUnit", roleId = role, unitFrom = "variable", unitVariable = "branch", unitKind = "branch", includeSubUnits = true, pick = "leastLoaded" }))}}
            {{B.User("ok2", Step("ok2", new { rule = "unitManager", unitFrom = "initiator", unitKind = "branch" }))}}
            {{B.User("ok3", Step("ok3", new { rule = "skill", skills = new[] { new { skillId = Guid.NewGuid(), minLevel = 3 } }, pick = "queue" }))}}
            {{B.User("ok4", Step("ok4", new { rule = "unitManager", unitId = Guid.NewGuid() }))}}
            {{B.End()}}
            {{B.Flows("start", "noUnitVar", "badSource", "badUnitExpr", "noSkill", "badLevel", "ok1", "ok2", "ok3", "ok4", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        var flagged = r.Issues.Where(i => i.Code == "assignment").Select(i => i.ElementId).ToHashSet();
        Assert.Equal(new HashSet<string?> { "noUnitVar", "badSource", "badUnitExpr", "noSkill", "badLevel" }, flagged);
        Assert.Contains(r.Issues, i => i.ElementId == "badLevel" && i.Message.Contains("۱ تا ۵"));
    }

    [Fact]
    public async Task LintChecksTheOptionThatKeepsAManagerRuleOffThePersonTheStepIsAbout()
    {
        object Step(object assignment) => new { assignment, due = new { duration = "P1D" } };
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("notAManager", Step(new { rule = "initiator", skipSubject = true }))}}
            {{B.User("badVariable", Step(new { rule = "unitManager", unitFrom = "initiator", skipSubject = true, subjectVariable = "1employee" }))}}
            {{B.User("notOnOff", Step(new { rule = "initiatorManager", skipSubject = "always" }))}}
            {{B.User("noPerson", Step(new { rule = "personManager" }))}}
            {{B.User("badPerson", Step(new { rule = "personManager", variable = "applicant name" }))}}
            {{B.User("ok1", Step(new { rule = "unitManager", unitFrom = "variable", unitVariable = "unit", skipSubject = true, subjectVariable = "employee" }))}}
            {{B.User("ok2", Step(new { rule = "personManager", variable = "applicant.manager", skipSubject = true }))}}
            {{B.User("ok3", Step(new { rule = "managerChain", levels = 2, skipSubject = false, subjectVariable = "" }))}}
            {{B.User("ok4", Step(new { rule = "previousAssigneeManager", skipSubject = true, subjectVariable = "employee" }))}}
            {{B.End()}}
            {{B.Flows("start", "notAManager", "badVariable", "notOnOff", "noPerson", "badPerson", "ok1", "ok2", "ok3", "ok4", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        var flagged = r.Issues.Where(i => i.Code == "assignment").Select(i => i.ElementId).ToHashSet();
        Assert.Equal(new HashSet<string?> { "notAManager", "badVariable", "notOnOff", "noPerson", "badPerson" }, flagged);
        Assert.Contains(r.Issues, i => i.ElementId == "notAManager" && i.Message.Contains("مدیری را می‌یابند"));
        Assert.Contains(r.Issues, i => i.ElementId == "badVariable" && i.Message.Contains("1employee"));
        Assert.Contains(r.Issues, i => i.ElementId == "noPerson" && i.Message.Contains("شخص را نام می‌برد"));
        Assert.Contains("personManager", Linter.AssignmentRules);
    }

    [Fact]
    public async Task LintChecksDueSourcesAndEscalationLevels()
    {
        object Step(object due, params object[] escalations) => new { assignment = B.ToUser(U), due, escalations };
        var boss = new { rule = "unitManager", unitFrom = "initiator", unitKind = "branch" };
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("badExpr", Step(new { expression = "amount >" }))}}
            {{B.User("noTable", Step(new { decisionKey = "missing" }))}}
            {{B.User("empty", Step(new { businessTime = true }))}}
            {{B.User("lateGoal", Step(new { duration = "P1D", goal = "P2D" }))}}
            {{B.User("noAfter", Step(new { duration = "P1D" }, new { on = "pastDeadline", action = "notify" }))}}
            {{B.User("badOn", Step(new { duration = "P1D" }, new { on = "tomorrow" }))}}
            {{B.User("badTimes", Step(new { duration = "P1D" }, new { on = "deadline", times = 500 }))}}
            {{B.User("ok", Step(new { expression = "promisedAt", duration = "P2D", goal = "P1D" },
                new { on = "goal", label = "سطح ۱", action = "notify" },
                new { on = "deadline", action = "notify", to = boss },
                new { on = "pastDeadline", after = "P1D", repeat = "P1D", times = 3, action = "reassign", to = boss }))}}
            {{B.User("table", Step(new { decisionKey = "authority", decisionOutput = "deadline" }))}}
            {{B.End()}}
            {{B.Flows("start", "badExpr", "noTable", "empty", "lateGoal", "noAfter", "badOn", "badTimes", "ok", "table", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        string[] Codes(string id) => [.. r.Issues.Where(i => i.ElementId == id).Select(i => i.Code).Order()];
        Assert.Contains("due_expression", Codes("badExpr"));
        Assert.Contains("unknown_decision", Codes("noTable"));
        Assert.Contains("due_empty", Codes("empty"));
        Assert.Contains("due_goal", Codes("lateGoal"));
        Assert.Contains(r.Issues, i => i.ElementId == "noAfter" && i.Code == "escalation" && i.Message.Contains("پس از"));
        Assert.Contains("escalation", Codes("badOn"));
        Assert.Contains(r.Issues, i => i.ElementId == "badTimes" && i.Message.Contains("۱ تا ۱۰۰"));
        Assert.Empty(Codes("ok"));
        Assert.Empty(Codes("table"));
        // the case's own deadline is checked too
        var caseLevel = await Linter.Run(B.Doc($$"""{{B.Start()}}{{B.User("s", Step(new { duration = "P1D" }))}}{{B.End()}}{{B.Flows("start", "s", "end")}}""",
            new { due = new { decisionKey = "missing", expression = "amount >" } }), Expr, new Refs());
        Assert.Contains(caseLevel.Issues, i => i.ElementId is null && i.Code == "due_expression");
        Assert.Contains(caseLevel.Issues, i => i.ElementId is null && i.Code == "unknown_decision" && i.Message.Contains("missing"));
        Assert.Contains(caseLevel.Issues, i => i.ElementId is null && i.Code == "due_sources");
    }

    [Fact]
    public async Task LintChecksACommitteesMembersChairQuorumAndOutcomes()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var members = System.Text.Json.JsonSerializer.Serialize(new[] { a, b, c }.Select(x => x.ToString()));
        object Step(object committee, string? collection = null, bool approval = true) => new
        {
            assignment = new { rule = "variable", variable = "member" }, approval,
            multiInstance = new { collection = collection ?? members, elementVariable = "member" }, committee,
        };
        var mi = B.Mi(false);
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("ok", Step(new { chair = c.ToString(), quorum = 2, chairMustApprove = true, vetoOutcome = "reject" }), null, mi)}}
            {{B.User("fromForm", Step(new { chair = "form.chair", chairMustApprove = true }, "form.members"), null, mi)}}
            {{B.User("noMi", new { assignment = B.ToUser(U), approval = true, committee = new { quorum = 2 } })}}
            {{B.User("noChair", Step(new { vetoOutcome = "reject" }), null, mi)}}
            {{B.User("tooMany", Step(new { quorum = 4 }), null, mi)}}
            {{B.User("outsider", Step(new { chair = Guid.NewGuid().ToString(), chairMustApprove = true }), null, mi)}}
            {{B.User("badOutcome", Step(new { chair = c.ToString(), vetoOutcome = "block" }), null, mi)}}
            {{B.User("notApproval", Step(new { quorum = 2 }, approval: false), null, mi)}}
            {{B.User("badChair", Step(new { chair = "form.chair ==" }, "form.members"), null, mi)}}
            {{B.User("twice", Step(new { quorum = 2 }, System.Text.Json.JsonSerializer.Serialize(new[] { a.ToString(), b.ToString(), a.ToString().ToUpperInvariant() })), null, mi)}}
            {{B.End()}}
            {{B.Flows("start", "ok", "fromForm", "noMi", "noChair", "tooMany", "outsider", "badOutcome", "notApproval", "badChair", "twice", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        List<string> Committee(string id) => [.. r.Issues.Where(i => i.ElementId == id && i.Code == "committee").Select(i => i.Message)];
        Assert.Empty(Committee("ok"));
        Assert.Empty(Committee("fromForm"));
        Assert.Contains(Committee("noMi"), m => m.Contains("چندنمونه‌ای"));
        Assert.Contains(Committee("noChair"), m => m.Contains("رئیس کمیته"));
        Assert.Contains(Committee("tooMany"), m => m.Contains("۴ رأی موافق") && m.Contains("۳ عضو"));
        Assert.Contains(Committee("outsider"), m => m.Contains("در فهرست اعضای"));
        Assert.Contains(Committee("badOutcome"), m => m.Contains("block"));
        Assert.Contains(Committee("notApproval"), m => m.Contains("approve"));
        Assert.Single(Committee("badChair"));
        // one person, one vote: a member listed twice (however the id is written) is refused before publishing
        Assert.Contains(Committee("twice"), m => m.Contains("دو بار"));
        Assert.DoesNotContain(Committee("ok"), m => m.Contains("دو بار"));
    }

    [Fact]
    public async Task ValidModelPublishesAndFieldStatesAreChecked()
    {
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "loan" } })}}
            {{B.User("review", new { assignment = B.ToUser(U), due = new { duration = "P1D" }, form = new { key = "loan" }, fieldStates = new { amount = "readonly", ghost = "hidden" } })}}
            {{B.End("end")}}
            {{B.Flows("start", "review", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, new Refs());
        Assert.True(r.CanPublish, string.Join(" | ", r.Issues.Select(i => i.Message)));
        Assert.Contains(r.Issues, i => i.Code == "unknown_field" && i.Message.Contains("ghost"));
    }

    [Fact]
    public async Task EventGatewayTargetsAndSubprocessStartsAreChecked()
    {
        var xml = B.Doc($$"""
            {{B.Start("start")}}
            {{B.EventGw("eg")}}
            {{B.User("notAnEvent", new { assignment = B.ToUser(U) })}}
            {{B.Timer("t", "PT1H")}}
            <bpmn:subProcess id="sub"><bpmn:task id="lonely"/></bpmn:subProcess>
            <bpmn:subProcess id="evsub" triggeredByEvent="true"><bpmn:startEvent id="es"/></bpmn:subProcess>
            {{B.End("end")}}
            {{B.Flows("start", "eg")}}
            {{B.Flow("eg", "notAnEvent")}}
            {{B.Flow("eg", "t")}}
            {{B.Flows("notAnEvent", "sub", "end")}}
            {{B.Flows("t", "end")}}
            """);
        var r = await Linter.Run(xml, Expr, null);
        Assert.Contains(r.Issues, i => i.Code == "event_gateway_target" && i.ElementId == "eg");
        Assert.Contains(r.Issues, i => i.Code == "subprocess_start" && i.ElementId == "sub");
        Assert.Contains(r.Issues, i => i.Code == "event_subprocess" && i.ElementId == "evsub");
    }

    [Fact]
    public async Task GeneratedApprovalChainIsValidBpmnWithDiagram()
    {
        var model = BpmnWriter.ApprovalChain(new ApprovalChainInput
        {
            Name = "درخواست مرخصی",
            Key = "leave",
            Steps =
            [
                new ApprovalStep { Name = "تأیید مدیر", Assignment = System.Text.Json.Nodes.JsonNode.Parse("""{"rule":"initiatorManager"}""")!.AsObject(), Due = "P1D" },
                new ApprovalStep { Name = "تأیید منابع انسانی", Assignment = System.Text.Json.Nodes.JsonNode.Parse($$"""{"rule":"user","principals":[{"type":"user","id":"{{U}}"}]}""")!.AsObject(),
                    Condition = "days > 3", OnReject = "initiator", Due = "P2D" },
            ],
        });
        var xml = BpmnWriter.Write(model);
        Assert.Contains("bpmndi:BPMNShape", xml);
        Assert.Contains("bpmndi:BPMNEdge", xml);
        var r = await Linter.Run(xml, Expr, null);
        Assert.True(r.CanPublish, string.Join(" | ", r.Issues.Select(i => i.Message)));
        Assert.Equal(2, r.Model!.Nodes.Values.Count(n => n.Type == NodeTypes.UserTask && n.Bool("approval")));
        Assert.Contains(r.Model.Nodes.Values, n => n.Type == NodeTypes.ExclusiveGateway && n.Name == "نیاز به این مرحله؟");
    }

    [Fact]
    public void ApprovalStepsOfTheSimpleDesignerAreReadOnlyUnlessSaidOtherwise()
    {
        // the simple designer shows «فقط خواندنی» as a step's default and does not always send it
        var form = System.Text.Json.Nodes.JsonNode.Parse("""{"key":"leave_request"}""")!.AsObject();
        var manager = System.Text.Json.Nodes.JsonNode.Parse("""{"rule":"initiatorManager"}""")!.AsObject();
        var model = BpmnWriter.ApprovalChain(new ApprovalChainInput
        {
            Name = "درخواست مرخصی",
            StartForm = (System.Text.Json.Nodes.JsonObject)form.DeepClone(),
            Steps =
            [
                new ApprovalStep { Name = "تأیید مدیر مستقیم", Assignment = manager, Due = "P1D", Form = (System.Text.Json.Nodes.JsonObject)form.DeepClone() },
                new ApprovalStep { Name = "تکمیل کارگزینی", Assignment = (System.Text.Json.Nodes.JsonObject)manager.DeepClone(), Form = (System.Text.Json.Nodes.JsonObject)form.DeepClone(), DefaultFieldState = "editable" },
            ],
        });
        Assert.Equal("readonly", model.Nodes.Single(n => n.Id == "Activity_Step1").Config!["defaultFieldState"]!.GetValue<string>());
        Assert.Equal("editable", model.Nodes.Single(n => n.Id == "Activity_Step2").Config!["defaultFieldState"]!.GetValue<string>());
    }

    [Fact]
    public void FlowLabelsOfTheAutoLayoutSitOnTheirOwnFlow()
    {
        var model = BpmnWriter.ApprovalChain(new ApprovalChainInput
        {
            Name = "درخواست مرخصی",
            Steps = [new ApprovalStep { Name = "تأیید مدیر مستقیم", Assignment = System.Text.Json.Nodes.JsonNode.Parse("""{"rule":"initiatorManager"}""")!.AsObject() }],
        });
        var doc = System.Xml.Linq.XDocument.Parse(BpmnWriter.Write(model));
        (double X, double Y) Label(string flowName)
        {
            var id = doc.Descendants(BpmnParser.Bpmn + "sequenceFlow").Single(f => (string?)f.Attribute("name") == flowName).Attribute("id")!.Value;
            var b = doc.Descendants(BpmnParser.BpmnDi + "BPMNEdge").Single(e => (string?)e.Attribute("bpmnElement") == id)
                .Element(BpmnParser.BpmnDi + "BPMNLabel")!.Element(BpmnParser.Dc + "Bounds")!;
            return (double.Parse(b.Attribute("x")!.Value), double.Parse(b.Attribute("y")!.Value));
        }
        double Row(string nodeId)
        {
            var b = doc.Descendants(BpmnParser.BpmnDi + "BPMNShape").Single(s => (string?)s.Attribute("bpmnElement") == nodeId).Element(BpmnParser.Dc + "Bounds")!;
            return double.Parse(b.Attribute("y")!.Value) + double.Parse(b.Attribute("height")!.Value) / 2;
        }
        var approve = Label("تأیید");
        var reject = Label("رد");
        var gatewayRow = Row("Gateway_Outcome1");
        var rejectedRow = Row("EndEvent_Rejected");
        Assert.True(rejectedRow > gatewayRow);
        // the reject label sits on the part of its flow that goes down to «رد شد», not on the approve row
        Assert.InRange(reject.Y, gatewayRow + 1, rejectedRow - 1);
        Assert.True(Math.Abs(approve.Y - reject.Y) > 20 || Math.Abs(approve.X - reject.X) > 90, $"labels overlap: {approve} {reject}");
    }

    [Fact]
    public void NormalizeRepairsAiOutput()
    {
        var m = BpmnWriter.Normalize(new SimpleModel
        {
            Name = "x",
            Nodes = [new SimpleNode { Id = "بررسی", Type = "task", Name = "بررسی" }, new SimpleNode { Id = "a", Type = "weird", Name = "دوم" }],
            Flows = [new SimpleFlow { From = "بررسی", To = "a" }, new SimpleFlow { From = "a", To = "ghost" }],
        });
        Assert.Single(m.Nodes, n => n.Type == "start");
        Assert.Contains(m.Nodes, n => n.Type == "end");
        Assert.All(m.Nodes, n => Assert.Matches("^[A-Za-z_][A-Za-z0-9_-]*$", n.Id));
        Assert.DoesNotContain(m.Flows, f => f.To == "ghost");
    }

    private static SimpleModel Timed(string value, string on = "a") => new()
    {
        Name = "خرید",
        Nodes =
        [
            new SimpleNode { Id = "a", Type = "userTask", Name = "تأیید", Config = new System.Text.Json.Nodes.JsonObject { ["assignment"] = System.Text.Json.Nodes.JsonNode.Parse("""{"rule":"initiatorManager"}""") } },
            new SimpleNode { Id = "late", Type = "boundaryTimer", Name = "پایان مهلت", AttachedTo = on, Value = value, Config = new System.Text.Json.Nodes.JsonObject { ["businessTime"] = true } },
            new SimpleNode { Id = "done", Type = "end", Name = "پایان" },
            new SimpleNode { Id = "over", Type = "end", Name = "مهلت گذشت" },
        ],
        Flows = [new SimpleFlow { From = "a", To = "done" }, new SimpleFlow { From = "late", To = "over" }],
    };

    [Theory]
    [InlineData("P3D", "duration", "P3D")]
    [InlineData("date:${due}", "date", "${due}")]
    public async Task ATimerOnATaskIsWrittenOnItsEdgeAndReadBack(string value, string type, string read)
    {
        var xml = BpmnWriter.Write(Timed(value));
        var r = await Linter.Run(xml, Expr, null);
        Assert.True(r.CanPublish, string.Join(" | ", r.Issues.Select(i => i.Message)));
        // the timer is the task's deadline: none is missed
        Assert.DoesNotContain(r.Issues, i => i.Code == "no_due");
        var timer = Assert.Single(r.Model!.BoundariesOf("a"));
        Assert.Equal(("late", true, type, read, true), (timer.Id, timer.CancelActivity, timer.Event!.Timer!.Type, timer.Event.Timer.Value, timer.Event.Timer.BusinessTime));
        Assert.Equal("over", r.Model.Flows[Assert.Single(timer.Outgoing)].Target);
        Assert.Empty(timer.Incoming);

        var doc = System.Xml.Linq.XDocument.Parse(xml);
        (double X, double Y, double W, double H) Bounds(string id)
        {
            var b = doc.Descendants(BpmnParser.BpmnDi + "BPMNShape").Single(s => (string?)s.Attribute("bpmnElement") == id).Element(BpmnParser.Dc + "Bounds")!;
            double Of(string name) => double.Parse(b.Attribute(name)!.Value, System.Globalization.CultureInfo.InvariantCulture);
            return (Of("x"), Of("y"), Of("width"), Of("height"));
        }
        var (task, own, over, done) = (Bounds("a"), Bounds("late"), Bounds("over"), Bounds("done"));
        // its middle is on the task's lower edge, within the task's width
        Assert.Equal(task.Y + task.H, own.Y + own.H / 2);
        Assert.InRange(own.X + own.W / 2, task.X, task.X + task.W);
        // where it leads stands apart from where the task does
        Assert.True(over.X > task.X && Math.Abs(over.Y - done.Y) >= 36, $"{over} {done}");
    }

    [Theory]
    [InlineData("ghost")]
    [InlineData("done")]
    [InlineData(null)]
    public void ATimerOnNoActivityIsLeftOut(string? on)
    {
        var model = Timed("P3D", on!);
        model.Flows.Add(new SimpleFlow { From = "a", To = "late" });
        var m = BpmnWriter.Normalize(model);
        Assert.DoesNotContain(m.Nodes, n => n.Type == "boundaryTimer");
        Assert.DoesNotContain(m.Flows, f => f.From == "late" || f.To == "late");
        Assert.Contains(m.Flows, f => f.To == "a" && m.Nodes.Single(n => n.Id == f.From).Type == "start");
    }

    [Fact]
    public void NothingLeadsToATimerOnATask()
    {
        var model = Timed("P3D");
        model.Nodes.Reverse();
        model.Flows.Add(new SimpleFlow { From = "a", To = "late" });
        var m = BpmnWriter.Normalize(model);
        Assert.DoesNotContain(m.Flows, f => f.To == "late");
        Assert.Contains(m.Flows, f => f.To == "a" && m.Nodes.Single(n => n.Id == f.From).Type == "start");
    }

    /// <summary>
    /// A model without a start whose every activity has a way in — here only from the timer on it — gets a start that leads
    /// to the activity, never into the timer: a path into an event on an activity would pass the activity by.
    /// </summary>
    [Fact]
    public async Task AStartMadeForAModelWithoutOneNeverLeadsIntoATimerOnATask()
    {
        var model = new SimpleModel
        {
            Name = "خرید",
            Nodes =
            [
                new SimpleNode { Id = "B", Type = "boundaryTimer", Name = "مهلت", AttachedTo = "T", Value = "P1D" },
                new SimpleNode { Id = "T", Type = "userTask", Name = "تأیید", Config = new System.Text.Json.Nodes.JsonObject { ["assignment"] = System.Text.Json.Nodes.JsonNode.Parse("""{"rule":"initiatorManager"}""") } },
            ],
            Flows = [new SimpleFlow { From = "B", To = "T" }],
        };
        var m = BpmnWriter.Normalize(model);
        var (start, task) = (Assert.Single(m.Nodes, n => n.Type == "start"), Assert.Single(m.Nodes, n => n.Type == "userTask"));
        Assert.Equal(task.Id, Assert.Single(m.Flows, f => f.From == start.Id).To);
        Assert.DoesNotContain(m.Flows, f => m.Nodes.Single(n => n.Id == f.To).Type == "boundaryTimer");
        // and what is written publishes, the task reached from the start and closed by its timer
        var r = await Linter.Run(BpmnWriter.Write(model), Expr, null);
        Assert.True(r.CanPublish, string.Join(" | ", r.Issues.Select(i => i.Message)));
        Assert.Empty(Assert.Single(r.Model!.BoundariesOf(task.Id)).Incoming);
    }

    /// <summary>A path into an event on an activity is refused at publish: the event happens on its activity, and a path to
    /// it would go on past the activity as if the event had happened.</summary>
    [Fact]
    public async Task APathIntoAnEventOnAnActivityIsRefused()
    {
        async Task<Linter.LintResult> Lint(string decided) => await Linter.Run(B.Doc($$"""
            {{B.Start()}}{{B.User("a", new { assignment = B.ToUser(U), due = new { duration = "P2D" } })}}{{B.Xor("x", "f_x_b")}}
            {{B.User("b", new { assignment = B.ToUser(U), due = new { duration = "P1D" } })}}
            {{B.BoundaryTimer("late", "b", "P3D")}}
            {{B.End()}}{{B.End("over")}}
            {{B.Flows("start", "a", "x", "b", "end")}}{{B.Flow("x", decided, "amount > 10")}}{{B.Flows("late", "over")}}
            """), Expr, null);
        var fine = await Lint("over");
        Assert.True(fine.CanPublish, string.Join(" | ", fine.Issues.Select(i => i.Message)));
        var into = await Lint("late");
        Assert.False(into.CanPublish);
        Assert.Contains(into.Issues, i => i.Code == "boundary_incoming" && i.ElementId == "late");
    }
}
