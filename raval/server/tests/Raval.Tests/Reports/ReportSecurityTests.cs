using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using DocsApi = Raval.Tests.Documents.DocsApi;
using TestFiles = Raval.Tests.Documents.TestFiles;

namespace Raval.Tests.Reports;

/// <summary>
/// Security of the report datasets against the owning modules: a case, record or document is counted in a report
/// exactly when the process, forms or documents module would show it to the same person; fields hidden from a
/// person do not exist for them; masked (sensitive) fields reveal no value, not even through buckets or counts.
/// </summary>
public class ReportSecurityTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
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
        var c = await fx.Client(username);
        return (await c.GetJson($"/api/instances?processId={process}&pageSize=100"))["total"]!.GetValue<long>();
    }

    private static readonly JsonObject BranchSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"subject","label":"موضوع"},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"tehran","label":"تهران"},{"value":"isfahan","label":"اصفهان"}]},
          {"type":"currency","key":"amount","label":"مبلغ"}
        ]}
        """)!.AsObject();

    /// <summary>A published form of the seed workspace with its own ACL (user, level, row filter).</summary>
    private async Task<(Guid Form, Guid Securable)> NewForm(string key, JsonObject schema, JsonObject? settings, params (Guid User, Guid Level, string? RowFilter)[] grants)
    {
        var id = Guid.CreateVersion7();
        var securables = fx.App.Services.GetRequiredService<Securables>();
        Guid sec = default;
        await Db.Tx(async (c, tx) =>
        {
            sec = await securables.Create(tx, "form", S.WorkspaceSec, key, S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = id where id = @sec", new { sec }));
            foreach (var (user, level, rowFilter) in grants)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter)
                    values (gen_random_uuid(), @sec, 'user', @user, @level, @rf)
                    """, new { sec, user, level, rf = new Jsonb(rowFilter is null ? null : JsonNode.Parse(rowFilter)) }));
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.forms (id, workspace_id, securable_id, key, title, kind, status, current_version, draft_schema, settings)
                values (@id, @ws, @sec, @key, @key, 'form', 'published', 1, @schema, @settings)
                """, new { id, ws = S.Workspace, sec, key, schema = new Jsonb(schema), settings = new Jsonb(settings ?? new JsonObject()) }));
            await c.ExecuteAsync(tx.Cmd("insert into forms.form_versions (form_id, version, schema) values (@id, 1, @schema)", new { id, schema = new Jsonb(schema) }));
        });
        return (id, sec);
    }

    private async Task<Guid> Record(Guid form, Guid owner, Guid unit, JsonObject data, string number, int version = 1)
    {
        var id = Guid.CreateVersion7();
        await Db.Exec("""
            insert into forms.records (id, form_id, form_version, number, data, status, owner_id, org_unit_id, created_by, created_at, updated_at)
            values (@id, @form, @version, @number, @data, 'submitted', @owner, @unit, @owner, now() - interval '3 days', now() - interval '3 days')
            """, new { id, form, version, number, data = new Jsonb(data), owner, unit });
        return id;
    }

    /// <summary>Publishes the next version of a form (records keep the version they were saved under).</summary>
    private Task Publish(Guid form, JsonObject schema) =>
        Db.Exec("""
            insert into forms.form_versions (form_id, version, schema) select id, current_version + 1, @schema from forms.forms where id = @form;
            update forms.forms set current_version = current_version + 1, draft_schema = @schema where id = @form;
            """, new { form, schema = new Jsonb(schema) });

    /// <summary>Gives a record permissions of its own (inheritance broken, nothing copied) with these grants.</summary>
    private async Task OwnPermissions(Guid form, Guid record, params (Guid User, Guid Level)[] grants)
    {
        var sec = Guid.CreateVersion7();
        await Db.Exec("""
            insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, title)
            select @sec, 'record', f.securable_id, @sec, false, f.workspace_id, 'r' from forms.forms f where f.id = @form;
            update forms.records set securable_id = @sec where id = @record;
            """, new { sec, form, record });
        foreach (var (user, level) in grants)
            await Db.Exec("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
                values (gen_random_uuid(), @sec, 'user', @user, @level)
                """, new { sec, user, level });
        Fresh();
    }

    /// <summary>The records the forms module lists for the person with a filter (POST /api/forms/{id}/records/query): number → data.</summary>
    private async Task<Dictionary<string, JsonNode>> ListedRecords(string username, Guid form, string? filter = null)
    {
        var c = await fx.Client(username);
        var list = await c.PostJson($"/api/forms/{form}/records/query", new { filter = filter is null ? null : JsonNode.Parse(filter), status = "submitted", pageSize = 100 });
        return list["items"]!.AsArray().ToDictionary(i => i!["number"]!.ToString(), i => i!["data"]!);
    }

    /// <summary>Submitted records the forms module lists for the person (GET /api/forms/{id}/records).</summary>
    private async Task<long> Records(string username, Guid form)
    {
        var c = await fx.Client(username);
        return (await c.GetJson($"/api/forms/{form}/records?status=submitted&pageSize=100"))["total"]!.GetValue<long>();
    }

    private static JsonObject Data(string branch, decimal amount) => new() { ["subject"] = "درخواست", ["branch"] = branch, ["amount"] = amount };

    [DbFact]
    public async Task RecordsWithAnOpenedPermissionsPanelKeepTheFormsOwnItemsRule()
    {
        var contribute = BuiltinLevels.ContributeLevel.Id;
        var (form, _) = await NewForm("rpt-own", BranchSchema, JsonNode.Parse("""{"itemLevel":{"read":"own"}}""")!.AsObject(),
            (S.Clerk1, contribute, null), (S.Clerk2, contribute, null), (S.Manager, BuiltinLevels.Design.Id, null));
        var mine = await Record(form, S.Clerk1, S.UnitTehran, Data("tehran", 1_000), "OWN-1");
        await Record(form, S.Clerk1, S.UnitTehran, Data("tehran", 2_000), "OWN-2");
        await Record(form, S.Clerk2, S.UnitIsfahan, Data("isfahan", 3_000), "OWN-3");
        var dataset = FormDatasets.KeyOf("rpt-own");
        Assert.Equal(1, await Count(S.Clerk2, dataset));
        Assert.Equal(3, await Count(S.Manager, dataset));

        // a supervisor opens the permissions panel of Clerk1's record: it still inherits, the own-items rule still applies
        var manager = await fx.Client("rpt_manager");
        var sid = (await manager.PostJson($"/api/forms/{form}/records/{mine}/securable", new { }))["securableId"]!.GetValue<Guid>();
        Assert.Equal(1, await Count(S.Clerk2, dataset));
        Assert.Equal(await Records("rpt_clerk2", form), await Count(S.Clerk2, dataset));
        Assert.Equal(2, await Count(S.Clerk1, dataset));
        Assert.Equal(3, await Count(S.Manager, dataset));

        // unique permissions copied from the form: the copied grants apply to the record itself
        var admin = await fx.Client("rpt_admin");
        await admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = true });
        Assert.Equal(await Records("rpt_clerk2", form), await Count(S.Clerk2, dataset));
        Assert.Equal(await Records("rpt_clerk1", form), await Count(S.Clerk1, dataset));
        Assert.Equal(await Records("rpt_manager", form), await Count(S.Manager, dataset));
    }

    [DbFact]
    public async Task RowFiltersOnSystemColumnsAndRecordAclsAreTheFormsModulesRule()
    {
        var read = BuiltinLevels.ReadLevel.Id;
        var (form, _) = await NewForm("rpt-branch", BranchSchema, null,
            (S.TehranReader, read, """{"field":"$orgUnit","op":"inMyUnitTree"}"""),
            (S.Outsider, read, """{"field":"branch","op":"eq","value":"isfahan"}"""),
            // Isfahan's reader may also submit: their own records count wherever they are
            (S.Clerk2, read, """{"field":"$orgUnit","op":"inMyUnit"}"""), (S.Clerk2, BuiltinLevels.Submit.Id, null));
        var t1 = await Record(form, S.Clerk1, S.UnitTehran, Data("tehran", 1_000), "BR-1");
        await Record(form, S.Clerk2, S.UnitTehran, Data("tehran", 2_000), "BR-2");
        var i1 = await Record(form, S.Submitter, S.UnitIsfahan, Data("isfahan", 3_000), "BR-3");
        var i2 = await Record(form, S.Submitter, S.UnitIsfahan, Data("isfahan", 4_000), "BR-4");
        var dataset = FormDatasets.KeyOf("rpt-branch");

        Assert.Equal(2, await Count(S.TehranReader, dataset));
        Assert.Equal(await Records("rpt_tehran", form), await Count(S.TehranReader, dataset));
        Assert.Equal(2, await Count(S.Outsider, dataset));
        Assert.Equal(3, await Count(S.Clerk2, dataset));
        Assert.Equal(await Records("rpt_clerk2", form), await Count(S.Clerk2, dataset));

        // permissions opened on an Isfahan record: the Tehran reader's row filter still decides
        var admin = await fx.Client("rpt_admin");
        await admin.PostJson($"/api/forms/{form}/records/{i1}/securable", new { });
        Assert.Equal(2, await Count(S.TehranReader, dataset));
        Assert.Equal(await Records("rpt_tehran", form), await Count(S.TehranReader, dataset));

        // unique permissions with the form's grants copied: the copied row filters apply to the record
        foreach (var rid in new[] { t1, i2 })
        {
            var sid = (await admin.PostJson($"/api/forms/{form}/records/{rid}/securable", new { }))["securableId"]!.GetValue<Guid>();
            await admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = true });
        }
        Assert.Equal(2, await Count(S.TehranReader, dataset));
        Assert.Equal(await Records("rpt_tehran", form), await Count(S.TehranReader, dataset));
        Assert.Equal(await Records("rpt_outsider", form), await Count(S.Outsider, dataset));
        Assert.Equal(await Records("rpt_clerk2", form), await Count(S.Clerk2, dataset));
    }

    [DbFact]
    public async Task FieldsHiddenForThePersonDoNotExistInTheirReports()
    {
        var schema = JsonNode.Parse($$$"""
            {"components":[
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"tehran","label":"تهران"},{"value":"isfahan","label":"اصفهان"}]},
              {"type":"currency","key":"salary","label":"حقوق","access":{"hiddenFor":[{"type":"user","id":"{{{S.Clerk1}}}"}]}},
              {"type":"date","key":"hireDate","label":"تاریخ استخدام","access":{"hiddenFor":[{"type":"org_unit","id":"{{{S.UnitTehran}}}"}]}}
            ]}
            """)!.AsObject();
        var read = BuiltinLevels.ReadLevel.Id;
        var (form, _) = await NewForm("rpt-hiring", schema, null, (S.Clerk1, read, null), (S.Clerk2, read, null), (S.Manager, BuiltinLevels.Design.Id, null));
        var record = await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["branch"] = "tehran", ["salary"] = 150_000_000, ["hireDate"] = "2024-03-01" }, "H-1");
        await Record(form, S.Manager, S.UnitIsfahan, new JsonObject { ["branch"] = "isfahan", ["salary"] = 90_000_000, ["hireDate"] = "2023-05-20" }, "H-2");
        var dataset = FormDatasets.KeyOf("rpt-hiring");
        Fresh();

        // the forms module removes the field from what Clerk1 reads
        var clerk1 = await fx.Client("rpt_clerk1");
        var view = await clerk1.GetJson($"/api/forms/{form}/records/{record}");
        Assert.Equal("tehran", view["record"]!["data"]!["branch"]!.ToString());
        Assert.Null(view["record"]!["data"]!["salary"]);

        // in reports it is no dimension, measure, filter or time field for them, and not in their catalogue
        var catalog = await clerk1.GetJson("/api/reports/catalog");
        var fields = catalog["datasets"]!.AsArray().Single(d => d!["key"]!.ToString() == dataset)!["fields"]!.AsArray().Select(f => f!["key"]!.ToString()).ToList();
        Assert.Contains("branch", fields);
        Assert.DoesNotContain("salary", fields);
        Assert.DoesNotContain("hireDate", fields); // Clerk1 works in the Tehran branch
        var listing = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "salary" }] };
        var sum = new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "sum", Field = "salary" }] };
        var filtered = new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "count" }], Filters = JsonNode.Parse("""{"field":"salary","op":"gt","value":100000000}""") };
        var byHire = new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "count" }], TimeRange = new TimeRangeSpec { Field = "hireDate", Preset = "last_n", Last = 5, Unit = "year" } };
        foreach (var spec in new[] { listing, sum, filtered, byHire })
            Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, spec))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await clerk1.GetAsync($"/api/reports/values?dataset={dataset}&field=salary")).StatusCode);
        Assert.Equal(2, await Count(S.Clerk1, dataset));

        // people the rule does not name report on it as usual
        Assert.Equal(240_000_000, N((await fx.Run(S.Clerk2, sum)).Rows[0]["m0"]));
        Assert.Equal(1, N((await fx.Run(S.Clerk2, filtered)).Rows[0]["m0"]));
        Assert.Equal(2, (await fx.Run(S.Manager, listing)).Rows.Count);
    }

    [DbFact]
    public async Task CalculatedMeasuresAreOfTheRowsAndFieldsTheirReaderHas()
    {
        // the Tehran reader reads Tehran's loans but the one shared item-level: every rate, share and running total is of those —
        // and a measure's own condition narrows its rows, never widens them past the reader's
        var spec = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "loanType" }],
            Measures =
            [
                new() { Agg = "count", Filter = JsonNode.Parse("""{"field":"decision","op":"eq","value":"approved"}""") },
                new() { Agg = "count" },
                new() { Agg = Aggregations.Formula, Formula = "m0 / m1", Format = "percent" },
                new() { Agg = "count", Window = "percent_of_total" },
                new() { Agg = "count", Filter = JsonNode.Parse("""{"any":[{"field":"branch","op":"eq","value":"isfahan"},{"field":"branch","op":"ne","value":"tehran"}]}""") },
            ],
        };
        Fresh();
        var r = await fx.Run(S.TehranReader, spec);
        var seen = S.Records.Where(x => x.Branch == "tehran" && !x.Shared).ToList();
        Assert.Equal(seen.Select(x => x.LoanType).Distinct().Count(), r.Rows.Count);
        foreach (var g in seen.GroupBy(x => x.LoanType))
        {
            var row = r.Rows.Single(x => x["d0"]!.ToString() == g.Key);
            decimal approved = g.Count(x => x.Status == "approved"), all = g.Count();
            Assert.Equal((approved, all, Math.Round(approved / all, 6), Math.Round(all / seen.Count, 6), 0m),
                (N(row["m0"]), N(row["m1"]), N(row["m2"]), N(row["m3"]), N(row["m4"])));
        }
        Assert.Equal((seen.Count, 1m), (N(r.Totals!["m1"]), N(r.Totals["m3"])));
        // a running total of theirs, month by month
        var running = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "createdAt", Bucket = "jalali_month" }], Measures = [new() { Agg = "count", Window = "cumulative" }],
        };
        var months = await fx.Run(S.TehranReader, running);
        Assert.Equal(seen.Count, N(months.Rows.Where(x => x["d0"] is not null).Last()["m0"]));

        // a field hidden from a person is in no measure's condition or formula of theirs; others use it as usual
        var schema = JsonNode.Parse($$$"""
            {"components":[
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"tehran","label":"تهران"},{"value":"isfahan","label":"اصفهان"}]},
              {"type":"currency","key":"bonus","label":"پاداش","access":{"hiddenFor":[{"type":"user","id":"{{{S.Clerk1}}}"}]}}
            ]}
            """)!.AsObject();
        var read = BuiltinLevels.ReadLevel.Id;
        var (form, _) = await NewForm("rpt-bonus", schema, null, (S.Clerk1, read, null), (S.Clerk2, read, null));
        await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["branch"] = "tehran", ["bonus"] = 30_000_000 }, "P-1");
        await Record(form, S.Manager, S.UnitIsfahan, new JsonObject { ["branch"] = "isfahan", ["bonus"] = 10_000_000 }, "P-2");
        await Record(form, S.Manager, S.UnitIsfahan, new JsonObject { ["branch"] = "isfahan" }, "P-3");
        var dataset = FormDatasets.KeyOf("rpt-bonus");
        Fresh();
        var byBonus = new QuerySpec
        {
            Dataset = dataset, Dimensions = [new() { Field = "branch" }],
            Measures = [new() { Agg = "count", Filter = JsonNode.Parse("""{"field":"bonus","op":"gt","value":20000000}""") }, new() { Agg = "count" }, new() { Agg = Aggregations.Formula, Formula = "m0 / m1" }],
        };
        var ofBonus = new QuerySpec
        {
            Dataset = dataset, Dimensions = [new() { Field = "branch" }],
            Measures = [new() { Agg = "sum", Field = "bonus" }, new() { Agg = "count" }, new() { Agg = Aggregations.Formula, Formula = "m0 / m1" }],
        };
        foreach (var hidden in new[] { byBonus, ofBonus })
            Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, hidden))).Status);
        var clerk2 = await fx.Run(S.Clerk2, byBonus);
        Assert.Equal((1m, 1m), (N(clerk2.Rows.Single(x => x["d0"]!.ToString() == "tehran")["m2"]), N(clerk2.Totals!["m0"])));
        Assert.Equal(0m, N(clerk2.Rows.Single(x => x["d0"]!.ToString() == "isfahan")["m2"]));
        Assert.Equal(Math.Round(40_000_000m / 3, 6), N((await fx.Run(S.Clerk2, ofBonus)).Totals!["m2"]));
    }

    private static string Grades(string protect) => $$"""
        {"components":[
          {"type":"text","key":"fullName","label":"نام"},
          {"type":"currency","key":"salary","label":"حقوق"{{protect}}},
          {"type":"select","key":"grade","label":"رتبه","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"},{"value":"c","label":"ج"}]{{protect}}}
        ]}
        """;

    private static JsonObject Staff(string name, decimal salary, string grade) => new() { ["fullName"] = name, ["salary"] = salary, ["grade"] = grade };

    [Raval.Tests.Core.DbTheory]
    [InlineData("hidden")]
    [InlineData("sensitive")]
    public async Task WhatTheVersionOfOlderRecordsHidesOrMasksReadsAsEmptyThere(string protection)
    {
        // version 1 hides the salary and the grade from Clerk1 (or makes them sensitive: Clerk1 reads without
        // «دیدن داده‌های حساس»); version 2 lifts that. Records keep their version, and the records list keeps them
        // hidden or masked there
        var key = "rpt-v-" + protection;
        var protect = protection == "hidden" ? $$""","access":{"hiddenFor":[{"type":"user","id":"{{S.Clerk1}}"}]}""" : ""","sensitive":true""";
        var (form, _) = await NewForm(key, JsonNode.Parse(Grades(protect))!.AsObject(), null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null),
            (S.Manager, BuiltinLevels.FullControl.Id, null));
        await Record(form, S.Manager, S.UnitTehran, Staff("الف", 100_000_000, "a"), "V-1");
        await Record(form, S.Manager, S.UnitTehran, Staff("ب", 900_000_000, "b"), "V-2");
        await Publish(form, JsonNode.Parse(Grades(""))!.AsObject());
        await Record(form, S.Manager, S.UnitTehran, Staff("ج", 700_000_000, "c"), "V-3", version: 2);
        Fresh();
        var dataset = FormDatasets.KeyOf(key);

        var listed = await ListedRecords("rpt_clerk1", form);
        Assert.Equal(700_000_000m, N(listed["V-3"]["salary"]));
        Assert.DoesNotContain("900000000", listed["V-2"].ToJsonString());

        // on the records of version 1 both read as empty in table rows, measures, filters and groups
        var rows = (await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "salary" }, new() { Field = "grade" }] }))
            .Rows.ToDictionary(r => r["d0"]!.ToString());
        Assert.Null(rows["V-1"]["d1"]);
        Assert.Null(rows["V-2"]["d2"]);
        Assert.Equal(700_000_000m, N(rows["V-3"]["d1"]));
        Assert.Equal("c", rows["V-3"]["d2"]!.ToString());
        Assert.Equal(700_000_000m, N((await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "sum", Field = "salary" }] })).Rows[0]["m0"]));
        Assert.Equal(700_000_000m, N((await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "max", Field = "salary" }] })).Rows[0]["m0"]));
        const string over = """{"field":"salary","op":"gt","value":500000000}""";
        Assert.Equal(1, await Count(S.Clerk1, dataset, over));
        Assert.Equal((await ListedRecords("rpt_clerk1", form, over)).Count, await Count(S.Clerk1, dataset, over));
        Assert.Equal(2, await Count(S.Clerk1, dataset, """{"field":"salary","op":"empty"}"""));
        Assert.Equal(0, await Count(S.Clerk1, dataset, """{"field":"grade","op":"eq","value":"b"}"""));
        var byGrade = (await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "grade" }], Measures = [new() { Agg = "count" }] }))
            .Rows.ToDictionary(r => r["d0"]?.ToString() ?? "", r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["c"] = 1, [""] = 2 }, byGrade);
        var clerk1 = await fx.Client("rpt_clerk1");
        var spec = new { dataset, dimensions = new[] { new { field = "grade" } }, measures = new[] { new { agg = "count" } } };
        var asked = await clerk1.PostJson("/api/reports/query", new { spec, rql = "salary > 500000000" });
        Assert.Equal(1, N(asked["result"]!["totals"]!["m0"]));

        // people the older version does not restrict read every record
        Assert.Equal(1_700_000_000m, N((await fx.Run(S.Manager, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "sum", Field = "salary" }] })).Rows[0]["m0"]));
        Assert.Equal(2, await Count(S.Manager, dataset, over));
        if (protection == "sensitive")
        {
            // values sensitive on some records go to no model, even for people who read them
            var manager = await fx.Client("rpt_manager");
            var modelCalls = fx.App.Ai.Requests.Count;
            var narrative = await manager.PostJson("/api/reports/narrative",
                new { spec = new { dataset, dimensions = new[] { new { field = "fullName" } }, measures = new[] { new { agg = "sum", field = "salary" } } } });
            Assert.False(narrative["polished"]!.GetValue<bool>());
            Assert.Contains("محرمانه", narrative["note"]!.ToString());
            Assert.Equal(modelCalls, fx.App.Ai.Requests.Count);
        }
    }

    private static readonly JsonObject AccountSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
          {"type":"currency","key":"balance","label":"مانده","sensitive":true},
          {"type":"select","key":"segment","label":"بخش","options":[{"value":"retail","label":"خرد"},{"value":"vip","label":"ویژه"}]}
        ]}
        """)!.AsObject();

    private static JsonObject Account(string name, string nationalCode, decimal balance, string segment) =>
        new() { ["name"] = name, ["nationalCode"] = nationalCode, ["balance"] = balance, ["segment"] = segment };

    [DbFact]
    public async Task ARecordsOwnPermissionsDecideWhetherItsSensitiveValuesAreRead()
    {
        // an officer with «دیدن داده‌های حساس» on the form; the VIP account has permissions of its own that let them only read it
        var officer = await fx.App.CreateUser("rpt_officer");
        var (form, _) = await NewForm("rpt-accounts", AccountSchema, null, (officer, BuiltinLevels.FullControl.Id, null), (S.Clerk2, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Manager, S.UnitTehran, Account("عادی", "0499370899", 100_000_000, "retail"), "AC-1");
        var vip = await Record(form, S.Manager, S.UnitTehran, Account("ویژه", "0012345679", 900_000_000, "vip"), "AC-2");
        // the reverse: Clerk2 reads the form without it, and gets it on a third account of their own
        var own = await Record(form, S.Manager, S.UnitTehran, Account("سوم", "0076543210", 50_000_000, "retail"), "AC-3");
        await OwnPermissions(form, vip, (officer, BuiltinLevels.ReadLevel.Id), (S.Clerk2, BuiltinLevels.ReadLevel.Id));
        await OwnPermissions(form, own, (officer, BuiltinLevels.FullControl.Id), (S.Clerk2, BuiltinLevels.FullControl.Id));
        var dataset = FormDatasets.KeyOf("rpt-accounts");

        // the records list shows the officer the VIP account masked and leaves it out of filters on the national code
        var listed = await ListedRecords("rpt_officer", form);
        Assert.Equal("••••5679", listed["AC-2"]["nationalCode"]!.ToString());
        Assert.Equal("0499370899", listed["AC-1"]["nationalCode"]!.ToString());
        const string vipCode = """{"field":"nationalCode","op":"eq","value":"0012345679"}""";
        Assert.Empty(await ListedRecords("rpt_officer", form, vipCode));

        // reports alike: the VIP account takes no part where its sensitive values would decide or add up
        Assert.Equal(0, await Count(officer, dataset, vipCode));
        Assert.Equal(1, await Count(officer, dataset, """{"field":"nationalCode","op":"eq","value":"0499370899"}"""));
        Assert.Equal(0, await Count(officer, dataset, """{"field":"balance","op":"gt","value":500000000}"""));
        Assert.Equal(150_000_000m, N((await fx.Run(officer, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "sum", Field = "balance" }] })).Rows[0]["m0"]));
        var bySegment = await fx.Run(officer, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "segment" }], Measures = [new() { Agg = "max", Field = "balance" }] });
        Assert.DoesNotContain(bySegment.Rows, r => N(r["m0"]) == 900_000_000m);
        var byCode = await fx.Run(officer, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "nationalCode" }], Measures = [new() { Agg = "count" }] });
        Assert.DoesNotContain("0012345679", System.Text.Json.JsonSerializer.Serialize(byCode.Rows));
        var officerClient = await fx.Client("rpt_officer");
        var values = (await officerClient.GetJson($"/api/reports/values?dataset={dataset}&field=nationalCode")).AsArray().Select(v => v!["value"]!.ToString()).ToList();
        Assert.Contains("0499370899", values);
        Assert.DoesNotContain("0012345679", values);
        // counting the accounts, or where a code is filled, still counts it
        Assert.Equal(3, await Count(officer, dataset));
        Assert.Equal(3, N((await fx.Run(officer, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "count", Field = "nationalCode" }] })).Rows[0]["m0"]));
        // listed, it is there with its values masked, as in the records list
        var rows = (await fx.Run(officer, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "nationalCode" }, new() { Field = "balance" }] }))
            .Rows.ToDictionary(r => r["d0"]!.ToString());
        Assert.Equal(3, rows.Count);
        Assert.Equal("••••5679", rows["AC-2"]["d1Label"]!.ToString());
        Assert.Equal("••••••", rows["AC-2"]["d2Label"]!.ToString());
        Assert.Equal("0499370899", rows["AC-1"]["d1Label"]!.ToString());
        Assert.Equal("۱۰۰۰۰۰۰۰۰", rows["AC-1"]["d2Label"]!.ToString());
        Assert.DoesNotContain("0012345679", System.Text.Json.JsonSerializer.Serialize(rows.Values));

        // Clerk2 reads the form without «دیدن داده‌های حساس» but has it on the third account: the records list shows its
        // values, and so does a listing; filters on sensitive fields stay closed to them
        var clerk2 = await ListedRecords("rpt_clerk2", form);
        Assert.Equal("0076543210", clerk2["AC-3"]["nationalCode"]!.ToString());
        Assert.Equal("••••0899", clerk2["AC-1"]["nationalCode"]!.ToString());
        var forClerk2 = (await fx.Run(S.Clerk2, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "nationalCode" }, new() { Field = "segment" }] }))
            .Rows.ToDictionary(r => r["d0"]!.ToString());
        Assert.Equal("0076543210", forClerk2["AC-3"]["d1Label"]!.ToString());
        Assert.Equal("••••0899", forClerk2["AC-1"]["d1Label"]!.ToString());
        Assert.Equal("••••5679", forClerk2["AC-2"]["d1Label"]!.ToString());
        Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk2, new QuerySpec
        {
            Dataset = dataset, Measures = [new() { Agg = "count" }], Filters = JsonNode.Parse("""{"field":"nationalCode","op":"eq","value":"0076543210"}"""),
        }))).Status);
        var balances = await fx.Run(S.Clerk2, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "balance" }] });
        var amounts = balances.Rows.ToDictionary(r => r["d0"]!.ToString(), r => r["d1Label"]!.ToString());
        Assert.Equal("۵۰۰۰۰۰۰۰", amounts["AC-3"]);
        Assert.Equal("••••••", amounts["AC-1"]);
        // the value they read is a number, as anywhere else
        Assert.Equal(("number", 50_000_000m), (balances.Columns[1].Type, N(balances.Rows.Single(r => r["d0"]!.ToString() == "AC-3")["d1"])));
    }

    [DbFact]
    public async Task AnOpenedSensitiveUnitKeepsToTheRecordsWhoseUnitItsReaderReads()
    {
        // an officer with «دیدن داده‌های حساس» on the form; the VIP customer's own permissions let them only read it. Opening the
        // customer's (sensitive) unit chooses records by it, as a filter on it does: the VIP record takes no part — in a list, its
        // total, its Excel file and its groups alike —, so no opened tree tells where its unit is
        var officer = await fx.App.CreateUser("rpt_unit_officer");
        var schema = JsonNode.Parse("""
            {"components":[
              {"type":"text","key":"name","label":"نام"},
              {"type":"orgUnit","key":"branchUnit","label":"واحد مشتری","sensitive":true}
            ]}
            """)!.AsObject();
        var (form, _) = await NewForm("rpt-unit-secret", schema, null, (officer, BuiltinLevels.FullControl.Id, null));
        await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["name"] = "عادی", ["branchUnit"] = S.UnitIsfahan.ToString() }, "SU-1");
        var vip = await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["name"] = "ویژه", ["branchUnit"] = S.UnitTehran.ToString() }, "SU-2");
        await OwnPermissions(form, vip, (officer, BuiltinLevels.ReadLevel.Id));
        var dataset = FormDatasets.KeyOf("rpt-unit-secret");
        var root = Raval.Core.Seed.Seeder.RootOrgUnit;

        // the records list and a report's filter leave the VIP record out of what its unit decides
        Assert.Equal(2, (await ListedRecords("rpt_unit_officer", form)).Count);
        var inTehran = $$"""{"field":"branchUnit","op":"eq","value":"{{S.UnitTehran}}"}""";
        Assert.Empty(await ListedRecords("rpt_unit_officer", form, inTehran));
        Assert.Equal(0, await Count(officer, dataset, inTehran));

        // a list opened at a unit: the records of its tree whose unit the officer reads, and its total as many
        QuerySpec Opened(Guid unit) => new() { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "branchUnit", Under = unit.ToString() }] };
        async Task<List<string>> Numbers(Guid unit)
        {
            Fresh();
            var page = await fx.Run(officer, Opened(unit), page: new ListPage(0, 50));
            Assert.Equal(page.Rows.Count, page.Total);
            return [.. page.Rows.Select(r => r["d0"]!.ToString()).Order()];
        }
        Assert.Empty(await Numbers(S.UnitTehran));
        Assert.Equal(["SU-1"], await Numbers(S.UnitIsfahan));
        Assert.Equal(["SU-1"], await Numbers(root));
        var client = await fx.Client("rpt_unit_officer");
        var file = await client.PostAsJsonAsync("/api/reports/export", new { spec = Opened(S.UnitTehran).ToJson(), title = "مشتریان" });
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        using (var wb = new XLWorkbook(await file.Content.ReadAsStreamAsync()))
            Assert.DoesNotContain(wb.Worksheets.First().RowsUsed(), r => r.Cell(1).GetString() == "SU-2");
        // grouped by the units under the root, the same records: a group's count is its list's rows
        var groups = (await fx.Run(officer, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "branchUnit", Under = root.ToString() }], Measures = [new() { Agg = "count" }] }))
            .Rows.ToDictionary(r => r["d0"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { [S.UnitIsfahan.ToString()] = 1 }, groups);

        // not opened, the list shows the VIP record with its unit masked, as the records list does
        var plain = (await fx.Run(officer, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "branchUnit" }] }))
            .Rows.ToDictionary(r => r["d0"]!.ToString(), r => r["d1Label"]!.ToString());
        Assert.Equal(("••••••", "شعبه اصفهان"), (plain["SU-2"], plain["SU-1"]));
    }

    private static JsonObject CodeSchema(string mask) => JsonNode.Parse($$"""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"{{mask}}"}
        ]}
        """)!.AsObject();

    [DbFact]
    public async Task AMaskedValueIsMaskedAsItsRecordsVersionMasksIt()
    {
        // version 1 masks the national code whole, version 2 shows its last four digits: the records list masks a record as its
        // own version does (RecordSecurity.SensitiveDef), so the records of version 1 never show their last four digits. The
        // manager is the officer here, with «دیدن داده‌های حساس» on the form
        var officer = S.Manager;
        var (form, _) = await NewForm("rpt-mask-v", CodeSchema("all"), null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null), (officer, BuiltinLevels.FullControl.Id, null));
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "الف", ["nationalCode"] = "0012345679" }, "MS-1");
        var own = await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ب", ["nationalCode"] = "0076543210" }, "MS-2");
        await Publish(form, CodeSchema("last4"));
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ج", ["nationalCode"] = "0499370899" }, "MS-3", version: 2);
        // MS-2's own permissions let the officer only read it (no «دیدن داده‌های حساس»)
        await OwnPermissions(form, own, (officer, BuiltinLevels.ReadLevel.Id), (S.Clerk1, BuiltinLevels.ReadLevel.Id));
        var dataset = FormDatasets.KeyOf("rpt-mask-v");

        var clerkList = await ListedRecords("rpt_clerk1", form);
        Assert.Equal(("••••••", "••••••", "••••0899"),
            (clerkList["MS-1"]["nationalCode"]!.ToString(), clerkList["MS-2"]["nationalCode"]!.ToString(), clerkList["MS-3"]["nationalCode"]!.ToString()));
        Assert.Equal("••••••", (await ListedRecords("rpt_manager", form))["MS-2"]["nationalCode"]!.ToString());

        // reports mask the same rows the same way: without the right on the form, and where a record's own ACL withholds it
        var spec = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "nationalCode" }] };
        var clerk = (await fx.Run(S.Clerk1, spec)).Rows.ToDictionary(r => r["d0"]!.ToString(), r => r["d1Label"]!.ToString());
        Assert.Equal(("••••••", "••••••", "••••0899"), (clerk["MS-1"], clerk["MS-2"], clerk["MS-3"]));
        var forOfficer = (await fx.Run(officer, spec)).Rows.ToDictionary(r => r["d0"]!.ToString(), r => r["d1Label"]!.ToString());
        Assert.Equal(("0012345679", "••••••", "0499370899"), (forOfficer["MS-1"], forOfficer["MS-2"], forOfficer["MS-3"]));
        var groups = (await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "nationalCode" }], Measures = [new() { Agg = "count" }] }))
            .Rows.ToDictionary(r => r["d0Label"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["••••••"] = 2, ["••••0899"] = 1 }, groups);
        Assert.DoesNotContain("5679", System.Text.Json.JsonSerializer.Serialize(groups));
    }

    [DbFact]
    public async Task APersonOrALookupIsMaskedWholeAsInTheRecordsList()
    {
        // «last4» on a field whose value is an object: the records list masks it whole (RecordSecurity.Mask), reports did show
        // the last four characters of the person's id or of the lookup's label
        var schema = JsonNode.Parse("""
            {"components":[
              {"type":"user","key":"guarantor","label":"ضامن","sensitive":true,"mask":"last4"},
              {"type":"lookup","key":"branchRef","label":"شعبهٔ مرجع","sensitive":true,"mask":"last4"}
            ]}
            """)!.AsObject();
        var (form, _) = await NewForm("rpt-guarantor", schema, null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Manager, S.UnitTehran, new JsonObject
        {
            ["guarantor"] = new JsonObject { ["id"] = S.Clerk2.ToString(), ["name"] = "ضامن" },
            ["branchRef"] = new JsonObject { ["value"] = "b-1029", ["label"] = "شعبهٔ مرکزی ۱۰۲۹" },
        }, "G-1");
        Fresh();
        var listed = (await ListedRecords("rpt_clerk1", form))["G-1"];
        Assert.Equal(("••••••", "••••••"), (listed["guarantor"]!.ToString(), listed["branchRef"]!.ToString()));
        var row = (await fx.Run(S.Clerk1, new QuerySpec
        {
            Dataset = FormDatasets.KeyOf("rpt-guarantor"), Dimensions = [new() { Field = "number" }, new() { Field = "guarantor" }, new() { Field = "branchRef" }],
        })).Rows.Single();
        Assert.Equal(("••••••", "••••••"), (row["d1Label"]!.ToString(), row["d2Label"]!.ToString()));
    }

    private static readonly JsonObject BalanceSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"currency","key":"balance","label":"مانده","sensitive":true},
          {"type":"datetime","key":"openedAt","label":"زمان افتتاح","sensitive":true}
        ]}
        """)!.AsObject();

    private static JsonObject Opened(string name, decimal balance, string openedAt) => new() { ["name"] = name, ["balance"] = balance, ["openedAt"] = openedAt };

    [DbFact]
    public async Task ARecordWithheldFromAnOfficerLeavesTheRestOfTheirListingAsItWas()
    {
        // an officer (the manager) with «دیدن داده‌های حساس» on the form lists accounts, and the two largest balances
        var officer = S.Manager;
        var (form, _) = await NewForm("rpt-balances", BalanceSchema, null, (officer, BuiltinLevels.FullControl.Id, null));
        await Record(form, S.Submitter, S.UnitTehran, Opened("الف", 100_000_000, "2025-03-01T10:30:00Z"), "B-1");
        await Record(form, S.Submitter, S.UnitTehran, Opened("ج", 50_000_000, "2025-04-01T08:00:00Z"), "B-3");
        Fresh();
        var dataset = FormDatasets.KeyOf("rpt-balances");
        var top = new QuerySpec
        {
            Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "balance" }], Sort = [new() { By = "balance", Dir = "desc" }], Limit = 2,
        };
        var listing = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "balance" }, new() { Field = "openedAt" }] };
        static string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);
        var before = await fx.Run(officer, listing);
        Assert.Equal(["B-1", "B-3"], (await fx.Run(officer, top)).Rows.Select(r => r["d0"]!.ToString()));

        // a record they cannot see (its own permissions name only someone else) changes nothing of it
        var hidden = await Record(form, S.Submitter, S.UnitTehran, Opened("د", 700_000_000, "2025-05-01T09:00:00Z"), "B-4");
        await OwnPermissions(form, hidden, (S.Clerk2, BuiltinLevels.FullControl.Id));
        Assert.Equal(["B-1", "B-3"], (await fx.Run(officer, top)).Rows.Select(r => r["d0"]!.ToString()));
        var unchanged = await fx.Run(officer, listing);
        Assert.Equal(Json(before.Rows), Json(unchanged.Rows));
        Assert.Equal(before.Columns.Select(c => (c.Type, c.Masked)), unchanged.Columns.Select(c => (c.Type, c.Masked)));

        // one they read without the right (its own permissions let them only read it) is listed masked, and takes no part in a
        // listing ordered by the balance, as in the records list; the other rows keep their values, types, times and order
        var vip = await Record(form, S.Submitter, S.UnitTehran, Opened("ب", 900_000_000, "2025-02-01T07:00:00Z"), "B-2");
        await OwnPermissions(form, vip, (officer, BuiltinLevels.ReadLevel.Id));
        var client = await fx.Client("rpt_manager");
        var listed = await client.PostJson($"/api/forms/{form}/records/query", new { status = "submitted", sort = "balance:desc", pageSize = 2 });
        Assert.Equal(["B-1", "B-3"], listed["items"]!.AsArray().Select(i => i!["number"]!.ToString()));
        Assert.Equal(["B-1", "B-3"], (await fx.Run(officer, top)).Rows.Select(r => r["d0"]!.ToString()));
        var after = await fx.Run(officer, listing);
        var rows = after.Rows.ToDictionary(r => r["d0"]!.ToString());
        Assert.Equal(["B-1", "B-2", "B-3"], rows.Keys.Order());
        Assert.Equal(("••••••", "••••••"), (rows["B-2"]["d1Label"]!.ToString(), rows["B-2"]["d2Label"]!.ToString()));
        Assert.Equal(Json(before.Rows), Json(after.Rows.Where(r => r["d0"]!.ToString() != "B-2")));
        Assert.Equal(100_000_000m, N(rows["B-1"]["d1"]));
        Assert.Equal(before.Columns.Select(c => (c.Type, c.Format)), after.Columns.Select(c => (c.Type, c.Format)));
        Assert.DoesNotContain("900000000", Json(after.Rows));
        Assert.DoesNotContain("2025-02-01", Json(after.Rows));
    }

    private static readonly JsonObject TagsSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"multiselect","key":"tags","label":"برچسب","sensitive":true,"options":[{"value":"x","label":"ایکس"},{"value":"y","label":"وای"}]}
        ]}
        """)!.AsObject();

    [DbFact]
    public async Task AMaskedListIsOneMaskHoweverManyValuesItHolds()
    {
        // the records list masks a sensitive list whole («••••••»): reports show one mask per record, not one per value, so how
        // many values a masked record holds stays unknown — to an officer on a record whose own ACL withholds the right, and to
        // a clerk without it (the manager is the officer)
        var officer = S.Manager;
        var (form, _) = await NewForm("rpt-tags-secret", TagsSchema, null, (officer, BuiltinLevels.FullControl.Id, null), (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "الف", ["tags"] = new JsonArray("x") }, "TS-1");
        var vip = await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ب", ["tags"] = new JsonArray("x", "y") }, "TS-2");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ج", ["tags"] = new JsonArray() }, "TS-3");
        await OwnPermissions(form, vip, (officer, BuiltinLevels.ReadLevel.Id), (S.Clerk1, BuiltinLevels.ReadLevel.Id));
        var dataset = FormDatasets.KeyOf("rpt-tags-secret");
        Assert.Equal("••••••", (await ListedRecords("rpt_manager", form))["TS-2"]["tags"]!.ToString());
        Assert.Equal("••••••", (await ListedRecords("rpt_clerk1", form))["TS-2"]["tags"]!.ToString());

        var listing = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "tags" }] };
        static List<string> Labels(QueryResult r, string number) => r.Rows.Where(x => x["d0"]!.ToString() == number).Select(x => x["d1Label"]!.ToString()).ToList();
        var forOfficer = await fx.Run(officer, listing);
        Assert.Equal(["••••••"], Labels(forOfficer, "TS-2"));
        Assert.Equal(["ایکس"], Labels(forOfficer, "TS-1"));
        var forClerk = await fx.Run(S.Clerk1, listing);
        Assert.Equal(["••••••"], Labels(forClerk, "TS-1"));
        Assert.Equal(["••••••"], Labels(forClerk, "TS-2"));
        Assert.Equal([ReportEngine.Empty], Labels(forClerk, "TS-3")); // an empty list shows no mask, as in the records list
        // grouped by it, the clerk counts the records whose list is filled, not their values
        var groups = (await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "tags" }], Measures = [new() { Agg = "count" }] }))
            .Rows.ToDictionary(r => r["d0Label"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["••••••"] = 2, [ReportEngine.Empty] = 1 }, groups);
    }

    /// <summary>A list's rows read a page at a time until a page is not full: each page says how many rows the list has.</summary>
    private async Task<List<JsonObject>> Paged(Guid who, QuerySpec spec, int size, long total)
    {
        Fresh();
        var rows = new List<JsonObject>();
        for (var offset = 0; ; offset += size)
        {
            var page = await fx.Run(who, spec, page: new ListPage(offset, size));
            Assert.Equal(total, page.Total);
            rows.AddRange(page.Rows);
            if (page.Rows.Count < size) return rows;
        }
    }

    [DbFact]
    public async Task AListIsTheRecordsListOfItsReaderPageByPage()
    {
        // Clerk1 reads the retail accounts (a row filter) without «دیدن داده‌های حساس»; the manager is an officer with it on the
        // form, but one account's own permissions let them only read it. A list («فهرست») shows each the records the records
        // list shows them, a page at a time, masked as there
        var officer = S.Manager;
        var (form, _) = await NewForm("rpt-list-accounts", AccountSchema, null,
            (S.Clerk1, BuiltinLevels.ReadLevel.Id, """{"field":"segment","op":"eq","value":"retail"}"""), (officer, BuiltinLevels.FullControl.Id, null));
        var ids = new Dictionary<string, Guid>();
        foreach (var (number, data) in new[]
                 {
                     ("LA-1", Account("الف", "0499370899", 100_000_000, "retail")), ("LA-2", Account("ب", "0012345679", 900_000_000, "vip")),
                     ("LA-3", Account("ج", "0076543210", 50_000_000, "retail")), ("LA-4", Account("د", "0011111111", 70_000_000, "retail")),
                     ("LA-5", Account("ه", "0022222222", 300_000_000, "retail")), ("LA-6", Account("و", "0033333333", 20_000_000, "vip")),
                     ("LA-7", Account("ز", "0044444444", 60_000_000, "retail")),
                 })
            ids[number] = await Record(form, S.Submitter, S.UnitTehran, data, number);
        await OwnPermissions(form, ids["LA-5"], (officer, BuiltinLevels.ReadLevel.Id), (S.Clerk1, BuiltinLevels.ReadLevel.Id));
        var dataset = FormDatasets.KeyOf("rpt-list-accounts");
        var list = new QuerySpec
        {
            Dataset = dataset, Sort = [new() { By = "number", Dir = "asc" }],
            Dimensions = [new() { Field = "number" }, new() { Field = "name" }, new() { Field = "nationalCode" }, new() { Field = "balance" }, new() { Field = "segment" }],
        };

        // Clerk1: the retail accounts, with the masks of the records list
        var listed = await ListedRecords("rpt_clerk1", form);
        Assert.Equal(["LA-1", "LA-3", "LA-4", "LA-5", "LA-7"], listed.Keys.Order());
        var rows = await Paged(S.Clerk1, list, 2, listed.Count);
        Assert.Equal(listed.Keys.Order(), rows.Select(r => r["d0"]!.ToString()));
        foreach (var r in rows)
        {
            var record = listed[r["d0"]!.ToString()];
            Assert.Equal((record["nationalCode"]!.ToString(), "••••••"), (r["d2Label"]!.ToString(), r["d3Label"]!.ToString()));
            Assert.StartsWith("••••", r["d2Label"]!.ToString());
        }
        var json = System.Text.Json.JsonSerializer.Serialize(rows);
        foreach (var secret in new[] { "0499370899", "0076543210", "0022222222", "100000000", "300000000" }) Assert.DoesNotContain(secret, json);
        // filtering by a masked value is refused, in a list as in any report
        var byCode = list.Clone();
        byCode.Filters = JsonNode.Parse("""{"field":"nationalCode","op":"eq","value":"0499370899"}""");
        Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, byCode, page: new ListPage(0, 10)))).Status);

        // the officer: every account, the one whose own permissions withhold the right masked as the records list masks it
        var forOfficer = (await Paged(officer, list, 3, 7)).ToDictionary(r => r["d0"]!.ToString());
        var officerListed = await ListedRecords("rpt_manager", form);
        Assert.Equal(officerListed.Keys.Order(), forOfficer.Keys.Order());
        Assert.Equal((officerListed["LA-5"]["nationalCode"]!.ToString(), "••••••"), (forOfficer["LA-5"]["d2Label"]!.ToString(), forOfficer["LA-5"]["d3Label"]!.ToString()));
        Assert.Equal(("0012345679", 900_000_000m), (forOfficer["LA-2"]["d2Label"]!.ToString(), N(forOfficer["LA-2"]["d3"])));
        // ordered by the balance, it leaves that account out as the records list does, on every page and in its total
        var byBalance = list.Clone();
        byBalance.Sort = [new() { By = "balance", Dir = "desc" }];
        var manager = await fx.Client("rpt_manager");
        var sorted = (await manager.PostJson($"/api/forms/{form}/records/query", new { status = "submitted", sort = "balance:desc", pageSize = 100 }))["items"]!.AsArray()
            .Select(i => i!["number"]!.ToString()).ToList();
        Assert.Equal(["LA-2", "LA-1", "LA-4", "LA-7", "LA-3", "LA-6"], sorted);
        Assert.Equal(sorted, (await Paged(officer, byBalance, 4, sorted.Count)).Select(r => r["d0"]!.ToString()));

        // the API: a page of the list and how many rows it has in all
        var clerk1 = await fx.Client("rpt_clerk1");
        var spec = new { dataset, dimensions = new[] { new { field = "number" }, new { field = "balance" } }, sort = new[] { new { by = "number", dir = "asc" } } };
        var second = (await clerk1.PostJson("/api/reports/query", new { spec, offset = 2, pageSize = 2 }))["result"]!;
        Assert.Equal((5L, 2, 2), (second["total"]!.GetValue<long>(), second["offset"]!.GetValue<int>(), second["pageSize"]!.GetValue<int>()));
        Assert.Equal(["LA-4", "LA-5"], second["rows"]!.AsArray().Select(r => r!["d0"]!.ToString()));

        // its Excel file: every row; numbers as numbers where they are shown, codes and masks as text (leading zeros kept)
        static Dictionary<string, IXLRow> Sheet(XLWorkbook wb) =>
            wb.Worksheets.First().RowsUsed().Where(r => r.Cell(1).GetString().StartsWith("LA-", StringComparison.Ordinal)).ToDictionary(r => r.Cell(1).GetString());
        var exportSpec = new
        {
            dataset, sort = new[] { new { by = "number", dir = "asc" } },
            dimensions = new[] { new { field = "number" }, new { field = "name" }, new { field = "nationalCode" }, new { field = "balance" }, new { field = "segment" } },
        };
        var clerkFile = await clerk1.PostAsJsonAsync("/api/reports/export", new { spec = exportSpec, title = "حساب‌ها" });
        Assert.Equal(HttpStatusCode.OK, clerkFile.StatusCode);
        using (var wb = new XLWorkbook(await clerkFile.Content.ReadAsStreamAsync()))
        {
            var sheet = Sheet(wb);
            Assert.Equal(listed.Keys.Order(), sheet.Keys.Order());
            Assert.Equal((listed["LA-1"]["nationalCode"]!.ToString(), "••••••"), (sheet["LA-1"].Cell(3).GetString(), sheet["LA-1"].Cell(4).GetString()));
            Assert.Equal(XLDataType.Text, sheet["LA-1"].Cell(4).DataType);
            Assert.DoesNotContain(sheet.Values, r => r.Cell(4).GetString().Contains("00000"));
        }
        using (var wb = new XLWorkbook(await (await manager.PostAsJsonAsync("/api/reports/export", new { spec = exportSpec, title = "حساب‌ها" })).Content.ReadAsStreamAsync()))
        {
            var sheet = Sheet(wb);
            Assert.Equal(7, sheet.Count);
            Assert.Equal((XLDataType.Number, 900_000_000d), (sheet["LA-2"].Cell(4).DataType, sheet["LA-2"].Cell(4).GetDouble()));
            Assert.Equal((XLDataType.Text, "0012345679", "@"), (sheet["LA-2"].Cell(3).DataType, sheet["LA-2"].Cell(3).GetString(), sheet["LA-2"].Cell(3).Style.NumberFormat.Format));
            Assert.Equal(("••••••", XLDataType.Text), (sheet["LA-5"].Cell(4).GetString(), sheet["LA-5"].Cell(4).DataType));
            Assert.Equal("ویژه", sheet["LA-2"].Cell(5).GetString());
        }
    }

    [DbFact]
    public async Task AListShowsEachRecordOnceWithItsListsValuesTogether()
    {
        var schema = JsonNode.Parse("""
            {"components":[
              {"type":"text","key":"name","label":"نام"},
              {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"x","label":"ایکس"},{"value":"y","label":"وای"}]},
              {"type":"users","key":"reviewers","label":"بررسی‌کنندگان"}
            ]}
            """)!.AsObject();
        var (form, _) = await NewForm("rpt-list-tags", schema, null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject
        {
            ["name"] = "الف", ["tags"] = new JsonArray("x", "y"),
            ["reviewers"] = new JsonArray(new JsonObject { ["id"] = S.Clerk1.ToString() }, new JsonObject { ["id"] = S.Clerk2.ToString() }),
        }, "LT-1");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ب", ["tags"] = new JsonArray(), ["reviewers"] = new JsonArray() }, "LT-2");
        Fresh();
        var list = new QuerySpec
        {
            Dataset = FormDatasets.KeyOf("rpt-list-tags"),
            Dimensions = [new() { Field = "number" }, new() { Field = "tags" }, new() { Field = "reviewers" }, new() { Field = "name" }],
        };
        var r = await fx.Run(S.Clerk1, list, page: new ListPage(0, 10));
        Assert.Equal((2, (long?)2), (r.Rows.Count, r.Total));
        Assert.True(r.Columns[1].Multi && r.Columns[2].Multi);
        var rows = r.Rows.ToDictionary(x => x["d0"]!.ToString());
        Assert.Equal(["x", "y"], rows["LT-1"]["d1"]!.AsArray().Select(v => v!.ToString()));
        Assert.Equal(("ایکس، وای", "علی رضایی، مریم احمدی"), (rows["LT-1"]["d1Label"]!.ToString(), rows["LT-1"]["d2Label"]!.ToString()));
        Assert.Equal((ReportEngine.Empty, ReportEngine.Empty), (rows["LT-2"]["d1Label"]!.ToString(), rows["LT-2"]["d2Label"]!.ToString()));
        // a list's rows may hold several list fields; a report's group is one value of one of them
        Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, new QuerySpec
        {
            Dataset = list.Dataset, Dimensions = [new() { Field = "tags" }, new() { Field = "reviewers" }], Measures = [new() { Agg = "count" }],
        }))).Status);
    }

    private static readonly JsonObject GradeSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"select","key":"grade","label":"درجه","sensitive":true,"options":[{"value":"a","label":"ممتاز"},{"value":"b","label":"عادی"}]},
          {"type":"currency","key":"balance","label":"مانده","sensitive":true}
        ]}
        """)!.AsObject();

    [DbFact]
    public async Task APivotsTotalsShowNoMoreThanItsRows()
    {
        // the clerk reads the grade of one account only (its own permissions give them «دیدن داده‌های حساس»): in a pivot by name
        // and grade it is a group of its own and the others one mask — in the rows and in every subtotal over them
        var (form, _) = await NewForm("rpt-grade-pivot", GradeSchema, null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        var theirs = await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "الف", ["grade"] = "a", ["balance"] = 100_000_000 }, "P-1");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "الف", ["grade"] = "b", ["balance"] = 250_000_000 }, "P-2");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "ب", ["grade"] = "a", ["balance"] = 900_000_000 }, "P-3");
        await OwnPermissions(form, theirs, (S.Clerk1, BuiltinLevels.FullControl.Id));
        Fresh();
        var dataset = FormDatasets.KeyOf("rpt-grade-pivot");
        var spec = new QuerySpec
        {
            Dataset = dataset, Chart = "pivot", Dimensions = [new() { Field = "name" }, new() { Field = "grade" }],
            Measures = [new() { Agg = "count" }, new() { Agg = "count", Field = "balance" }],
        };
        var r = await fx.Run(S.Clerk1, spec);
        Assert.True(r.Columns[1].Masked);
        // «ممتاز» is the one they read; the other two (one of them «ممتاز» too) are a mask
        var byGrade = r.Pivot!.Totals.Where(x => ReportQueryTests.By(x) == "d1").ToDictionary(x => x["d1Label"]!.ToString(), x => (N(x["m0"]), N(x["m1"])));
        Assert.Equal(new Dictionary<string, (decimal, decimal)> { ["ممتاز"] = (1, 1), ["••••••"] = (2, 2) }, byGrade);
        var byName = r.Pivot.Totals.Where(x => ReportQueryTests.By(x) == "d0").ToDictionary(x => x["d0"]!.ToString(), x => N(x["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["الف"] = 2, ["ب"] = 1 }, byName);
        var shown = System.Text.Json.JsonSerializer.Serialize(new { r.Rows, r.Pivot, r.Totals });
        Assert.DoesNotContain("\"b\"", shown);
        Assert.DoesNotContain("عادی", shown);
        await ReportQueryTests.SubtotalsAreTheQueriesByTheirGroupings(fx, S.Clerk1, spec, r);

        // a masked field is counted in a pivot, never summed, averaged or told apart
        foreach (var agg in new[] { "sum", "avg", "min", "max", "median", "count_distinct" })
        {
            var e = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() =>
                fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = spec.Dimensions, Measures = [new() { Agg = agg, Field = "balance" }] }));
            Assert.Equal(422, e.Status);
        }
    }

    private static readonly JsonObject TaggedSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام"},
          {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"x","label":"ایکس"},{"value":"y","label":"وای"}]},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"}]},
          {"type":"number","key":"amount","label":"مبلغ"}
        ]}
        """)!.AsObject();

    [DbFact]
    public async Task APivotByAListTotalsEachRecordOnceOverIt()
    {
        // a record with two tags is in both tags' rows; the totals over the tags (by branch, and the grand total) count it once
        var (form, _) = await NewForm("rpt-tagged", TaggedSchema, null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "یک", ["tags"] = new JsonArray("x"), ["branch"] = "a", ["amount"] = 10 }, "T-1");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "دو", ["tags"] = new JsonArray("x", "y"), ["branch"] = "a", ["amount"] = 20 }, "T-2");
        await Record(form, S.Submitter, S.UnitTehran, new JsonObject { ["name"] = "سه", ["tags"] = new JsonArray(), ["branch"] = "b", ["amount"] = 40 }, "T-3");
        Fresh();
        var spec = new QuerySpec
        {
            Dataset = FormDatasets.KeyOf("rpt-tagged"), Chart = "pivot", Dimensions = [new() { Field = "tags" }, new() { Field = "branch" }],
            Measures = [new() { Agg = "count" }, new() { Agg = "sum", Field = "amount" }],
        };
        var r = await fx.Run(S.Clerk1, spec);
        (decimal, decimal) Total(string by, string? value)
        {
            var t = r.Pivot!.Totals.Single(x => ReportQueryTests.By(x) == by && x[by]?.ToString() == value);
            return (N(t["m0"]), N(t["m1"]));
        }
        Assert.Equal((2m, 30m), Total("d1", "a")); // not 3 and 50: «دو» is one record, with two tags
        Assert.Equal((1m, 40m), Total("d1", "b"));
        Assert.Equal((2m, 30m), Total("d0", "x"));
        Assert.Equal((1m, 20m), Total("d0", "y"));
        Assert.Equal((1m, 40m), Total("d0", null));
        Assert.Equal((3m, 70m), (N(r.Totals!["m0"]), N(r.Totals["m1"])));
        await ReportQueryTests.SubtotalsAreTheQueriesByTheirGroupings(fx, S.Clerk1, spec, r);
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
        var admin = await fx.Client("rpt_admin");
        var sid = (await admin.PostJson($"/api/instances/{shared}/securable", new { }))["securableId"]!.GetValue<Guid>();
        Assert.Equal(0, await Count(S.TehranReader, "instances", OfProcess(p)));
        Assert.Equal(0, await Count(S.TehranReader, "activity", OfProcess(p)));
        Assert.Equal(0, await Listed("rpt_tehran", p));
        var reader = await fx.Client("rpt_tehran");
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
    public async Task MonitorRowFiltersReadCasesAsTheProcessModuleDoes()
    {
        // monitors of large loans only (a numeric case variable), and of cases closed in the last month (a case column)
        var (p, sec, v) = await InheritingProcess("rpt-amounts");
        var large = await fx.App.CreateUser("rpt_largeloans");
        var recent = await fx.App.CreateUser("rpt_recentcases");
        await Db.Exec("""
            update iam.securables set inherits = false, acl_id = id where id = @sec;
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter) values
              (gen_random_uuid(), @sec, 'user', @large, @monitor, '{"field":"amount","op":"gte","value":100000000}'::jsonb),
              (gen_random_uuid(), @sec, 'user', @recent, @monitor, '{"field":"endedAt","op":"withinLastDays","value":30}'::jsonb);
            """, new { sec, large, recent, monitor = BuiltinLevels.Monitor.Id });
        foreach (var (amount, n) in new[] { (90_000_000L, 1), (150_000_000L, 2), (1_000_000_000L, 3) })
        {
            var id = await Case(p, v, S.Submitter, $"AMT-{n}");
            await Db.Exec("update bpm.instances set variables = jsonb_build_object('amount', @amount), status = 'completed', ended_at = now() - make_interval(days => @age) where id = @id",
                new { id, amount, age = n * 20 });
        }
        // 90 million is less than 100 million (as text it is not)
        Assert.Equal(2, await Count(large, "instances", OfProcess(p)));
        Assert.Equal(await Listed("rpt_largeloans", p), await Count(large, "instances", OfProcess(p)));
        // closed 20 days ago: the case column, not a variable named «endedAt»
        Assert.Equal(1, await Count(recent, "instances", OfProcess(p)));
        Assert.Equal(await Listed("rpt_recentcases", p), await Count(recent, "instances", OfProcess(p)));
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

    [DbFact]
    public async Task AFormsCaseColumnsAreMaskedWhereItsReaderMayNotSeeTheCase()
    {
        // a process that follows the workspace's permissions: the analyst monitors its cases (design on the workspace), the Tehran
        // reader does not; the submitter takes part in the case they started
        var (process, _, version) = await InheritingProcess("rpt-case-columns");
        var theirs = await Case(process, version, S.Submitter, "CC-1");
        await Step(theirs, process, "open", S.Clerk2);
        var other = await Case(process, version, S.Clerk1, "CC-2");
        await Db.Exec("""
            update bpm.instances set status = 'completed', ended_at = started_at + interval '30 hours', due_at = started_at + interval '24 hours' where id = @other
            """, new { other });
        // a form the three of them read (the submitter their own records): a record saved in each case, and one without a case
        var (form, _) = await NewForm("rpt-case-columns", BranchSchema, null,
            (S.Analyst, BuiltinLevels.ReadLevel.Id, null), (S.TehranReader, BuiltinLevels.ReadLevel.Id, null), (S.Submitter, BuiltinLevels.Submit.Id, null));
        var first = await Record(form, S.Submitter, S.UnitTehran, Data("tehran", 10), "CR-1");
        var second = await Record(form, S.Submitter, S.UnitTehran, Data("tehran", 20), "CR-2");
        await Record(form, S.Submitter, S.UnitTehran, Data("isfahan", 30), "CR-3");
        await Db.Exec("update forms.records set process_instance_id = case when id = @first then @theirs else @other end where id in (@first, @second)",
            new { first, second, theirs, other });
        Fresh();
        // as the forms and process modules decide: each reads the three records; the analyst sees both cases, the submitter theirs, the
        // Tehran reader neither
        foreach (var name in new[] { "rpt_analyst", "rpt_tehran", "rpt_submitter" }) Assert.Equal(3, await Records(name, form));
        Assert.Equal((2L, 1L, 0L), (await Listed("rpt_analyst", process), await Listed("rpt_submitter", process), await Listed("rpt_tehran", process)));

        var dataset = FormDatasets.KeyOf("rpt-case-columns");
        string Status(string value) => SystemDatasets.InstanceStatus.First(o => o.Value == value).Label;
        const string mask = "••••••";
        var empty = ReportEngine.Empty;
        string[] columns = ["number", "caseNumber", "caseStatus", "caseStep", "caseOverdue", "caseStartedAt", "caseDurationHours", "caseSlaMet"];
        var listing = new QuerySpec { Dataset = dataset, Dimensions = [.. columns.Select(c => new DimensionSpec { Field = c })] };
        // record number → the labels of its case's number, status, steps and delay, and the values of its start, duration and timeliness
        async Task<Dictionary<string, (string[] Labels, string?[] Values)>> Listing(Guid who)
        {
            var result = await fx.Run(who, listing);
            Assert.True(result.Columns.Skip(1).All(c => !c.Masked));
            return result.Rows.ToDictionary(r => r["d0"]!.ToString(),
                r => (Enumerable.Range(1, 4).Select(i => r[$"d{i}Label"]!.ToString()).ToArray(), Enumerable.Range(5, 3).Select(i => r[$"d{i}"]?.ToString()).ToArray()));
        }
        var seen = await Listing(S.Analyst);
        Assert.Equal(["CC-1", Status("active"), "بررسی کارشناس", "خیر"], seen["CR-1"].Labels);
        Assert.Equal(["CC-2", Status("completed"), empty, "بله"], seen["CR-2"].Labels);
        Assert.Equal([30m, 0m], seen["CR-2"].Values.Skip(1).Select(v => decimal.Parse(v!, CultureInfo.InvariantCulture)));
        Assert.Equal(new string?[] { null, null }, seen["CR-1"].Values.Skip(1));
        Assert.All(seen["CR-3"].Labels, l => Assert.Equal(empty, l));
        Assert.All(seen["CR-3"].Values, v => Assert.Null(v));

        // the Tehran reader reads both records, not their cases: every case column is the mask there, nothing of it shows
        var reader = await fx.Run(S.TehranReader, listing);
        var masked = await Listing(S.TehranReader);
        foreach (var number in new[] { "CR-1", "CR-2" })
        {
            Assert.All(masked[number].Labels, l => Assert.Equal(mask, l));
            Assert.All(masked[number].Values, v => Assert.Equal(mask, v));
        }
        Assert.All(masked["CR-3"].Labels, l => Assert.Equal(empty, l)); // a record without a case has nothing to hide
        var json = System.Text.Json.JsonSerializer.Serialize(reader.Rows);
        foreach (var leak in new[] { "CC-1", "CC-2", "active", "completed", "بررسی کارشناس", Status("active"), Status("completed"), "\"30" })
            Assert.DoesNotContain(leak, json);
        Assert.True(reader.Columns.Skip(1).All(c => c.Withheld));
        // the submitter sees their case's columns and the mask on the other's
        var theirsOnly = await Listing(S.Submitter);
        Assert.Equal(seen["CR-1"].Labels, theirsOnly["CR-1"].Labels);
        Assert.All(theirsOnly["CR-2"].Labels, l => Assert.Equal(mask, l));
        // a system administrator sees every case: no column is withheld
        var all = await fx.Run(S.Admin, listing);
        Assert.True(all.Columns.All(c => !c.Withheld && !c.Masked));
        Assert.Equal("CC-2", all.Rows.Single(r => r["d0"]!.ToString() == "CR-2")["d1"]!.ToString());

        // grouped, counted, summed, filtered or bounded by a case column, a case no one may see counts as masked or as nothing
        async Task<Dictionary<string, decimal>> Groups(Guid who, string field, string? bucket = null) =>
            (await fx.Run(who, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = field, Bucket = bucket }], Measures = [new() { Agg = "count" }] }))
            .Rows.ToDictionary(r => r["d0Label"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { [Status("active")] = 1, [Status("completed")] = 1, [empty] = 1 }, await Groups(S.Analyst, "caseStatus"));
        Assert.Equal(new Dictionary<string, decimal> { [mask] = 2, [empty] = 1 }, await Groups(S.TehranReader, "caseStatus"));
        Assert.Equal(new Dictionary<string, decimal> { [Status("active")] = 1, [mask] = 1, [empty] = 1 }, await Groups(S.Submitter, "caseStatus"));
        Assert.Equal(new Dictionary<string, decimal> { ["بررسی کارشناس"] = 1, [mask] = 1, [empty] = 1 }, await Groups(S.Submitter, "caseStep"));
        // a day of the case's start is part of its value: the reader's days are masks
        Assert.Equal(new Dictionary<string, decimal> { [mask] = 2, [empty] = 1 }, await Groups(S.TehranReader, "caseStartedAt", "day"));
        Assert.Equal([2m, 1m], (await Groups(S.Analyst, "caseStartedAt", "day")).Values);
        Assert.Equal([1m, 1m, 1m], (await Groups(S.Submitter, "caseStartedAt", "day")).Values);
        async Task<(decimal Overdue, decimal? Hours, decimal Completed, decimal Started)> Figures(Guid who)
        {
            Fresh();
            var row = (await fx.Run(who, new QuerySpec
            {
                Dataset = dataset,
                Measures =
                [
                    new() { Agg = "count", Field = "caseOverdue" }, new() { Agg = "avg", Field = "caseDurationHours" },
                    new() { Agg = "count", Filter = JsonNode.Parse("""{"field":"caseStatus","op":"eq","value":"completed"}""") },
                ],
            })).Rows[0];
            var started = await fx.Run(who, new QuerySpec
            {
                Dataset = dataset, Measures = [new() { Agg = "count" }], TimeRange = new TimeRangeSpec { Field = "caseStartedAt", Preset = "last_n", Last = 30, Unit = "day" },
            });
            return (N(row["m0"]), ReportEngine.Num(row["m1"]), N(row["m2"]), N(started.Rows[0]["m0"]));
        }
        Assert.Equal((1m, (decimal?)30m, 1m, 2m), await Figures(S.Analyst));
        Assert.Equal((0m, (decimal?)null, 0m, 0m), await Figures(S.TehranReader));
        Assert.Equal((0m, (decimal?)null, 0m, 1m), await Figures(S.Submitter));
        Assert.Equal(0, await Count(S.TehranReader, dataset, """{"field":"caseStatus","op":"eq","value":"completed"}"""));
        Assert.Equal(1, await Count(S.Submitter, dataset, """{"field":"caseStatus","op":"in","value":["active","completed"]}"""));

        // the rows behind a group of a case column are the report's own list (the records list knows no case column), and an Excel
        // file of the reader's listing is as masked as their screen
        var client = await fx.Client("rpt_tehran");
        // the catalogue offers them as the form's fields, in Persian
        var offered = (await client.GetJson("/api/reports/catalog"))["datasets"]!.AsArray().Single(d => d!["key"]!.ToString() == dataset)!["fields"]!.AsArray();
        Assert.Equal(["شمارهٔ پرونده", "وضعیت پرونده", "مرحلهٔ جاری پرونده", "شروع پرونده", "پایان پرونده", "مدت پرونده", "تأخیر پرونده", "وضعیت موعد پرونده",
            "پایان به‌موقع پرونده"], offered.Where(f => f!["key"]!.ToString().StartsWith("case", StringComparison.Ordinal)).Select(f => f!["label"]!.ToString()));
        var drill = await client.PostJson("/api/reports/drill-through", new
        {
            spec = new { dataset, measures = new[] { new { agg = "count" } }, filters = new { field = "caseStatus", op = "eq", value = "active" } },
        });
        Assert.Equal(DrillService.List, drill["target"]!.ToString());
        // a filter offers the values the viewer reads, never the mask
        var steps = $"/api/reports/values?dataset={Uri.EscapeDataString(dataset)}&field=caseStep";
        Assert.Empty((await client.GetJson(steps)).AsArray());
        Assert.Equal(["بررسی کارشناس"], (await (await fx.Client("rpt_submitter")).GetJson(steps)).AsArray().Select(v => v!["value"]!.ToString()));
        var xlsx = await client.PostAsJsonAsync("/api/reports/export", new { spec = listing.ToJson(), title = "پرونده‌های درخواست‌ها" });
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        using var wb = new XLWorkbook(await xlsx.Content.ReadAsStreamAsync());
        var cells = wb.Worksheets.First().CellsUsed().Select(c => c.GetString()).ToList();
        Assert.Contains(mask, cells);
        foreach (var leak in new[] { "CC-1", "CC-2", "بررسی کارشناس", Status("active"), Status("completed") })
            Assert.DoesNotContain(cells, c => c.Contains(leak, StringComparison.Ordinal));
    }

    private static readonly JsonObject CustomerSchema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"name","label":"نام مشتری"},
          {"type":"date","key":"birthDate","label":"تاریخ تولد","sensitive":true},
          {"type":"checkbox","key":"bouncedCheque","label":"سابقهٔ چک برگشتی","sensitive":true},
          {"type":"select","key":"segment","label":"بخش","options":[{"value":"retail","label":"خرد"},{"value":"corporate","label":"شرکتی"}]}
        ]}
        """)!.AsObject();

    /// <summary>Customers with a sensitive birth date and a sensitive yes/no flag; Clerk1 reads them without «دیدن داده‌های حساس».</summary>
    private async Task<string> Customers(string key)
    {
        var (form, _) = await NewForm(key, CustomerSchema, null, (S.Clerk1, BuiltinLevels.ReadLevel.Id, null));
        await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["name"] = "الف", ["birthDate"] = "1986-07-03", ["bouncedCheque"] = true, ["segment"] = "retail" }, "C-1");
        await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["name"] = "ب", ["birthDate"] = "1990-01-21", ["bouncedCheque"] = false, ["segment"] = "retail" }, "C-2");
        await Record(form, S.Manager, S.UnitTehran, new JsonObject { ["name"] = "ج", ["segment"] = "corporate" }, "C-3");
        Fresh();
        return FormDatasets.KeyOf(key);
    }

    [DbFact]
    public async Task MaskedDatesRevealNoValueThroughBucketsOrTimeRanges()
    {
        var dataset = await Customers("rpt-birth");
        var byDay = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "birthDate", Bucket = "day" }] };
        var e = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, byDay));
        Assert.Equal(422, e.Status);
        Assert.Contains("محرمانه", string.Join(" ", e.Errors!.Values.SelectMany(x => x)));
        var range = new QuerySpec
        {
            Dataset = dataset, Dimensions = [new() { Field = "number" }], Measures = [new() { Agg = "count" }],
            TimeRange = new TimeRangeSpec { Field = "birthDate", Preset = "custom", From = "1365/01/01", To = "1366/01/01" },
        };
        Assert.Equal(422, (await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => fx.Run(S.Clerk1, range))).Status);

        // listed, the date stays masked; the catalogue offers no buckets for it
        var listed = await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }, new() { Field = "birthDate" }] });
        Assert.All(listed.Rows.Where(r => r["d1"] is not null), r => Assert.Equal("••••••", r["d1"]!.ToString()));
        var clerk1 = await fx.Client("rpt_clerk1");
        var birth = (await clerk1.GetJson("/api/reports/catalog"))["datasets"]!.AsArray().Single(d => d!["key"]!.ToString() == dataset)!["fields"]!.AsArray()
            .Single(f => f!["key"]!.ToString() == "birthDate")!;
        Assert.True(birth["masked"]!.GetValue<bool>());
        Assert.Empty(birth["buckets"]!.AsArray());

        // the masked column never carries a bucket even when compiled directly
        var (ds, scope) = await fx.Engine.Resolve(fx.Engine.Context(ReportSeed.Who(S.Clerk1)), dataset);
        var q = QueryCompiler.Compile(ds, byDay, scope, new Raval.Core.Conditions.ConditionContext(), null, 100);
        Assert.Contains("rpt.mask(", q.Sql);
        Assert.Null(q.Columns[1].Bucket);

        // people who may see sensitive data still bucket and filter by it
        var admin = await fx.Run(S.Admin, byDay);
        Assert.Contains(admin.Rows, r => r["d1"]?.ToString() == "1365-04-12");
        Assert.Equal(1, N((await fx.Run(S.Admin, range)).Totals!["m0"]));
    }

    [DbFact]
    public async Task ATimeRangeOnASensitiveDateKeepsTheNarrativeFromTheModel()
    {
        // a time range on a sensitive date decides which records count, as a filter on it does: no fact of the report (counts,
        // period, title) goes to a model, even for someone who reads the date
        var dataset = await Customers("rpt-birth-narrative");
        var admin = await fx.Client("rpt_admin");
        var dims = new[] { new { field = "segment" } };
        var measures = new[] { new { agg = "count" } };
        var modelCalls = fx.App.Ai.Requests.Count;
        var asFilter = new { dataset, dimensions = dims, measures, filters = JsonNode.Parse("""{"field":"birthDate","op":"between","value":["1986-01-01","1986-12-31"]}""") };
        var asRange = new { dataset, dimensions = dims, measures, timeRange = new { field = "birthDate", from = "1986-01-01", to = "1986-12-31" } };
        foreach (var spec in new object[] { asFilter, asRange })
        {
            var narrative = await admin.PostJson("/api/reports/narrative", new { spec });
            Assert.NotEmpty(narrative["facts"]!.AsArray());
            Assert.False(narrative["polished"]!.GetValue<bool>());
            Assert.Contains("محرمانه", narrative["note"]!.ToString());
        }
        Assert.Equal(modelCalls, fx.App.Ai.Requests.Count);

        // a range on the time of registration is no sensitive value: the narrative is polished as usual
        await admin.PostJson("/api/reports/narrative", new { spec = new { dataset, dimensions = dims, measures, timeRange = new { preset = "last_12_months" } } });
        Assert.Equal(modelCalls + 1, fx.App.Ai.Requests.Count);
    }

    [DbFact]
    public async Task AMeasuresConditionOnASensitiveFieldKeepsTheNarrativeFromTheModel()
    {
        // a measure's own condition decides which records it counts, as a filter does: on a sensitive field (also deep in the
        // condition, or of the second measure only), no fact or title of the report goes to a model
        var dataset = await Customers("rpt-birth-measure-narrative");
        var admin = await fx.Client("rpt_admin");
        var dims = new[] { new { field = "segment" } };
        var born1986 = JsonNode.Parse("""{"field":"birthDate","op":"between","value":["1986-01-01","1986-12-31"]}""");
        var retail = JsonNode.Parse("""{"field":"segment","op":"eq","value":"retail"}""");
        var modelCalls = fx.App.Ai.Requests.Count;
        foreach (var measures in new[]
                 {
                     new object[] { new { agg = "count", filter = born1986 } },
                     [new { agg = "count" }, new { agg = "count", filter = JsonNode.Parse($$"""{"any":[{{retail!.ToJsonString()}},{"not":{{born1986!.ToJsonString()}}}]}""") }],
                 })
        {
            var narrative = await admin.PostJson("/api/reports/narrative", new { spec = new { dataset, dimensions = dims, measures } });
            Assert.NotEmpty(narrative["facts"]!.AsArray());
            Assert.False(narrative["polished"]!.GetValue<bool>());
            Assert.Contains("محرمانه", narrative["note"]!.ToString());
        }
        Assert.Equal(modelCalls, fx.App.Ai.Requests.Count);

        // a measure's condition on a field that is no secret: polished as usual
        await admin.PostJson("/api/reports/narrative", new { spec = new { dataset, dimensions = dims, measures = new[] { new { agg = "count", filter = retail } } } });
        Assert.Equal(modelCalls + 1, fx.App.Ai.Requests.Count);
    }

    [DbFact]
    public async Task CountingAMaskedYesNoFieldRevealsOnlyWhetherItIsFilled()
    {
        var dataset = await Customers("rpt-cheque");
        var perRecord = new QuerySpec { Dataset = dataset, Dimensions = [new() { Field = "number" }], Measures = [new() { Agg = "count", Field = "bouncedCheque" }] };
        var masked = (await fx.Run(S.Clerk1, perRecord)).Rows.ToDictionary(r => r["d0"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["C-1"] = 1, ["C-2"] = 1, ["C-3"] = 0 }, masked);
        var total = await fx.Run(S.Clerk1, new QuerySpec { Dataset = dataset, Measures = [new() { Agg = "count", Field = "bouncedCheque" }] });
        Assert.Equal(2, N(total.Rows[0]["m0"]));
        Assert.DoesNotContain("«سابقهٔ چک برگشتی»", total.Columns[0].Label); // not «the number of yes»

        // unmasked, the count of a yes/no field is the number of «yes»
        var plain = (await fx.Run(S.Admin, perRecord)).Rows.ToDictionary(r => r["d0"]!.ToString(), r => N(r["m0"]));
        Assert.Equal(new Dictionary<string, decimal> { ["C-1"] = 1, ["C-2"] = 0, ["C-3"] = 0 }, plain);
    }

    private async Task<JsonObject> RunSchedule(string scheduleId)
    {
        using var scope = fx.App.Services.CreateScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<ScheduleRunJob>().Handle(new Raval.Core.Jobs.JobContext
        {
            Id = Guid.NewGuid(), Kind = ScheduleRunJob.KindName, Lane = Raval.Core.Jobs.Lanes.Reports, Payload = new JsonObject { ["scheduleId"] = scheduleId },
            Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
        return outcome.Result!.AsObject();
    }

    private Task<long> Deliveries(Guid user) =>
        Db.Scalar<long>("select count(*) from core.notifications where user_id = @user and kind = 'report.scheduled'", new { user });

    [DbFact]
    public async Task ScheduledDeliveriesAreExportsAndNeedTheExportRight()
    {
        // view-only people («مشاهده بدون دریافت و خروجی»): one on the report and its data, one only on the data
        var viewOnly = await fx.App.CreateUser("rpt_viewonly", orgUnitId: S.UnitTehran);
        var noDataExport = await fx.App.CreateUser("rpt_noexport", orgUnitId: S.UnitTehran);
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values
              (gen_random_uuid(), @ws, 'user', @viewOnly, @vo), (gen_random_uuid(), @form, 'user', @viewOnly, @vo),
              (gen_random_uuid(), @ws, 'user', @noDataExport, @read), (gen_random_uuid(), @form, 'user', @noDataExport, @vo)
            """, new { ws = S.WorkspaceSec, form = S.FormSec, viewOnly, noDataExport, vo = BuiltinLevels.ViewOnly.Id, read = BuiltinLevels.ReadLevel.Id });
        Fresh();
        var analyst = await fx.Client("rpt_analyst");
        var report = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها برای ارسال",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        // interactively, neither may export
        var vo = await fx.Client("rpt_viewonly");
        Assert.Equal(HttpStatusCode.Forbidden, (await vo.GetAsync($"/api/reports/{report}/export")).StatusCode);
        var nde = await fx.Client("rpt_noexport");
        Assert.Equal(HttpStatusCode.Forbidden, (await nde.GetAsync($"/api/reports/{report}/export")).StatusCode);

        var recipients = new object[] { new { type = "user", id = S.TehranReader }, new { type = "user", id = viewOnly }, new { type = "user", id = noDataExport } };
        var schedule = (await analyst.PostJson($"/api/reports/{report}/schedules", new { schedule = new { every = "day", at = "07:30" }, recipients }))["id"]!.ToString();
        var result = await RunSchedule(schedule);
        Assert.Equal(1, result["sent"]!.GetValue<int>());
        Assert.Equal(2, result["skipped"]!.GetValue<int>());
        Assert.Equal(1, await Deliveries(S.TehranReader));
        Assert.Equal(0, await Deliveries(viewOnly));
        Assert.Equal(0, await Deliveries(noDataExport));
        // every delivered file is an audited export
        Assert.Equal(1, await Db.Scalar<long>("select count(*) from core.audit_log where action = 'report.exported' and object_id = @report and actor_id = @user",
            new { report, user = S.TehranReader }));

        // dashboards alike: the export right on the dashboard, and only sheets whose data may be exported
        var dashboard = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد ارسالی", layout = new object[] { new { type = "report", reportId = report, span = 24 } },
        }))["id"]!.ToString();
        var dschedule = (await analyst.PostJson($"/api/dashboards/{dashboard}/schedules", new { schedule = new { every = "day", at = "07:30" }, recipients }))["id"]!.ToString();
        var dresult = await RunSchedule(dschedule);
        Assert.Equal(1, dresult["sent"]!.GetValue<int>());
        Assert.Equal(2, dresult["skipped"]!.GetValue<int>());
        Assert.Equal(0, await Deliveries(viewOnly));
        Assert.Equal(0, await Deliveries(noDataExport));
        Assert.Equal(1, await Db.Scalar<long>("select count(*) from core.audit_log where action = 'dashboard.exported' and object_id = @dashboard and actor_id = @user",
            new { dashboard, user = S.TehranReader }));
    }

    [DbFact]
    public async Task PrintsAndImagesNeedTheExportRightAndAreAudited()
    {
        // as for Excel: a view-only person on the report and its data, one view-only only on the data, the Tehran reader with both
        var viewOnly = await fx.App.CreateUser("rpt_noprint", orgUnitId: S.UnitTehran);
        var noDataExport = await fx.App.CreateUser("rpt_noprint_data", orgUnitId: S.UnitTehran);
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values
              (gen_random_uuid(), @ws, 'user', @viewOnly, @vo), (gen_random_uuid(), @form, 'user', @viewOnly, @vo),
              (gen_random_uuid(), @ws, 'user', @noDataExport, @read), (gen_random_uuid(), @form, 'user', @noDataExport, @vo)
            """, new { ws = S.WorkspaceSec, form = S.FormSec, viewOnly, noDataExport, vo = BuiltinLevels.ViewOnly.Id, read = BuiltinLevels.ReadLevel.Id });
        Fresh();
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } };
        var report = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌ها برای چاپ", spec }))["id"]!.ToString();
        var dashboard = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد چاپی", layout = new object[] { new { id = "w1", type = "report", reportId = report, span = 24 } },
        }))["id"]!.ToString();
        var reader = await fx.Client("rpt_tehran");
        var vo = await fx.Client("rpt_noprint");
        var nde = await fx.Client("rpt_noprint_data");
        static bool May(JsonNode n) => n["canExport"]!.GetValue<bool>();

        // every output says whether it may leave the screen, by the rule of its Excel file
        Assert.True(May(await reader.PostJson($"/api/reports/{report}/run", new { })));
        Assert.False(May(await vo.PostJson($"/api/reports/{report}/run", new { })));
        Assert.False(May(await nde.PostJson($"/api/reports/{report}/run", new { })));
        Assert.True(May(await reader.PostJson("/api/reports/query", new { spec })));
        Assert.False(May(await vo.PostJson("/api/reports/query", new { spec })));
        Assert.False(May(await nde.PostJson("/api/reports/query", new { spec })));
        Assert.True(May(await reader.PostJson("/api/reports/nl", new { question = "تعداد وام‌ها به تفکیک شعبه", ai = false })));
        Assert.False(May(await vo.PostJson("/api/reports/nl", new { question = "تعداد وام‌ها به تفکیک شعبه", ai = false })));
        var readerDash = await reader.PostJson($"/api/dashboards/{dashboard}/run", new { });
        Assert.True(May(readerDash) && May(readerDash["widgets"]![0]!["output"]!));
        var voDash = await vo.PostJson($"/api/dashboards/{dashboard}/run", new { });
        Assert.False(May(voDash) || May(voDash["widgets"]![0]!["output"]!));
        // the dashboard may be exported (its own right), its widget's data may not
        var ndeDash = await nde.PostJson($"/api/dashboards/{dashboard}/run", new { });
        Assert.True(May(ndeDash));
        Assert.False(May(ndeDash["widgets"]![0]!["output"]!));

        // the browser prints or saves an image only once the server has allowed and audited it
        Task<HttpResponseMessage> Printed(HttpClient c, string path, object body) => c.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.OK, (await Printed(reader, $"/api/reports/{report}/printed", new { format = "print" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Printed(reader, "/api/reports/printed", new { spec, title = "پرسش من", format = "png" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Printed(reader, $"/api/dashboards/{dashboard}/printed", new { format = "print" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Printed(reader, $"/api/dashboards/{dashboard}/printed", new { format = "png", widgetId = "w1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Printed(nde, $"/api/dashboards/{dashboard}/printed", new { format = "print" })).StatusCode);
        // the whole dashboard's image, as its print: the dashboard's own right (a widget whose data may not leave is its notice)
        Assert.Equal(HttpStatusCode.OK, (await Printed(nde, $"/api/dashboards/{dashboard}/printed", new { format = "png" })).StatusCode);
        foreach (var (c, path, body) in new (HttpClient, string, object)[]
                 {
                     (vo, $"/api/reports/{report}/printed", new { format = "print" }), (nde, $"/api/reports/{report}/printed", new { format = "png" }),
                     (vo, "/api/reports/printed", new { spec, format = "print" }), (nde, "/api/reports/printed", new { spec, format = "png" }),
                     (vo, $"/api/dashboards/{dashboard}/printed", new { format = "print" }), (nde, $"/api/dashboards/{dashboard}/printed", new { format = "png", widgetId = "w1" }),
                     (vo, $"/api/dashboards/{dashboard}/printed", new { format = "png" }),
                 })
        {
            var refused = await Printed(c, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("خروجی و چاپ", await refused.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Printed(reader, $"/api/reports/{report}/printed", new { format = "docx" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Printed(reader, $"/api/dashboards/{dashboard}/printed", new { format = "png", widgetId = "nope" })).StatusCode);

        var rows = (await Db.Query<(string Action, string ObjectType, string ObjectId, Guid ActorId, string Details)>("""
            select action, object_type, object_id, actor_id, details::text from core.audit_log
            where action in ('report.printed', 'dashboard.printed') and actor_id = any(@people) order by id
            """, new { people = new[] { S.TehranReader, viewOnly, noDataExport } })).ToList();
        Assert.Equal(6, rows.Count); // the allowed ones only
        Assert.Equal(("report.printed", "report", report, S.TehranReader), (rows[0].Action, rows[0].ObjectType, rows[0].ObjectId, rows[0].ActorId));
        Assert.Contains("\"print\"", rows[0].Details);
        Assert.Equal(("report.printed", "dataset", ReportSeed.Dataset), (rows[1].Action, rows[1].ObjectType, rows[1].ObjectId));
        Assert.Contains("پرسش من", rows[1].Details);
        Assert.Contains("\"png\"", rows[1].Details);
        Assert.Equal(("dashboard.printed", "dashboard", dashboard), (rows[2].Action, rows[2].ObjectType, rows[2].ObjectId));
        Assert.Contains("w1", rows[3].Details);
        Assert.Equal(noDataExport, rows[4].ActorId);
        Assert.Equal(("dashboard.printed", noDataExport), (rows[5].Action, rows[5].ActorId));
        Assert.Contains("\"png\"", rows[5].Details);
        Assert.DoesNotContain("w1", rows[5].Details);
    }

    private async Task GenerateInsights()
    {
        using var scope = fx.App.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Raval.Modules.Analytics.InsightsJob>().Handle(new Raval.Core.Jobs.JobContext
        {
            Id = Guid.NewGuid(), Kind = Raval.Modules.Analytics.InsightsJob.KindName, Lane = Raval.Core.Jobs.Lanes.Reports, Payload = new JsonObject { ["force"] = true },
            Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
    }

    private async Task<List<JsonNode>> Insights(string username, string kind) =>
        (await (await fx.Client(username)).GetJson($"/api/analytics/insights?kind={kind}&limit=200")).AsArray().Select(x => x!).ToList();

    [DbFact]
    public async Task InsightsCountOnlyWhatTheirReadersSee()
    {
        // a form whose staff read only their own records; yesterday a burst of records, some of them with unique permissions
        var contribute = BuiltinLevels.ContributeLevel.Id;
        var (form, _) = await NewForm("rpt-complaint", BranchSchema, JsonNode.Parse("""{"itemLevel":{"read":"own"}}""")!.AsObject(),
            (S.Clerk1, contribute, null), (S.Clerk2, contribute, null), (S.Manager, BuiltinLevels.Design.Id, null));
        var today = Periods.Utc(Periods.LocalToday(DateTime.UtcNow));
        await Db.Exec("""
            insert into forms.records (id, form_id, form_version, number, data, status, owner_id, created_by, created_at, updated_at)
            select gen_random_uuid(), @form, 1, 'D-' || d, '{"branch":"tehran"}'::jsonb, 'submitted', @clerk1, @clerk1, @today - make_interval(days => d) + interval '12 hours', now()
            from generate_series(2, 61) d;
            insert into forms.records (id, form_id, form_version, number, data, status, owner_id, created_by, created_at, updated_at)
            select gen_random_uuid(), @form, 1, 'Y-' || n, '{"branch":"isfahan"}'::jsonb, 'submitted', @clerk2, @clerk2, @today - interval '12 hours', now()
            from generate_series(1, 30) n;
            -- ten of yesterday's records carry their own permissions (only the manager reads them)
            with picked as (select id from forms.records where form_id = @form and number like 'Y-%' order by number limit 10),
                 sec as (insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, title)
                         select p.id, 'record', @formSec, p.id, false, @ws, 'r' from picked p returning id)
            update forms.records r set securable_id = r.id from sec where sec.id = r.id;
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            select gen_random_uuid(), r.id, 'user', @manager, @level from forms.records r where r.form_id = @form and r.securable_id is not null;
            """, new { form, today, clerk1 = S.Clerk1, clerk2 = S.Clerk2, manager = S.Manager, level = BuiltinLevels.ReadLevel.Id,
                   formSec = await Db.Scalar<Guid>("select securable_id from forms.forms where id = @form", new { form }), ws = S.Workspace });
        Fresh();
        await GenerateInsights();
        var dataset = FormDatasets.KeyOf("rpt-complaint");
        bool Of(JsonNode i) => i["scope"]?["dataset"]?.ToString() == dataset;

        // the burst is counted over the records every reader of the whole form sees: not the ten with their own permissions
        var forManager = (await Insights("rpt_manager", "anomaly")).Where(Of).ToList();
        var burst = Assert.Single(forManager);
        Assert.Equal(20, burst["data"]!["value"]!.GetValue<double>());
        // staff who read only their own records do not get the form-wide numbers
        Assert.DoesNotContain(await Insights("rpt_clerk2", "anomaly"), Of);
        Assert.DoesNotContain(await Insights("rpt_clerk1", "anomaly"), Of);
    }

    [DbFact]
    public async Task AnAnomalyInsightAPersianServerWroteIsReplacedAfterTheUpgrade()
    {
        // a form whose records burst yesterday: the daily job finds the unusual day
        var (form, _) = await NewForm("rpt-upgrade", BranchSchema, null, (S.Manager, BuiltinLevels.Design.Id, null));
        var today = Periods.Utc(Periods.LocalToday(DateTime.UtcNow));
        await Db.Exec("""
            insert into forms.records (id, form_id, form_version, number, data, status, owner_id, created_by, created_at, updated_at)
            select gen_random_uuid(), @form, 1, 'U-' || d, '{"branch":"tehran"}'::jsonb, 'submitted', @owner, @owner, @today - make_interval(days => d) + interval '12 hours', now()
            from generate_series(2, 61) d;
            insert into forms.records (id, form_id, form_version, number, data, status, owner_id, created_by, created_at, updated_at)
            select gen_random_uuid(), @form, 1, 'B-' || n, '{"branch":"tehran"}'::jsonb, 'submitted', @owner, @owner, @today - interval '12 hours', now()
            from generate_series(1, 30) n;
            """, new { form, today, owner = S.Manager });
        Fresh();
        await GenerateInsights();
        var dataset = FormDatasets.KeyOf("rpt-upgrade");
        async Task<List<string>> Open() => [.. await Db.Query<string>(
            "select fingerprint from rpt.insights where kind = 'anomaly' and dismissed_at is null and scope->>'dataset' = @dataset", new { dataset })];
        var fingerprint = Assert.Single(await Open());
        Assert.Matches(@":20\d{6}$", fingerprint); // the Gregorian day

        // the same insight as a server whose account was set to Persian wrote it before raval.exe pinned the invariant
        // culture: "yyyyMMdd" in fa-IR's Persian calendar
        var day = DateTime.ParseExact(fingerprint[^8..], "yyyyMMdd", CultureInfo.InvariantCulture);
        var pc = new PersianCalendar();
        var persian = $"{fingerprint[..^8]}{pc.GetYear(day):0000}{pc.GetMonth(day):00}{pc.GetDayOfMonth(day):00}";
        await Db.Exec("update rpt.insights set fingerprint = @persian where fingerprint = @fingerprint", new { persian, fingerprint });

        // the upgrade's migration (the database here was migrated before the row was written), then the new version's
        // first daily run replaces the insight: one, not the old one beside the new
        var upgrade = Migrator.Embedded().Single(m => m.Name == "0404_insights_gregorian_fingerprints.sql");
        await Db.Exec(upgrade.Sql);
        Assert.Equal([fingerprint], await Open());
        await GenerateInsights();
        Assert.Equal([fingerprint], await Open());
        await Db.Exec(upgrade.Sql); // once more: nothing left to change
        Assert.Equal([fingerprint], await Open());
    }

    [DbFact]
    public async Task SlaRiskInsightCountsEveryOpenTask()
    {
        // 2,000 long-running tasks well within their time, then 700 newer ones already past due; and a case with its own
        // permissions (not every monitor's) holding 100 more overdue tasks
        var (p, psec, v) = await InheritingProcess("rpt-sla");
        var open = await Case(p, v, S.Submitter, "SLA-1");
        var restricted = await Case(p, v, S.Submitter, "SLA-2");
        await Db.Exec("""
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, status, created_at, due_at)
            select gen_random_uuid(), @open, @p, 'review', 'بررسی کارشناس', 'open', now() - interval '10 days' - make_interval(mins => n), now() + interval '30 days'
            from generate_series(1, 2000) n;
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, status, created_at, due_at)
            select gen_random_uuid(), @open, @p, 'review', 'بررسی کارشناس', 'open', now() - interval '1 hour', now() - interval '10 minutes'
            from generate_series(1, 700) n;
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, status, created_at, due_at)
            select gen_random_uuid(), @restricted, @p, 'review', 'بررسی کارشناس', 'open', now() - interval '1 hour', now() - interval '10 minutes'
            from generate_series(1, 100) n;
            insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, title) values (@restricted, 'instance', @psec, @restricted, false, @ws, 'r');
            update bpm.instances set securable_id = @restricted where id = @restricted;
            """, new { open, restricted, p, psec, ws = S.Workspace });
        Fresh();
        await GenerateInsights();

        var sla = Assert.Single(await Insights("rpt_analyst", "sla_risk"), i => i["scope"]?["processId"]?.ToString() == p.ToString());
        Assert.Equal(700, sla["data"]!["breached"]!.GetValue<int>());
        Assert.Equal(2700, sla["data"]!["open"]!.GetValue<int>());
        Assert.StartsWith("۷۰۰ کار از موعد گذشته", sla["body"]!.ToString());
    }

    /// <summary>Documents of a library the documents module lists for the person (GET /api/documents).</summary>
    private async Task<long> Documents(string username, Guid library) =>
        (await (await fx.Client(username)).GetJson($"/api/documents?libraryId={library}&recursive=true&pageSize=100"))["total"]!.GetValue<long>();

    private static string OfLibrary(Guid library) => $$"""{"field":"library","op":"eq","value":"{{library}}"}""";

    [DbFact]
    public async Task DocumentsUnderAnOpenedSecurableKeepTheLibrarysRules()
    {
        var readerId = await fx.App.CreateUser("rpt_docreader");
        var authorId = await fx.App.CreateUser("rpt_docauthor");
        var ownerOnlyId = await fx.App.CreateUser("rpt_docowner");
        var admin = await fx.Client("rpt_admin");
        var author = await fx.Client("rpt_docauthor");
        var ws = await DocsApi.Workspace(admin, "rptdocs");

        // drafts: readers see published documents only
        var lib = await DocsApi.Library(admin, ws, "rpt-drafts", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(admin, libSec, readerId, DocsApi.Read);
        await DocsApi.Grant(admin, libSec, authorId, DocsApi.Contribute);
        await DocsApi.UploadId(admin, lib, "بخشنامهٔ منتشرشده.txt", "متن منتشرشده", query: "&publish=true");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "محرمانه" }))["id"]!.GetValue<Guid>();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"]!.GetValue<Guid>();
        await DocsApi.UploadId(author, lib, "پیش‌نویس تعدیل نیرو.txt", "پیش‌نویس محرمانه", folder);
        Assert.Equal(1, await Documents("rpt_docreader", lib));
        Assert.Equal(1, await Count(readerId, "documents", OfLibrary(lib)));
        Assert.Equal(2, await Count(authorId, "documents", OfLibrary(lib)));
        Assert.Equal(await Documents("rpt_docauthor", lib), await Count(authorId, "documents", OfLibrary(lib)));

        // the folder's permissions broken with a copy: a never-published draft is still only its author's and editors'
        await admin.PostJson($"/api/securables/{folderSec}/inheritance", new { action = "break", copy = true });
        Assert.Equal(1, await Count(readerId, "documents", OfLibrary(lib)));
        Assert.Equal(await Documents("rpt_docreader", lib), await Count(readerId, "documents", OfLibrary(lib)));
        Assert.Equal(await Documents("rpt_docauthor", lib), await Count(authorId, "documents", OfLibrary(lib)));

        // row filters: a reader of their own documents only, even once a document's permissions panel was opened
        var lib2 = await DocsApi.Library(admin, ws, "rpt-own-docs");
        var lib2Sec = (await admin.GetJson($"/api/libraries/{lib2}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(admin, lib2Sec, ownerOnlyId, DocsApi.Read, rowFilter: JsonNode.Parse("""{"field":"createdBy","op":"isMe"}"""));
        var doc = await DocsApi.UploadId(admin, lib2, "گزارش مدیریت.txt", "متن");
        Assert.Equal(0, await Count(ownerOnlyId, "documents", OfLibrary(lib2)));
        await admin.PostJson($"/api/documents/{doc}/securable", new { });
        Assert.Equal(0, await Count(ownerOnlyId, "documents", OfLibrary(lib2)));
        Assert.Equal(await Documents("rpt_docowner", lib2), await Count(ownerOnlyId, "documents", OfLibrary(lib2)));
        Assert.Equal(1, await Count(S.Admin, "documents", OfLibrary(lib2)));
    }

    /// <summary>A question names a library only when the person's library list shows it: the name of one they may not open
    /// is not recognised (asking cannot tell whether it exists), their own library filters the report.</summary>
    [DbFact]
    public async Task AQuestionRecognisesOnlyTheLibrariesThePersonSees()
    {
        var readerId = await fx.App.CreateUser("rpt_nlreader");
        var admin = await fx.Client("rpt_admin");
        var ws = await DocsApi.Workspace(admin, "rptnl");
        async Task<Guid> Library(string key, string name) =>
            (await admin.PostJson("/api/libraries", new { workspaceId = ws, key, name }))["id"]!.GetValue<Guid>();
        var open = await Library("rpt-nl-contracts", "قراردادهای جاری");
        var closed = await Library("rpt-nl-inspections", "پرونده‌های بازرسی");
        var purged = await Library("rpt-nl-purged", "بایگانی پاک‌شده");
        var openSec = (await admin.GetJson($"/api/libraries/{open}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(admin, openSec, readerId, DocsApi.Read);
        await DocsApi.UploadId(admin, open, "قرارداد.txt", "متن", query: "&publish=true");
        await DocsApi.UploadId(admin, closed, "گزارش بازرسی.txt", "متن", query: "&publish=true");
        NlService.ForgetDirectory();
        static List<string?> Libraries(JsonNode answer) => answer["spec"]?["filters"]?["all"] is JsonArray filters
            ? filters.Where(f => f?["field"]?.GetValue<string>() == "library").Select(f => f!["value"]?.ToString()).ToList() : [];

        var reader = await fx.Client("rpt_nlreader");
        var mine = await reader.PostJson("/api/reports/nl", new { question = "تعداد اسناد قراردادهای جاری", dataset = "documents", ai = false });
        Assert.True(mine["ok"]!.GetValue<bool>(), mine.ToJsonString());
        Assert.Equal([open.ToString()], Libraries(mine));
        var theirs = await reader.PostJson("/api/reports/nl", new { question = "تعداد اسناد پرونده‌های بازرسی", dataset = "documents", ai = false });
        Assert.Empty(Libraries(theirs));
        Assert.DoesNotContain(closed.ToString(), theirs.ToJsonString());
        // the administrator, who sees the library, is answered about it
        var all = await admin.PostJson("/api/reports/nl", new { question = "تعداد اسناد پرونده‌های بازرسی", dataset = "documents", ai = false });
        Assert.Equal([closed.ToString()], Libraries(all));

        // a library purged after the names were read (as the purge job does: the library, then its securable) is passed over:
        // the questions are still answered
        var purgedSec = (await admin.GetJson($"/api/libraries/{purged}"))["securableId"]!.GetValue<Guid>();
        await fx.App.Database.Db.Exec("delete from docs.libraries where id = @purged", new { purged });
        await fx.App.Database.Db.Exec("delete from iam.securables where id = @purgedSec", new { purgedSec });
        fx.App.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidateSecurables();
        foreach (var asker in new[] { reader, admin })
        {
            var again = await asker.PostJson("/api/reports/nl", new { question = "تعداد اسناد قراردادهای جاری", dataset = "documents", ai = false });
            Assert.True(again["ok"]!.GetValue<bool>(), again.ToJsonString());
            Assert.Equal([open.ToString()], Libraries(again));
        }
    }

    [DbFact]
    public async Task RowFiltersCopiedToADocumentsOwnPermissionsApplyInReports()
    {
        var ownerOnlyId = await fx.App.CreateUser("rpt_docmine");
        var admin = await fx.Client("rpt_admin");
        var ws = await DocsApi.Workspace(admin, "rptdocacl");
        var lib = await DocsApi.Library(admin, ws, "rpt-acl-docs");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"]!.GetValue<Guid>();
        // a reader of their own documents only; the document and the folder below get permissions of their own, copied
        // from the library with that row filter
        await DocsApi.Grant(admin, libSec, ownerOnlyId, DocsApi.Read, rowFilter: JsonNode.Parse("""{"field":"createdBy","op":"isMe"}"""));
        var doc = await DocsApi.UploadId(admin, lib, "صورت‌جلسه.txt", "متن");
        var docSec = (await admin.PostJson($"/api/documents/{doc}/securable", new { }))["securableId"]!.GetValue<Guid>();
        await admin.PostJson($"/api/securables/{docSec}/inheritance", new { action = "break", copy = true });
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "مدیریت" }))["id"]!.GetValue<Guid>();
        await DocsApi.UploadId(admin, lib, "بودجه.txt", "متن", folder);
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"]!.GetValue<Guid>();
        await admin.PostJson($"/api/securables/{folderSec}/inheritance", new { action = "break", copy = true });

        Assert.Equal(0, await Documents("rpt_docmine", lib));
        Assert.Equal(0, await Count(ownerOnlyId, "documents", OfLibrary(lib)));
        Assert.Equal(2, await Count(S.Admin, "documents", OfLibrary(lib)));
    }

    [DbFact]
    public async Task DocumentReadersReportOnTheVersionTheyRead()
    {
        var readerId = await fx.App.CreateUser("rpt_docversions");
        var admin = await fx.Client("rpt_admin");
        var ws = await DocsApi.Workspace(admin, "rptdocver");
        var lib = await DocsApi.Library(admin, ws, "rpt-versions", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(admin, libSec, readerId, DocsApi.Read);
        var published = TestFiles.Utf8(new string('ا', 2_000));
        var doc = (await DocsApi.Upload(admin, lib, "دستورالعمل.txt", published, query: "&publish=true"))["documentId"]!.GetValue<Guid>();
        // a later draft, ten times as large, checked in a moment later
        await Task.Delay(50);
        (await DocsApi.NewVersion(admin, doc, "دستورالعمل.txt", TestFiles.Utf8(new string('ب', 20_000)))).EnsureSuccessStatusCode();
        Fresh();

        // what the documents module shows the reader: the published version's size, status and time
        var reader = await fx.Client("rpt_docversions");
        var listed = (await reader.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray().Single()!;
        Assert.Equal(published.Length, listed["size"]!.GetValue<long>());
        Assert.Equal("published", listed["status"]!.ToString());
        var row = Assert.Single((await fx.Run(readerId, new QuerySpec
        {
            Dataset = "documents", Filters = JsonNode.Parse(OfLibrary(lib)),
            Dimensions = [new() { Field = "status" }, new() { Field = "updatedAt" }, new() { Field = "sizeMb" }],
        })).Rows);
        Assert.Equal("published", row["d0"]!.ToString());
        Assert.Equal(DateTime.Parse(listed["updatedAt"]!.ToString()).ToUniversalTime(), DateTime.Parse(row["d1"]!.ToString()).ToUniversalTime());
        Assert.Equal(published.Length / 1048576.0m, N(row["d2"]), 6);
        // nor do totals, groups or filters read the draft's
        Assert.Equal(published.Length / 1048576.0m, N((await fx.Run(readerId, new QuerySpec
        {
            Dataset = "documents", Filters = JsonNode.Parse(OfLibrary(lib)), Measures = [new() { Agg = "sum", Field = "sizeMb" }],
        })).Rows[0]["m0"]), 6);
        Assert.Equal(0, await Count(readerId, "documents", $$"""{"all":[{{OfLibrary(lib)}},{"field":"status","op":"eq","value":"draft"}]}"""));
        Assert.Equal(1, await Count(readerId, "documents", $$"""{"all":[{{OfLibrary(lib)}},{"field":"sizeMb","op":"lt","value":0.01}]}"""));

        // the editor reports on the draft, as the documents module shows it to them
        var forAdmin = Assert.Single((await fx.Run(S.Admin, new QuerySpec
        {
            Dataset = "documents", Filters = JsonNode.Parse(OfLibrary(lib)), Dimensions = [new() { Field = "status" }, new() { Field = "sizeMb" }],
        })).Rows);
        Assert.Equal("draft", forAdmin["d0"]!.ToString());
        Assert.Equal((await admin.GetJson($"/api/documents/{doc}"))["size"]!.GetValue<long>() / 1048576.0m, N(forAdmin["d1"]), 6);
    }

    /// <summary>
    /// The row filters of a reader's right read the version the reader reads (docs/spec/ACCESS.md, DocAccess.ReadField), in
    /// reports as in the documents module's lists: once a newer draft waits, a filter the published version meets keeps the
    /// document and one only the draft meets does not reveal it — under the library's permissions and under a document's own
    /// permissions copied from the library alike.
    /// </summary>
    [DbFact]
    public async Task DocumentRowFiltersReadTheVersionTheReaderReads()
    {
        var publishedOnly = await fx.App.CreateUser("rpt_docrfpub");
        var largeOnly = await fx.App.CreateUser("rpt_docrflarge");
        var admin = await fx.Client("rpt_admin");
        var ws = await DocsApi.Workspace(admin, "rptdocrf");
        var lib = await DocsApi.Library(admin, ws, "rpt-rf-versions", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(admin, libSec, publishedOnly, DocsApi.Read, rowFilter: JsonNode.Parse("""{"field":"status","op":"eq","value":"published"}"""));
        await DocsApi.Grant(admin, libSec, largeOnly, DocsApi.Read, rowFilter: JsonNode.Parse("""{"field":"size","op":"gt","value":10000}"""));
        // published at 4 000 bytes, then a draft of 40 000 bytes waits: the document's own columns are the draft's
        var doc = (await DocsApi.Upload(admin, lib, "آیین‌نامه.txt", TestFiles.Utf8(new string('ا', 2_000)), query: "&publish=true"))["documentId"]!.GetValue<Guid>();
        (await DocsApi.NewVersion(admin, doc, "آیین‌نامه.txt", TestFiles.Utf8(new string('ب', 20_000)))).EnsureSuccessStatusCode();
        Assert.Equal("draft", await Db.Scalar<string>("select status from docs.documents where id = @doc", new { doc }));

        async Task Agree(string because)
        {
            Fresh();
            Assert.True(await Documents("rpt_docrfpub", lib) == 1, $"{because}: the documents module lists it for the published-only reader");
            Assert.True(await Count(publishedOnly, "documents", OfLibrary(lib)) == 1, $"{because}: reports count it for the published-only reader");
            Assert.True(await Documents("rpt_docrflarge", lib) == 0, $"{because}: the documents module hides it from the large-only reader");
            Assert.True(await Count(largeOnly, "documents", OfLibrary(lib)) == 0, $"{because}: reports hide it from the large-only reader");
            // nor does a group or a filter on the reader's own columns bring the draft back
            Assert.Equal(0, await Count(publishedOnly, "documents", $$"""{"all":[{{OfLibrary(lib)}},{"field":"status","op":"eq","value":"draft"}]}"""));
        }
        await Agree("under the library's permissions");

        var docSec = (await admin.PostJson($"/api/documents/{doc}/securable", new { }))["securableId"]!.GetValue<Guid>();
        await admin.PostJson($"/api/securables/{docSec}/inheritance", new { action = "break", copy = true });
        await Agree("under the document's own permissions");
    }
}
