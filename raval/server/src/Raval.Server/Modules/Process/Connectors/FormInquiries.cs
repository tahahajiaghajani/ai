using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;

namespace Raval.Modules.Bpm.Connectors;

/// <summary>
/// <see cref="IFormInquiries"/> for the forms module: an inquiry is an HTTP call of a service task through a named connection
/// (<see cref="ExternalConnectors"/>: the connection's base URL and credentials, the allowed hosts, redirects checked hop by
/// hop, the response size limit) with the inquiry's time limit. The answer passes when its status is 2xx and OkIf holds.
/// </summary>
public sealed class FormInquiries(ExternalConnectors connectors, Db db, AccessService access) : IFormInquiries
{
    private const string RefusedCode = "INQUIRY_REFUSED";

    public async Task<InquiryAnswer> Run(InquiryCall call, CancellationToken ct = default)
    {
        var seconds = Math.Clamp(call.TimeoutSeconds, 1, 30);
        var config = new JsonObject
        {
            ["type"] = "http",
            ["connection"] = call.Connection,
            ["method"] = call.Method,
            ["url"] = call.Path,
            // the inquiry's own deadline (below) ends the whole call — the connection, redirects and the answer — first
            ["timeoutSeconds"] = seconds + 1,
            ["resultVariable"] = "response",
            // a 2xx answer that does not satisfy OkIf is a refusal (the person's data did not pass); any other status a failure
            ["errorMapping"] = new JsonArray(new JsonObject
            {
                ["when"] = $"response.status >= 200 && response.status < 300 && !({call.OkIf})",
                ["errorCode"] = RefusedCode,
            }),
        };
        if (call.Method == "POST" && call.Body is { } body)
        {
            config["body"] = body;
            config["contentType"] = "application/json";
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        ConnectorOutcome outcome;
        try
        {
            outcome = await connectors.Execute(new ConnectorCall(config, call.Values, Guid.Empty, call.Key, call.Label, call.UserId, new HashSet<string>()), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new InquiryAnswer(InquiryOutcome.Failed, Code: "timeout");
        }
        if (outcome.Success)
            return new InquiryAnswer(InquiryOutcome.Passed, (outcome.Variables?["response"] as JsonObject)?["status"]?.GetValue<int>());
        if (!outcome.Technical && outcome.ErrorCode == RefusedCode) return new InquiryAnswer(InquiryOutcome.Refused);
        var status = outcome.ErrorCode is { } code && code.StartsWith("HTTP_", StringComparison.Ordinal) && int.TryParse(code[5..], out var s) ? s : (int?)null;
        return new InquiryAnswer(InquiryOutcome.Failed, status, outcome.ErrorCode ?? "failed");
    }

    public async Task<bool> Exists(string connection, CancellationToken ct = default) =>
        await db.Scalar<bool>("select exists(select 1 from bpm.connections where name = @connection and deleted_at is null)", new { connection }, ct);

    /// <summary>The right a process model needs on a connection (<see cref="ConnectionStore.DemandUse"/>): «طراحی فرایند».</summary>
    public async Task<InquiryRefusal?> Refusal(UserContext who, string connection, CancellationToken ct = default)
    {
        var row = await db.One<(Guid Id, Guid SecurableId, string Title)>(
            "select id, securable_id, title from bpm.connections where name = @connection and deleted_at is null", new { connection }, ct);
        if (row.Id == Guid.Empty) return new InquiryRefusal($"اتصال «{connection}» پیدا نشد؛ مدیر یکپارچه‌سازی باید آن را بسازد.", null);
        if (who.IsSystem || await access.Has(who, row.SecurableId, Perm.DesignProcess, ct)) return null;
        return new InquiryRefusal(
            $"استفاده از اتصال «{row.Title}» ({connection}) در استعلام فرم‌ها به شما سپرده نشده است؛ مدیر یکپارچه‌سازی باید دسترسی «طراحی فرایند» آن را به شما بدهد.",
            row.SecurableId);
    }
}
