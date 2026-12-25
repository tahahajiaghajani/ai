using Microsoft.Extensions.DependencyInjection.Extensions;
using Raval.App;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Storage;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm;

/// <summary>
/// Process engine & Kartable: BPMN 2.0 models (bpmn-js + the raval extension), the token engine, decision tables,
/// business calendar and SLA, connectors, the Persian kartable and the AI helpers of processes.
/// Endpoints: /api/processes, /api/instances, /api/tasks, /api/kartable, /api/incidents, /api/decisions.
/// </summary>
public sealed class ProcessModule : IModule
{
    public int Order => 40;
    public string Name => "process";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<ProcessClock>();
        services.AddSingleton<ModelCache>();
        services.AddSingleton<BusinessCalendar>();
        services.AddSingleton<AssignmentResolver>();
        services.AddSingleton<ConnectionResolver>();
        services.AddSingleton<ConnectionClients>();
        services.AddSingleton<ExternalConnectors>();
        // forms make their external inquiries through the same connections
        services.AddSingleton<Raval.Core.Forms.IFormInquiries, FormInquiries>();
        services.AddScoped<ConnectionStore>();
        services.AddSingleton<CredentialMove>();
        // after the core's start-up tasks (hosted services start in order): the schema is migrated by then
        services.AddHostedService<CredentialMoveAtStart>();
        services.AddSingleton<AiTaskCalls>();
        // redirects are followed by the connector itself, hop by hop, against the allowed hosts (never by the handler); every
        // hop's connection goes only where OutboundGuard lets it
        services.TryAddSingleton(_ => new Raval.Core.Security.OutboundGuard(options));
        services.AddHttpClient(ExternalConnectors.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<Raval.Core.Security.OutboundGuard>().Handler());
        services.AddScoped<ProcessEngine>();
        services.AddScoped<ProcessQueries>();
        services.AddScoped<ProcessDefinitions>();
        services.AddScoped<ProcessAi>();
        services.AddScoped<IBlobAccess, ProcessBlobAccess>();
        services.AddScoped<IBlobAccess, CaseFileAccess>();
        services.AddSingleton<Raval.Core.Forms.ICaseSteps, CaseSteps>();
        // a person an open step of a case is about changes the permissions of neither the case nor its records
        services.AddSingleton<Raval.Core.Access.IAclChangeRule, CaseAclRule>();
        services.AddJobHandler<TimerJob>();
        services.AddJobHandler<AsyncContinuationJob>();
        services.AddJobHandler<ServiceTaskJob>();
        services.AddJobHandler<AiServiceTaskJob>();
        services.AddJobHandler<MessageJob>();
        services.AddJobHandler<SignalJob>();
        services.AddJobHandler<SlaJob>();
        services.AddJobHandler<TimerStartJob>();
        services.AddJobHandler<IncidentNoticeJob>();
        services.AddJobHandler<IncidentNoticeSweepJob>();
        services.AddRecurringJob(IncidentNoticeSweepJob.KindName, Lanes.System, IncidentNoticeJob.Every);
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ProcessEndpoints.Map(api);
        InstanceEndpoints.Map(api);
        TaskEndpoints.Map(api);
        KartableEndpoints.Map(api);
        KartableActions.Map(api);
        IncidentEndpoints.Map(api);
        DecisionEndpoints.Map(api);
        ConnectionEndpoints.Map(api);
    }
}
