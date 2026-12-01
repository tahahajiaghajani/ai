using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>
/// Row security of the report datasets against the owning modules: a case, record or document is counted in a
/// report exactly when the process, forms or documents module would show it to the same person.
/// </summary>
public class ReportScopeTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private Db Db => fx.App.Database.Db;
    private static decimal N(JsonNode? n) => ReportEngine.Num(n) ?? 0;

    /// <summary>Fresh decisions: access caches and the short result cache emptied after direct SQL changes.</summary>
    private void Fresh()
    {
        var access = fx.App.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        fx.App.Services.GetRequiredService<ReportCache>().Clear();
        fx.App.Services.GetRequiredService<Catalog>().Invalidate();
    }

    private async Task<decimal> Count(Guid user, string dataset, string? filter = null)
    {
        Fresh();
        var spec = new QuerySpec { Dataset = dataset, Measures = [new MeasureSpec { Agg = "count" }], Filters = filter is null ? null : JsonNode.Parse(filter) };
        try { return N((await fx.Run(user, spec)).Rows[0]["m0"]); }
        catch (Raval.Core.Http.ApiException e) when (e.Status == 404) { return 0; }
    }

    private static string OfProcess(Guid process) => $$"""{"field":"process","op":"eq","value":"{{process}}"}""";

    /// <summary>A process of the seed workspace that inherits the workspace's permissions (no ACL of its own).</summary>
    private async Task<(Guid Process, Guid Securable, Guid Version)> InheritingProcess(string key)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var securables = fx.App.Services.GetRequiredService<Securables>();
        Guid sec = default;
        await Db.Tx(async (c, tx) =>
        {
            sec = await securables.Create(tx, "process", S.WorkspaceSec, key, S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, status, current_version) values (@id, @ws, @sec, @key, @key, 'published', 1)
                """, new { id, ws = S.Workspace, sec, key }));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.process_versions (id, process_id, version, bpmn_xml, model) values (@version, @id, 1, '<definitions/>', @model)",
                new { version, id, model = new Jsonb(ReportSeed.Model) }));
        });
        return (id, sec, version);
    }

    private async Task<Guid> Case(Guid process, Guid version, Guid initiator, string number)
    {
        var id = Guid.CreateVersion7();
        await Db.Exec("""
            insert into bpm.instances (id, process_id, version_id, number, title, status, initiator_id, started_at) values (@id, @process, @version, @number, @number, 'active', @initiator, now() - interval '2 days');
            insert into bpm.participants (instance_id, user_id, role) values (@id, @initiator, 'initiator');
            """, new { id, process, version, number, initiator });
        return id;
    }

    private Task Step(Guid instance, Guid process, string status, Guid? assignee, Guid[]? users = null, Guid[]? units = null) =>
        Db.Exec("""
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, candidate_users, candidate_units, status, created_at, completed_at, completed_by, outcome)
            values (gen_random_uuid(), @instance, @process, 'review', 'بررسی کارشناس', @assignee, @users, @units, @status, now() - interval '1 day',
                    case when @status = 'completed' then now() end, case when @status = 'completed' then @assignee end, case when @status = 'completed' then 'reject' end);
            insert into bpm.participants (instance_id, user_id, role)
            select @instance, @assignee, r from unnest(case when @status = 'completed' then array['assignee', 'performer'] else array['assignee'] end) r
            where @assignee::uuid is not null on conflict do nothing;
            """, new { instance, process, status, assignee, users = users ?? [], units = units ?? [] });

    /// <summary>Cases of a process the process module lists for the person (GET /api/instances).</summary>
    private async Task<long> Listed(string username, Guid process)
    {
        var c = await fx.App.Login(username);
        return (await c.GetJson($"/api/instances?processId={process}&pageSize=100"))["total"]!.GetValue<long>();
    }

    [DbFact]
    public async Task CasesWithTheirOwnSecurableNeedTheMonitorRightLikeTheProcessModule()
    {
        var (p, _, v) = await InheritingProcess("rpt-acl");
        var shared = await Case(p, v, S.Submitter, "ACL-1");
        await Case(p, v, S.Submitter, "ACL-2");

        // the Tehran reader reads the workspace (view items, no monitoring): no case of the process is theirs
        Assert.Equal(0, await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(2, await Count(S.Analyst, "instances", OfProcess(p))); // «طراحی» monitors

        // «دسترسی‌های این پرونده» gives the case an inheriting securable: nothing changes for anyone
        var admin = await fx.App.Login("rpt_admin");
        var sid = (await admin.PostJson($"/api/instances/{shared}/securable", new { }))["securableId"]!.GetValue<Guid>();
        Assert.Equal(0, await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(0, await Count(S.TehranReader, "activity", OfProcess(p)));
        Assert.Equal(0, await Listed("rpt_tehran", p));
        var reader = await fx.App.Login("rpt_tehran");
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/instances/{shared}")).StatusCode);
        Assert.Equal(2, await Count(S.Analyst, "instances", OfProcess(p)));

        // unique permissions copied from the workspace: readers still do not monitor it, designers do
        await admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = true });
        Assert.Equal(0, await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(0, await Listed("rpt_tehran", p));
        Assert.Equal(2, await Count(S.Analyst, "instances", OfProcess(p)));

        // monitoring granted on the case itself
        await admin.PostJson($"/api/securables/{sid}/permissions",
            new { principalType = "user", principalId = S.Outsider, permissionLevelId = BuiltinLevels.Monitor.Id, effect = "allow", breakInheritance = true });
        Assert.Equal(1, await Count(S.Outsider, "instances", OfProcess(p)));
        Assert.Equal(1, await Listed("rpt_outsider", p));
        // reading the case (view items) is not monitoring it
        await admin.PostJson($"/api/securables/{sid}/permissions",
            new { principalType = "user", principalId = S.Nobody, permissionLevelId = BuiltinLevels.ViewOnly.Id, effect = "allow", breakInheritance = true });
        Assert.Equal(0, await Count(S.Nobody, "instances", OfProcess(p)));
        Assert.Equal(0, await Listed("rpt_nobody", p));
    }

    [DbFact]
    public async Task ParticipationIsTheProcessModulesRule()
    {
        var (p, _, v) = await InheritingProcess("rpt-part");
        // a step of the Tehran branch's queue, claimed and finished by one clerk: the rest of the unit is not part of the case
        var claimed = await Case(p, v, S.Submitter, "PART-1");
        await Step(claimed, p, "completed", S.Clerk1, units: [S.UnitTehran]);
        await Step(claimed, p, "open", S.Manager);
        // an open step still in the queue: every candidate sees the case
        var queued = await Case(p, v, S.Submitter, "PART-2");
        await Step(queued, p, "open", null, users: [S.TehranReader, S.Clerk2]);
        // Clerk2's past and present work in this process
        var past = await Case(p, v, S.Submitter, "PART-3");
        await Step(past, p, "completed", S.Clerk2);
        var present = await Case(p, v, S.Submitter, "PART-4");
        await Step(present, p, "open", S.Clerk2);

        Assert.Equal(1, await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(await Listed("rpt_tehran", p), await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(1, await Count(S.Clerk1, "instances", OfProcess(p)));
        Assert.Equal(3, await Count(S.Clerk2, "instances", OfProcess(p)));
        Assert.Equal(1, await Count(S.Manager, "instances", OfProcess(p)));
        Assert.Equal(4, await Count(S.Submitter, "instances", OfProcess(p)));

        // Clerk2 is away and delegated only the seed's loan process to the outsider: in this process the outsider
        // sees nothing; in the loan process only the cases with open work of Clerk2
        await Db.Exec("""
            insert into iam.delegations (id, from_user, to_user, scope, valid_from, valid_to)
            values (gen_random_uuid(), @from, @to, '{"processes":["loan-approval"]}'::jsonb, now() - interval '1 day', now() + interval '5 days')
            """, new { from = S.Clerk2, to = S.Outsider });
        Assert.Equal(0, await Count(S.Outsider, "instances", OfProcess(p)));
        Assert.Equal(0, await Listed("rpt_outsider", p));
        var loanCases = await Count(S.Outsider, "instances", OfProcess(S.Process));
        Assert.Equal(S.Instances.Count(i => i.Variant == "open"), loanCases);
        Assert.Equal(await Listed("rpt_outsider", S.Process), loanCases);
        Assert.Equal(await Listed("rpt_clerk1", S.Process), await Count(S.Clerk1, "instances", OfProcess(S.Process)));
        Assert.Equal(await Listed("rpt_clerk2", S.Process), await Count(S.Clerk2, "instances", OfProcess(S.Process)));
    }
}
