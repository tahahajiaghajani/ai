using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Forms.Services;
using Raval.Modules.Workspaces;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// The composer's endpoints (docs/spec/COMPOSER.md §6): only the owner, only in a session, only with design of processes
/// and forms in a workspace that is not archived — and the commit that writes forms and a process through the modules'
/// own services, with keys made unique, an existing process's draft guarded, and everything undone when a step fails.
/// </summary>
public class ComposerApiTests(ComposerTestApp app) : IClassFixture<ComposerTestApp>
{
    private static readonly HttpMethod Get = HttpMethod.Get;
    private static readonly HttpMethod Post = HttpMethod.Post;
    private const string Base = ComposerHttp.Base;

    /// <summary>A composition of the designer, ready.</summary>
    private async Task<Guid> Ready((Guid Workspace, Guid User, HttpClient Client, string Username) d)
    {
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        return id;
    }

    private Task<Guid> NewProcess(Guid workspace, Guid user, string key, string name = "فرایند موجود") =>
        app.WithScope(sp => sp.GetRequiredService<ProcessDefinitions>().Create(ComposerTestApp.Ctx(user, "designer"),
            new ProcessInput(workspace, key, name, null, null, null, null), default));

    private static string Key(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static Guid Id(JsonNode? body, string key) => Guid.Parse(body.S(key)!);

    // ------------------------------------------------------------------------------------------ who may

    [DbFact]
    public async Task Only_the_owner_ever_sees_a_composition()
    {
        app.Reset();
        var owner = await app.Designer();
        var id = await owner.Client.Compose(owner.Workspace);
        // a colleague with the same rights in the same workspace, and a system administrator
        var colleague = await app.Designer(owner.Workspace);
        foreach (var c in new[] { colleague.Client, await app.Admin() })
        {
            Assert.Equal(404, (await c.View(id)).Status);
            Assert.Equal(404, (await c.Answer(id, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Status);
            Assert.Equal(404, (await c.Retry(id)).Status);
            Assert.Equal(404, (await c.Cancel(id)).Status);
            Assert.Equal(404, (await c.Commit(id)).Status);
            var list = await c.Call(Get, Base);
            Assert.Equal(200, list.Status);
            Assert.DoesNotContain(list.Body!.AsArray(), x => x.S("id") == id.ToString());
        }
        Assert.Equal(("queued", "gather"), await app.Row(id));

        var line = Assert.Single((await owner.Client.Call(Get, Base)).Body!.AsArray(), x => x.S("id") == id.ToString());
        Assert.Equal(("queued", "gather", ComposerStages.Label("gather")), (line.S("status"), line.S("stage"), line.S("stageLabel")));
        // without a name of its own the list shows the description's beginning
        Assert.False(line!["named"]!.GetValue<bool>());
        Assert.StartsWith("کارمند درخواست مرخصی", line.S("name"));
        Assert.True(line.S("name")!.Length <= 120);

        await app.Drive(id);
        line = Assert.Single((await owner.Client.Call(Get, Base)).Body!.AsArray(), x => x.S("id") == id.ToString());
        Assert.Equal(("ready", "درخواست مرخصی"), (line.S("status"), line.S("name")));
    }

    [DbFact]
    public async Task An_api_token_never_composes()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        var token = await app.TokenClient(d.User);
        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (Get, Base, null),
            (Post, Base, new { workspaceId = d.Workspace, description = Answers.Description }),
            (Get, $"{Base}/{id}", null),
            (Post, $"{Base}/{id}/answers", new { instruction = "مرحلهٔ دیگری اضافه کن." }),
            (Post, $"{Base}/{id}/retry", null),
            (Post, $"{Base}/{id}/cancel", null),
            (Post, $"{Base}/{id}/commit", null),
        };
        foreach (var (method, url, body) in calls)
        {
            var r = await token.Call(method, url, body);
            Assert.True((r.Status, r.Body.Code()) == (403, "session_required"), $"{method} {url}: {r.Status} {r.Body?.ToJsonString()}");
        }
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from bpm.compositions where owner_id = @user", new { user = d.User }));
    }

    [DbFact]
    public async Task Composing_takes_design_of_processes_and_of_forms_in_the_workspace()
    {
        app.Reset();
        var ws = await app.Workspace();
        var editorName = ComposerTestApp.Name("editor");
        var editor = await app.CreateUser(editorName);
        // the Edit level manages lists but does not design processes
        await app.Grant(ws, editor, BuiltinLevels.Edit.Id);
        var strangerName = ComposerTestApp.Name("stranger");
        var stranger = await app.CreateUser(strangerName);
        foreach (var name in new[] { editorName, strangerName })
        {
            var c = await app.Login(name);
            var r = await c.Call(Post, Base, new { workspaceId = ws, description = Answers.Description });
            Assert.Equal((403, "forbidden"), (r.Status, r.Body.Code()));
        }
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from bpm.compositions where owner_id = any(@ids)", new { ids = new[] { editor, stranger } }));

        // the rights are asked again by everything that queues work: a designer who lost them cannot instruct
        var d = await app.Designer(ws);
        var id = await Ready(d);
        await app.Revoke(ws, d.User);
        Assert.Equal(403, (await d.Client.Answer(id, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Status);
        Assert.Equal(403, (await d.Client.Commit(id)).Status);
        // reading and cancelling their own stay theirs
        Assert.Equal(200, (await d.Client.View(id)).Status);
    }

    [DbFact]
    public async Task Start_and_answers_are_validated()
    {
        app.Reset();
        var d = await app.Designer();
        var r = await d.Client.Call(Post, Base, new { description = "کوتاه" });
        Assert.Equal((422, "validation"), (r.Status, r.Body.Code()));
        Assert.NotNull(r.Body!["errors"]!["workspaceId"]);
        Assert.NotNull(r.Body!["errors"]!["description"]);
        r = await d.Client.Call(Post, Base, new { workspaceId = d.Workspace, description = Answers.Description, name = new string('ن', 201) });
        Assert.NotNull(r.Body!["errors"]!["name"]);
        r = await d.Client.Call(Post, Base, new { workspaceId = Guid.NewGuid(), description = Answers.Description });
        Assert.Equal(404, r.Status);
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from bpm.compositions where owner_id = @user", new { user = d.User }));

        var id = await Ready(d);
        r = await d.Client.Answer(id, new { });
        Assert.Equal((422, "validation"), (r.Status, r.Body.Code()));
        Assert.NotNull(r.Body!["errors"]!["answers"]);
        r = await d.Client.Answer(id, new { instruction = new string('ا', 2001) });
        Assert.NotNull(r.Body!["errors"]!["instruction"]);
        r = await d.Client.Answer(id, new { answers = new[] { new { questionId = "", value = "x" } } });
        Assert.NotNull(r.Body!["errors"]!["answers"]);
        // so are the instructions, in number and in all: each reading reads every one of them
        foreach (var earlier in new[]
        {
            Enumerable.Repeat("مرحلهٔ دیگری اضافه کن.", ComposerService.MaxInstructions).ToArray(),
            Enumerable.Repeat(new string('ا', ComposerService.MaxInstruction), ComposerService.MaxInstructionsLength / ComposerService.MaxInstruction).ToArray(),
        })
        {
            await app.Db.Exec("update bpm.compositions set state = jsonb_set(state, '{instructions}', @earlier::jsonb) where id = @id",
                new { id, earlier = new JsonArray([.. earlier.Select(x => (JsonNode?)x)]).ToJsonString() });
            r = await d.Client.Answer(id, new { instruction = "مرحلهٔ حقوقی را هم اضافه کن." });
            Assert.Equal((422, "validation"), (r.Status, r.Body.Code()));
            Assert.NotNull(r.Body!["errors"]!["instruction"]);
        }
        Assert.Equal(("ready", "done"), await app.Row(id));

        // a name of the person's own is the composition's name
        var named = await d.Client.Compose(d.Workspace, name: "مرخصی کارکنان");
        var view = await d.Client.Read(named);
        Assert.Equal(("مرخصی کارکنان", true), (view.S("name"), view["named"]!.GetValue<bool>()));
    }

    [DbFact]
    public async Task An_archived_workspace_is_read_only_to_the_composer()
    {
        app.Reset();
        var d = await app.Designer();
        var ready = await Ready(d);
        var running = await d.Client.Compose(d.Workspace);
        await app.Archive(d.Workspace);

        var start = await d.Client.Call(Post, Base, new { workspaceId = d.Workspace, description = Answers.Description });
        Assert.Equal((409, WorkspaceGuard.Code), (start.Status, start.Body.Code()));
        Assert.Equal(WorkspaceGuard.Code, (await d.Client.Answer(ready, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Body.Code());
        Assert.Equal(WorkspaceGuard.Code, (await d.Client.Commit(ready)).Body.Code());
        Assert.Equal(("ready", "done"), await app.Row(ready));
        // what only reads stays open, and the owner may always stop their own
        Assert.Equal(200, (await d.Client.View(ready)).Status);
        Assert.Equal(200, (await d.Client.Call(Get, Base)).Status);
        Assert.Equal(200, (await d.Client.Cancel(running)).Status);
        Assert.Equal(("cancelled", "gather"), await app.Row(running));
    }

    // ------------------------------------------------------------------------------------------ commit

    [DbFact]
    public async Task A_commit_whose_workspace_is_archived_midway_still_takes_away_what_it_made_and_says_so()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        // the moment the commit makes its process, the workspace is archived: the draft cannot be saved, and neither the
        // person's archiving of the process nor their deleting of the forms is allowed any more
        var fn = "composer_archive_" + Guid.NewGuid().ToString("N")[..8];
        await app.Db.Exec($"""
            create function bpm.{fn}() returns trigger language plpgsql as $$
            begin update core.workspaces set archived_at = now() where id = new.workspace_id; return new; end $$;
            create trigger {fn} after insert on bpm.processes for each row when (new.workspace_id = '{d.Workspace}') execute function bpm.{fn}();
            """);
        try
        {
            var r = await d.Client.Commit(id);
            Assert.Equal(409, r.Status);
            Assert.Equal(WorkspaceGuard.Code, r.Body.Code());
        }
        finally
        {
            await app.Db.Exec($"drop trigger if exists {fn} on bpm.processes; drop function if exists bpm.{fn}();");
        }
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from forms.forms where workspace_id = @w and deleted_at is null", new { w = d.Workspace }));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from bpm.processes where workspace_id = @w and deleted_at is null", new { w = d.Workspace }));
        var undone = (await app.Audit(id)).Single(a => a.Action == "composer.undone").Details!["removed"]!.AsArray();
        Assert.Equal(2, undone.Count);
        Assert.Equal(("ready", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task Commit_creates_the_forms_published_and_a_process_whose_draft_is_the_composition()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);

        var r = await d.Client.Commit(id);
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        var processId = Id(r.Body, "processId");
        var formId = Guid.Parse(Assert.Single(r.Body!["formIds"]!.AsArray())!.GetValue<string>());

        var form = await app.Db.One<(string Key, string Title, string Status, int? CurrentVersion, Guid WorkspaceId)>(
            "select key, title, status, current_version, workspace_id from forms.forms where id = @formId and deleted_at is null", new { formId });
        Assert.Equal((app.Compiler.KeyBase + "_case", "فرم درخواست مرخصی", "published", (int?)1, d.Workspace), form);
        Assert.Equal(ComposerCommit.PublishNote, await app.Db.Scalar<string>("select note from forms.form_versions where form_id = @formId and version = 1", new { formId }));

        var process = await app.Db.One<(string Key, string Name, string Status, int? CurrentVersion, string DraftXml, Guid WorkspaceId)>(
            "select key, name, status, current_version, draft_xml, workspace_id from bpm.processes where id = @processId", new { processId });
        var xml = await app.Db.Scalar<string>("select preview->>'xml' from bpm.compositions where id = @id", new { id });
        Assert.Equal((app.Compiler.KeyBase, "درخواست مرخصی", "draft", (int?)null, d.Workspace), (process.Key, process.Name, process.Status, process.CurrentVersion, process.WorkspaceId));
        Assert.Equal(xml, process.DraftXml);
        Assert.Contains(form.Key, process.DraftXml);

        var row = await app.Db.One<(string Status, string Stage, Guid? ProcessId, Guid[] FormIds, DateTime? CommittedAt)>(
            "select status, stage, process_id, form_ids, committed_at from bpm.compositions where id = @id", new { id });
        Assert.Equal(("committed", "done", (Guid?)processId), (row.Status, row.Stage, row.ProcessId));
        Assert.Equal([formId], row.FormIds);
        Assert.NotNull(row.CommittedAt);

        var committed = Assert.Single(await app.Audit(id), a => a.Action == "composer.committed");
        var details = committed.Details!;
        Assert.Equal(id.ToString(), details.S("compositionId"));
        Assert.Equal(processId.ToString(), details.S("processId"));
        Assert.Equal([formId.ToString()], details["formIds"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Empty(details["reusedForms"]!.AsArray());
        var newFields = await app.Db.Scalar<int>("select (preview #>> '{reuse,newFields}')::int from bpm.compositions where id = @id", new { id });
        Assert.True(newFields >= 3);
        Assert.Equal(newFields, details["newFields"]!.GetValue<int>());
        Assert.Equal(0, details["reusedFields"]!.GetValue<int>());
        Assert.Equal("new", details.S("target"));
        // the forms and the process were made through their own services, audited as they audit
        var made = await app.Db.Query<string>("select action from core.audit_log where object_id = @formId order by id", new { formId = formId.ToString() });
        Assert.Equal(["form.created", "form.published"], made);
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'process.created' and object_id = @p", new { p = processId.ToString() }));

        var heard = app.Live.Data(d.User, ComposerService.LiveEvent).Where(e => e.S("id") == id.ToString()).ToList();
        Assert.Equal(("committed", "done"), (heard[^1].S("status"), heard[^1].S("stage")));
        var view = await d.Client.Read(id);
        Assert.Equal(processId.ToString(), view.S("processId"));
        Assert.NotNull(view.S("committedAt"));

        // made once: a second click, an instruction or a retry change nothing
        Assert.Equal((409, "composer_not_ready"), ((await d.Client.Commit(id)).Status, (await d.Client.Commit(id)).Body.Code()));
        Assert.Equal("composer_state", (await d.Client.Answer(id, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Body.Code());
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from forms.forms where key like @k", new { k = app.Compiler.KeyBase + "%" }));
    }

    [DbFact]
    public async Task Commit_writes_the_draft_of_an_existing_process_only_when_it_holds_no_unpublished_work()
    {
        app.Reset();
        var d = await app.Designer();
        var key = Key("leave");
        var target = await NewProcess(d.Workspace, d.User, key, "مرخصی (قدیمی)");
        var id = await Ready(d);

        // a process never published, with nothing designed in its draft
        var r = await d.Client.Commit(id, new { target = new { mode = "existing", processId = target } });
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        Assert.Equal(target, Id(r.Body, "processId"));
        var process = await app.Db.One<(string Key, string Name, string DraftXml)>("select key, name, draft_xml from bpm.processes where id = @target", new { target });
        Assert.Equal((key, "مرخصی (قدیمی)"), (process.Key, process.Name));
        Assert.Equal(await app.Db.Scalar<string>("select preview->>'xml' from bpm.compositions where id = @id", new { id }), process.DraftXml);
        Assert.Equal("existing", Assert.Single(await app.Audit(id), a => a.Action == "composer.committed").Details.S("target"));
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from bpm.processes where workspace_id = @ws and deleted_at is null", new { ws = d.Workspace }));

        // its draft now holds that work: a second composition may not write over it
        var second = await Ready(d);
        var refused = await d.Client.Commit(second, new { target = new { mode = "existing", processId = target } });
        Assert.Equal((409, "draft_changed"), (refused.Status, refused.Body.Code()));
        Assert.Equal(("ready", "done"), await app.Row(second));
        Assert.Equal(process.DraftXml, await app.Db.Scalar<string>("select draft_xml from bpm.processes where id = @target", new { target }));
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from forms.forms where key like @k and deleted_at is null", new { k = app.Compiler.KeyBase + "%" }));
    }

    [DbFact]
    public async Task Commit_writes_a_new_draft_of_a_published_process_whose_draft_is_its_version()
    {
        app.Reset();
        var d = await app.Designer();
        var who = ComposerTestApp.Ctx(d.User, d.Username);
        var key = Key("loan");
        var target = await NewProcess(d.Workspace, d.User, key);
        await app.WithScope(async sp => await sp.GetRequiredService<ProcessDefinitions>().Publish(who, target, new Raval.Modules.Bpm.Api.PublishInput(null, "نسخهٔ نخست"), default));
        var published = await app.Db.Scalar<string>("select bpmn_xml from bpm.process_versions where process_id = @target and version = 1", new { target });

        var id = await Ready(d);
        var r = await d.Client.Commit(id, new { target = new { mode = "existing", processId = target } });
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        var after = await app.Db.One<(int? CurrentVersion, string DraftXml)>("select current_version, draft_xml from bpm.processes where id = @target", new { target });
        // the published version stays as it was; the composition is the draft of the next one
        Assert.Equal(1, after.CurrentVersion);
        Assert.Equal(published, await app.Db.Scalar<string>("select bpmn_xml from bpm.process_versions where process_id = @target and version = 1", new { target }));
        Assert.NotEqual(published, after.DraftXml);

        // a draft that differs from the published version is unpublished work
        var second = await Ready(d);
        var refused = await d.Client.Commit(second, new { target = new { mode = "existing", processId = target } });
        Assert.Equal((409, "draft_changed"), (refused.Status, refused.Body.Code()));
    }

    [DbFact]
    public async Task Commit_targets_only_a_process_of_the_compositions_workspace_the_person_designs()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        var admin = await app.AdminCtx();
        // a workspace the designer also designs in
        var elsewhere = await app.Workspace();
        await app.Grant(elsewhere, d.User, BuiltinLevels.Design.Id);
        var there = await NewProcess(elsewhere, admin.Id, Key("there"));
        var other = await d.Client.Commit(id, new { target = new { mode = "existing", processId = there } });
        Assert.Equal((400, "composer_target"), (other.Status, other.Body.Code()));
        // a workspace they have no right in: the process is not found
        var hidden = await NewProcess(await app.Workspace(), admin.Id, Key("hidden"));
        Assert.Equal(404, (await d.Client.Commit(id, new { target = new { mode = "existing", processId = hidden } })).Status);
        Assert.Equal(("ready", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task Commit_input_is_validated()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        var r = await d.Client.Commit(id, new { key = "Bad Key" });
        Assert.Equal((422, "validation"), (r.Status, r.Body.Code()));
        Assert.NotNull(r.Body!["errors"]!["key"]);
        r = await d.Client.Commit(id, new { target = new { mode = "copy" } });
        Assert.NotNull(r.Body!["errors"]!["target.mode"]);
        r = await d.Client.Commit(id, new { target = new { mode = "existing" } });
        Assert.NotNull(r.Body!["errors"]!["target.processId"]);
        r = await d.Client.Commit(id, new { name = new string('ن', 201) });
        Assert.NotNull(r.Body!["errors"]!["name"]);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Empty(app.Compiler.Calls.Skip(1));
    }

    [DbFact]
    public async Task Taken_keys_are_suffixed_and_the_person_told()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        // another workspace already holds the form key the compiler proposes and the process key the person asks for
        var admin = await app.AdminCtx();
        var elsewhere = await app.Workspace();
        var formKey = app.Compiler.KeyBase + "_case";
        await app.WithScope(sp => sp.GetRequiredService<FormStore>().Create(admin, new FormInput(elsewhere, formKey, "فرم دیگر", null, null, "form", null), default));
        var wanted = Key("leave");
        await NewProcess(elsewhere, admin.Id, wanted);

        var r = await d.Client.Commit(id, new { name = "مرخصی کارکنان", key = wanted });
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        var process = await app.Db.One<(string Key, string Name)>("select key, name from bpm.processes where id = @id", new { id = Id(r.Body, "processId") });
        Assert.Equal((wanted + "-2", "مرخصی کارکنان"), process);
        var formId = Guid.Parse(r.Body!["formIds"]![0]!.GetValue<string>());
        Assert.Equal(formKey + "-2", await app.Db.Scalar<string>("select key from forms.forms where id = @formId", new { formId }));
        var warnings = r.Body!["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToList();
        Assert.Contains($"کلید «{wanted}» را فرایند دیگری دارد؛ فرایند با کلید «{wanted}-2» ساخته شد.", warnings);
        Assert.Contains($"کلید «{formKey}» را فرم دیگری دارد؛ فرم «فرم درخواست مرخصی» با کلید «{formKey}-2» ساخته شد.", warnings);
        // the compiler was told which keys the database holds
        var last = app.Compiler.Calls[^1].Options;
        Assert.Contains(formKey, last.TakenFormKeys);
        Assert.Contains(wanted, last.TakenProcessKeys);
        Assert.Equal("مرخصی کارکنان", last.ProcessName);
    }

    [DbFact]
    public async Task A_commit_that_fails_midway_undoes_what_it_made()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        // the process cannot be created: the form made before it is removed again
        app.Compiler.ForcedProcessKey = "Not A Key";
        var r = await d.Client.Commit(id);
        Assert.Equal((422, "validation"), (r.Status, r.Body.Code()));
        var form = Assert.Single(await app.Db.Query<(Guid Id, DateTime? DeletedAt, string Status)>(
            "select id, deleted_at, status from forms.forms where key like @k", new { k = app.Compiler.KeyBase + "%" }));
        Assert.NotNull(form.DeletedAt);
        Assert.Equal("archived", form.Status);
        Assert.Equal(["form.created", "form.published", "form.deleted"],
            await app.Db.Query<string>("select action from core.audit_log where object_id = @f order by id", new { f = form.Id.ToString() }));
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.DoesNotContain(await app.Audit(id), a => a.Action == "composer.committed");
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from bpm.processes where workspace_id = @ws", new { ws = d.Workspace }));

        // the next commit goes through, with the keys the removed form no longer holds
        app.Compiler.ForcedProcessKey = null;
        r = await d.Client.Commit(id);
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        var formId = Guid.Parse(r.Body!["formIds"]![0]!.GetValue<string>());
        Assert.Equal(app.Compiler.KeyBase + "_case", await app.Db.Scalar<string>("select key from forms.forms where id = @formId", new { formId }));
        Assert.Equal(("committed", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task A_question_found_at_commit_sends_the_composition_back_to_its_questions()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        // since the preview, the catalog changed: the fresh compile asks something
        app.Compiler.Questions = (_, answers) =>
        [
            new ComposerQuestion
            {
                Id = "form:case", Kind = "form", Text = "فرم موجود «مرخصی» به کار رود یا فرم تازه ساخته شود؟",
                Options = [new QuestionOption("new", "فرم تازه")], Answer = answers.FirstOrDefault(a => a.QuestionId == "form:case")?.Value,
            },
        ];
        var r = await d.Client.Commit(id);
        Assert.Equal((409, "open_questions"), (r.Status, r.Body.Code()));
        Assert.Equal(["form:case"], r.Body!["extra"]!["questions"]!.AsArray().Select(q => q!.GetValue<string>()));
        Assert.Equal(("questions", "done"), await app.Row(id));
        Assert.Equal("questions", app.Live.Data(d.User, ComposerService.LiveEvent).Last(e => e.S("id") == id.ToString()).S("status"));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from forms.forms where key like @k", new { k = app.Compiler.KeyBase + "%" }));
        Assert.Contains((await d.Client.Read(id))["preview"]!["questions"]!.AsArray(), q => q.S("id") == "form:case");

        Assert.Equal(200, (await d.Client.Answer(id, new { answers = new[] { new { questionId = "form:case", value = "new" } } })).Status);
        await app.Drive(id);
        Assert.Equal(200, (await d.Client.Commit(id)).Status);
    }

    [DbFact]
    public async Task A_commit_in_progress_holds_the_composition()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        // a commit is creating it (another request, another server)
        await app.Db.Exec("update bpm.compositions set stage = 'commit', updated_at = now() where id = @id", new { id });
        Assert.Equal("composer_busy", (await d.Client.Commit(id)).Body.Code());
        Assert.Equal("composer_busy", (await d.Client.Answer(id, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Body.Code());
        Assert.Equal(ComposerStages.Label("commit"), (await d.Client.Read(id)).S("stageLabel"));

        // a commit whose server stopped holds it no longer than the hold
        await app.Db.Exec("update bpm.compositions set updated_at = now() - interval '16 minutes' where id = @id", new { id });
        Assert.Equal(200, (await d.Client.Commit(id)).Status);
        Assert.Equal(("committed", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task A_new_draft_from_the_composer_lints_as_a_saved_draft_does()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await Ready(d);
        var r = await d.Client.Commit(id);
        Assert.Equal(200, r.Status);
        var processId = Id(r.Body, "processId");
        var draft = await app.Db.Scalar<string>("select draft_xml from bpm.processes where id = @processId", new { processId });
        var model = BpmnParser.Parse(draft).Model;
        Assert.NotNull(model);
        // the start and every step show the case form the commit published
        var formKey = await app.Db.Scalar<string>("select key from forms.forms where id = @f", new { f = Guid.Parse(r.Body!["formIds"]![0]!.GetValue<string>()) });
        Assert.NotNull(formKey);
        Assert.Contains(formKey, draft);
        Assert.Equal(4, model!.Nodes.Count);
    }
}
