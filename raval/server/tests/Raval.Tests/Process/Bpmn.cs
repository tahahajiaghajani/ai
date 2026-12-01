using System.Security;
using System.Text.Json;
using Raval.Core.Http;

namespace Raval.Tests.Process;

/// <summary>Small helpers that write BPMN 2.0 XML for tests (no diagram data — the engine does not need it).</summary>
public static class B
{
    public static string Doc(string body, object? config = null, string defs = "", string id = "Proc") => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
            xmlns:raval="http://raval.ir/bpmn" xmlns:camunda="http://camunda.org/schema/1.0/bpmn" id="Defs" targetNamespace="http://raval.ir/test">
          {defs}
          <bpmn:process id="{id}" isExecutable="true">{Ext(config)}
            {body}
          </bpmn:process>
        </bpmn:definitions>
        """;

    public static string Ext(object? config) =>
        config is null ? "" : $"<bpmn:extensionElements><raval:config>{SecurityElement.Escape(JsonSerializer.Serialize(config, Raval.Modules.Process.Model.ProcessModel.JsonOptions))}</raval:config></bpmn:extensionElements>";

    public static string Start(string id = "start", object? config = null, string inner = "") => $"""<bpmn:startEvent id="{id}">{Ext(config)}{inner}</bpmn:startEvent>""";
    public static string End(string id = "end", string? name = null, string inner = "") => $"""<bpmn:endEvent id="{id}"{Name(name)}>{inner}</bpmn:endEvent>""";
    public static string ErrorEnd(string id, string errorRef) => End(id, null, $"""<bpmn:errorEventDefinition errorRef="{errorRef}"/>""");
    public static string TerminateEnd(string id) => End(id, null, "<bpmn:terminateEventDefinition/>");

    public static string User(string id, object config, string? name = null, string inner = "") =>
        $"""<bpmn:userTask id="{id}"{Name(name ?? id)}>{Ext(config)}{inner}</bpmn:userTask>""";

    public static string Service(string id, object config, string? name = null) => $"""<bpmn:serviceTask id="{id}"{Name(name ?? id)}>{Ext(config)}</bpmn:serviceTask>""";
    public static string Script(string id, string script) => $"""<bpmn:scriptTask id="{id}" scriptFormat="javascript"><bpmn:script>{SecurityElement.Escape(script)}</bpmn:script></bpmn:scriptTask>""";
    public static string Rule(string id, object config) => $"""<bpmn:businessRuleTask id="{id}">{Ext(config)}</bpmn:businessRuleTask>""";
    public static string Receive(string id, string messageRef, object? config = null) => $"""<bpmn:receiveTask id="{id}" messageRef="{messageRef}">{Ext(config)}</bpmn:receiveTask>""";
    public static string Call(string id, string processKey, object? config = null) => $"""<bpmn:callActivity id="{id}" calledElement="{processKey}">{Ext(config)}</bpmn:callActivity>""";
    public static string Task(string id) => $"""<bpmn:task id="{id}"/>""";

    public static string Xor(string id, string? defaultFlow = null) => $"""<bpmn:exclusiveGateway id="{id}"{(defaultFlow is null ? "" : $" default=\"{defaultFlow}\"")}/>""";
    public static string And(string id) => $"""<bpmn:parallelGateway id="{id}"/>""";
    public static string Or(string id, string? defaultFlow = null) => $"""<bpmn:inclusiveGateway id="{id}"{(defaultFlow is null ? "" : $" default=\"{defaultFlow}\"")}/>""";
    public static string EventGw(string id) => $"""<bpmn:eventBasedGateway id="{id}"/>""";

    public static string Timer(string id, string duration, object? config = null) =>
        $"""<bpmn:intermediateCatchEvent id="{id}">{Ext(config)}<bpmn:timerEventDefinition><bpmn:timeDuration>{duration}</bpmn:timeDuration></bpmn:timerEventDefinition></bpmn:intermediateCatchEvent>""";
    public static string MessageCatch(string id, string messageRef) =>
        $"""<bpmn:intermediateCatchEvent id="{id}"><bpmn:messageEventDefinition messageRef="{messageRef}"/></bpmn:intermediateCatchEvent>""";
    public static string SignalCatch(string id, string signalRef) =>
        $"""<bpmn:intermediateCatchEvent id="{id}"><bpmn:signalEventDefinition signalRef="{signalRef}"/></bpmn:intermediateCatchEvent>""";
    public static string MessageThrow(string id, string messageRef, object? config = null) =>
        $"""<bpmn:intermediateThrowEvent id="{id}">{Ext(config)}<bpmn:messageEventDefinition messageRef="{messageRef}"/></bpmn:intermediateThrowEvent>""";

    public static string BoundaryTimer(string id, string attachedTo, string duration, bool interrupting = true) =>
        $"""<bpmn:boundaryEvent id="{id}" attachedToRef="{attachedTo}" cancelActivity="{(interrupting ? "true" : "false")}"><bpmn:timerEventDefinition><bpmn:timeDuration>{duration}</bpmn:timeDuration></bpmn:timerEventDefinition></bpmn:boundaryEvent>""";
    public static string BoundaryCycle(string id, string attachedTo, string cycle) =>
        $"""<bpmn:boundaryEvent id="{id}" attachedToRef="{attachedTo}" cancelActivity="false"><bpmn:timerEventDefinition><bpmn:timeCycle>{cycle}</bpmn:timeCycle></bpmn:timerEventDefinition></bpmn:boundaryEvent>""";
    public static string BoundaryError(string id, string attachedTo, string? errorRef = null) =>
        $"""<bpmn:boundaryEvent id="{id}" attachedToRef="{attachedTo}"><bpmn:errorEventDefinition{(errorRef is null ? "" : $" errorRef=\"{errorRef}\"")}/></bpmn:boundaryEvent>""";
    public static string BoundaryMessage(string id, string attachedTo, string messageRef, bool interrupting = true) =>
        $"""<bpmn:boundaryEvent id="{id}" attachedToRef="{attachedTo}" cancelActivity="{(interrupting ? "true" : "false")}"><bpmn:messageEventDefinition messageRef="{messageRef}"/></bpmn:boundaryEvent>""";

    public static string Sub(string id, string body, string inner = "") => $"""<bpmn:subProcess id="{id}">{inner}{body}</bpmn:subProcess>""";

    public static string Mi(bool sequential, string? cardinality = null, string? completion = null) =>
        $"""<bpmn:multiInstanceLoopCharacteristics isSequential="{(sequential ? "true" : "false")}">{(cardinality is null ? "" : $"<bpmn:loopCardinality>{cardinality}</bpmn:loopCardinality>")}{(completion is null ? "" : $"<bpmn:completionCondition>{SecurityElement.Escape(completion)}</bpmn:completionCondition>")}</bpmn:multiInstanceLoopCharacteristics>""";

    public static string Flow(string from, string to, string? condition = null, string? id = null, string? name = null) =>
        $"""<bpmn:sequenceFlow id="{id ?? $"f_{from}_{to}"}" sourceRef="{from}" targetRef="{to}"{Name(name)}>{(condition is null ? "" : $"<bpmn:conditionExpression xsi:type=\"bpmn:tFormalExpression\">{SecurityElement.Escape(condition)}</bpmn:conditionExpression>")}</bpmn:sequenceFlow>""";

    public static string Flows(params string[] chain)
    {
        var parts = new List<string>();
        for (var i = 0; i + 1 < chain.Length; i++) parts.Add(Flow(chain[i], chain[i + 1]));
        return string.Join("\n", parts);
    }

    public static string Message(string id, string name) => $"""<bpmn:message id="{id}" name="{name}"/>""";
    public static string Signal(string id, string name) => $"""<bpmn:signal id="{id}" name="{name}"/>""";
    public static string Error(string id, string code) => $"""<bpmn:error id="{id}" name="{code}" errorCode="{code}"/>""";

    private static string Name(string? name) => name is null ? "" : $" name=\"{SecurityElement.Escape(name)}\"";

    // ---- assignment shorthands
    public static object ToUser(Guid u) => new { rule = "user", principals = new[] { new { type = "user", id = u } } };
    public static object ToUsers(params Guid[] us) => new { rule = "candidates", principals = us.Select(u => new { type = "user", id = u }).ToArray() };
    public static object ToGroup(Guid g) => new { rule = "candidates", principals = new[] { new { type = "group", id = g } } };
    public static object UserTask(Guid u, object? extra = null) => Merge(new { assignment = ToUser(u) }, extra);

    public static object Merge(object a, object? b)
    {
        var x = JsonSerializer.SerializeToNode(a, Raval.Modules.Process.Model.ProcessModel.JsonOptions)!.AsObject();
        if (b is not null) foreach (var (k, v) in JsonSerializer.SerializeToNode(b, Raval.Modules.Process.Model.ProcessModel.JsonOptions)!.AsObject()) x[k] = v?.DeepClone();
        return x;
    }
}
