using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Modules.Identity.Directory;

namespace Raval.Modules.Identity;

/// <summary>
/// Identity and access administration: users, groups, org chart and business roles, delegations, access requests
/// and reviews, separation of duties, API tokens, sessions, access reports and the directory (LDAP/AD) connection.
/// The access engine itself lives in core (AccessService); this module manages the data it decides on.
/// </summary>
public sealed class IdentityModule : IModule
{
    public int Order => 10;
    public string Name => "identity";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<PrincipalDirectory>();
        services.AddSingleton<ISecurityAlerts, SecurityAlerts>();
        services.AddSingleton<SodService>();
        services.AddSingleton<Core.Access.IAclChangeGuard>(sp => sp.GetRequiredService<SodService>());
        services.AddSingleton<Core.Access.ISharingPolicy, SharingPolicy>();
        services.AddScoped<UserService>();
        services.AddScoped<UserImportService>();
        services.AddScoped<GroupService>();
        services.AddScoped<OrgService>();
        services.AddScoped<SkillService>();
        services.AddScoped<DelegationService>();
        services.AddScoped<AccessRequestService>();
        services.AddScoped<AccessReviewService>();
        services.AddScoped<AccessReportService>();
        services.AddScoped<EntitlementExport>();
        services.AddScoped<ApiTokenService>();
        services.AddSingleton<ApiTokenScopeCache>();
        services.AddScoped<Core.Realtime.ILiveCredentialCheck, LiveCredentialCheck>();
        services.AddTransient<IStartupFilter, ApiTokenScopeStartupFilter>();

        services.TryAddSingleton(sp => new Raval.Core.Security.OutboundGuard(sp.GetRequiredService<RavalOptions>()));
        services.AddSingleton<ILdapGateway, LdapGateway>();
        services.AddSingleton<LdapConnector>();
        services.AddSingleton<DirectoryService>();
        services.AddSingleton<IDirectoryAuthenticator>(sp => sp.GetRequiredService<DirectoryService>());
        services.AddScoped<Core.Security.ISettingsSaveGuard, DirectorySettingsGuard>();
        services.AddJobHandler<DirectorySyncJob>();
        services.AddRecurringJob(DirectorySyncJob.KindName, Lanes.System, TimeSpan.FromMinutes(15));

        // separation of duties: what the directory's sync reported and what was made where nobody checks (a level's rights
        // edited, a date passing): as often as the sync
        services.AddJobHandler<SodWatchJob>();
        services.AddRecurringJob(SodWatchJob.KindName, Lanes.System, TimeSpan.FromMinutes(15));

        services.AddJobHandler<IdentityHousekeepingJob>();
        services.AddDailyJob(IdentityHousekeepingJob.KindName, Lanes.System, _ => Task.FromResult<string?>("04:10"));
        services.AddJobHandler<ApiTokenExpiryJob>();
        services.AddDailyJob(ApiTokenExpiryJob.KindName, Lanes.System, _ => Task.FromResult<string?>("06:45"));
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        UserService.Map(api);
        UserImportService.Map(api);
        GroupService.Map(api);
        OrgService.Map(api);
        SkillService.Map(api);
        DelegationService.Map(api);
        AccessRequestService.Map(api);
        AccessReviewService.Map(api);
        AccessReportService.Map(api);
        EntitlementExport.Map(api);
        ApiTokenService.Map(api);
        SessionAdmin.Map(api);
        SodService.Map(api);
        SharingPolicy.Map(api);
        DirectoryService.Map(api);
    }
}

/// <summary>Daily: access-review reminders and auto-apply, expiry of access requests nobody decided, clean-up of long-expired memberships and role holdings.</summary>
public sealed class IdentityHousekeepingJob(AccessReviewService reviews, AccessRequestService requests, Db db, AuditService audit) : IJobHandler
{
    public const string KindName = "identity.housekeeping";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var r = await reviews.Housekeeping(ct);
        var expiredRequests = await requests.Expire(ct);
        var memberships = await db.Exec("delete from iam.group_members where expires_at < now() - interval '30 days'", ct: ct);
        var holdings = await db.Exec("delete from iam.user_roles where valid_to < now() - interval '90 days'", ct: ct);
        if (memberships + holdings > 0)
            await audit.Log(UserContext.System(), "identity.expired_cleaned", null, null, new { memberships, holdings }, ct: ct);
        return JobOutcome.Done(new JsonObject
        {
            ["reviews"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(r, Core.Http.Json.Options)),
            ["expiredMemberships"] = memberships,
            ["expiredHoldings"] = holdings,
            ["expiredRequests"] = expiredRequests,
        });
    }
}
