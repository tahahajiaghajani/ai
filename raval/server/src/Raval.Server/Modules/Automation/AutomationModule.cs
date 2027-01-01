using Microsoft.Extensions.DependencyInjection.Extensions;
using Raval.App;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Modules.Automation.Services;

namespace Raval.Modules.Automation;

/// <summary>
/// Automation rules («اتوماسیون», docs/spec/WORK.md §C): when something happens to a record (created, updated, status
/// changed, commented), on a Tehran-time schedule or by a button, and a condition holds, do ordered actions — set
/// fields, notify, comment, start a process, create a record, call a webhook, change the owner — as the rule's
/// author (or the system), never on or about a record that identity cannot read. Outbox over the forms module's
/// history and comments (no edits there), run log with security trimming, dry runs, loop protection.
/// Endpoints: /api/automation. Schema: auto (Migrations/0700_automation.sql).
/// </summary>
public sealed class AutomationModule : IModule
{
    public const string HttpClientName = "raval-automation";

    public int Order => 80;
    public string Name => "automation";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<FormsBridge>();
        services.AddSingleton<Identities>();
        services.AddSingleton<WebhookSender>();
        services.AddSingleton<RuleConditions>();
        services.AddSingleton<RuleValidator>();
        services.AddSingleton<RuleStore>();
        // the actions after the transitions of forms' workflows, kept as rules when a form is published
        services.AddSingleton<WorkflowRules>();
        services.AddSingleton<Raval.Core.Forms.IWorkflowActions>(sp => sp.GetRequiredService<WorkflowRules>());
        services.AddSingleton<RunQueue>();
        services.AddSingleton<RunLog>();
        services.AddSingleton<Dispatcher>();
        if (options.Web.Enabled) services.AddSingleton<Raval.App.Web.IWebOutbox>(sp => sp.GetRequiredService<Dispatcher>());
        services.AddSingleton<Scheduler>();
        // scoped: notifications and the process engine are per request/job
        services.AddScoped<RuleRunner>();
        // webhooks: no redirects (a redirect could leave the allow-list), 10-second budget enforced per call
        services.TryAddSingleton(_ => new Raval.Core.Security.OutboundGuard(options));
        services.AddHttpClient(HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(AutomationSettings.WebhookTimeoutSeconds + 5))
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<Raval.Core.Security.OutboundGuard>().Handler());
        services.AddJobHandler<DispatchJob>();
        services.AddJobHandler<RunJob>();
        services.AddJobHandler<ScheduleJob>();
        services.AddJobHandler<CleanupJob>();
        // the dispatcher keeps itself going (Continue); the recurring registration starts it and revives it
        services.AddRecurringJob(DispatchJob.KindName, Lanes.Engine, TimeSpan.FromMinutes(1), priority: 5);
        services.AddRecurringJob(ScheduleJob.KindName, Lanes.Engine, TimeSpan.FromMinutes(1), priority: 5);
        services.AddDailyJob(CleanupJob.KindName, Lanes.System, _ => Task.FromResult<string?>("03:40"));
    }

    public void MapEndpoints(IEndpointRouteBuilder api) => AutomationEndpoints.Map(api);
}
