using Raval.App;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Storage;
using Raval.Modules.Process.Api;
using Raval.Modules.Process.Calendar;
using Raval.Modules.Process.Connectors;
using Raval.Modules.Process.Engine;

namespace Raval.Modules.Process;

/// <summary>
/// Process engine & Kartable: BPMN 2.0 models (bpmn-js + the raval extension), the token engine, decision tables,
/// business calendar and SLA, connectors, the Persian kartable and the AI helpers of processes.
/// Endpoints: /api/processes, /api/instances, /api/tasks, /api/kartable, /api/decisions.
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
        services.AddSingleton<ExternalConnectors>();
        services.AddHttpClient(ExternalConnectors.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddScoped<ProcessEngine>();
        services.AddScoped<ProcessQueries>();
        services.AddScoped<ProcessDefinitions>();
        services.AddScoped<ProcessAi>();
        services.AddScoped<IBlobAccess, ProcessBlobAccess>();
        services.AddJobHandler<TimerJob>();
        services.AddJobHandler<AsyncContinuationJob>();
        services.AddJobHandler<ServiceTaskJob>();
        services.AddJobHandler<MessageJob>();
        services.AddJobHandler<SignalJob>();
        services.AddJobHandler<SlaJob>();
        services.AddJobHandler<TimerStartJob>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ProcessEndpoints.Map(api);
        InstanceEndpoints.Map(api);
        TaskEndpoints.Map(api);
        KartableEndpoints.Map(api);
        DecisionEndpoints.Map(api);
    }
}
