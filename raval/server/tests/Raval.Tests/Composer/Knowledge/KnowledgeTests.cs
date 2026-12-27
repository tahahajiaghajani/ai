using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Auth;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Knowledge;

/// <summary>
/// The composer's knowledge (docs/spec/COMPOSER.md §1 part K, §3.3) on the sample bank: the catalog trimmed as the person,
/// names resolved by code to the engine's assignment rules (exact, contains, near; courtesy words; Persian spellings;
/// roles by where they are held), questions when it cannot decide, answers that win once checked, and hints for prompts.
/// </summary>
public class KnowledgeTests(BankTestApp app) : IClassFixture<BankTestApp>
{
    private BankIds B => app.Bank;

    private async Task<CatalogSnapshot> Snapshot(UserContext who) =>
        await app.Knowledge((c, _) => c.Load(who, B.Workspace));

    private async Task<ActorResolution> Resolve(UserContext who, PlanActor actor, string? answer = null, IReadOnlyList<StepRef>? earlier = null)
    {
        var snapshot = await Snapshot(who);
        return await app.Knowledge((_, d) => d.Resolve(who, actor, new ResolveContext
        {
            StepId = "s1", Answer = answer, Earlier = earlier ?? [], Catalog = snapshot,
        }));
    }

    private static string? S(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ================================================================== catalog

    [Fact]
    public async Task Catalog_holds_forms_fields_processes_decisions_and_roles_the_designer_may_see()
    {
        var (_, who) = await app.BankDesigner();
        var s = await Snapshot(who);
        Assert.True(s.CanViewDirectory);
        var leave = Assert.Single(s.Forms, f => f.Key == "leave-request");
        Assert.Equal(["نوع مرخصی", "از تاریخ", "تا تاریخ", "تعداد روز", "توضیحات"], leave.Fields.Select(f => f.Label));
        Assert.Equal(["استحقاقی", "استعلاجی", "بدون حقوق"], leave.Fields[0].Options);
        Assert.Equal("select", leave.Fields[0].Definition["type"]!.GetValue<string>());
        Assert.Equal("list", s.Forms.Single(f => f.Key == "customers").Kind);

        var code = Assert.Single(s.Fields, k => k.Label == "کد ملی");
        Assert.Equal("nationalCode", code.Key);
        Assert.True(code.Sensitive);
        Assert.Equal(2, code.Count);
        Assert.Contains("اطلاعات مشتری", code.Forms);

        var loan = Assert.Single(s.Processes, p => p.Key == "qarz-loan");
        Assert.Equal(["بررسی کارشناس اعتبارات"], loan.Steps);
        Assert.True(loan.CanDesign);
        Assert.True(loan.DraftChanged);

        Assert.Contains(s.Decisions, d => d.Key == "legal-deductions" && d.Name == "کسورات قانونی");
        var head = s.Roles.Single(r => r.Name == "رئیس شعبه");
        Assert.Equal(3, head.Units);
        Assert.Equal(3, head.Holders);
        Assert.Equal(0, s.Roles.Single(r => r.Name == "بازرس").Holders);
        Assert.Contains("branch", s.UnitKinds);
        Assert.Contains(s.Skills, k => k.Name == "حقوق قراردادها");
    }

    [Fact]
    public async Task Catalog_is_trimmed_for_someone_without_rights_on_the_bank()
    {
        // a designer of another workspace, without the directory level
        var other = await app.Workspace();
        var name = ComposerTestAppNames.Name("outsider");
        var user = await app.CreateUser(name);
        await app.Grant(other, user, Raval.Core.Access.BuiltinLevels.Design.Id);
        await app.DenyDirectory(user);
        var who = Pipeline.ComposerTestApp.Ctx(user, name);

        var s = await app.Knowledge((c, _) => c.Load(who, B.Workspace));
        Assert.False(s.CanViewDirectory);
        Assert.DoesNotContain(s.Forms, f => f.WorkspaceId == B.Workspace);
        Assert.DoesNotContain(s.Fields, f => f.Label == "کد ملی");
        Assert.DoesNotContain(s.Processes, p => p.Key == "qarz-loan");
        Assert.Empty(s.Decisions);

        // and the directory finds nobody by name for them: a question with no person in it
        var r = await app.Knowledge((_, d) => d.Resolve(who, new PlanActor { Text = "آقای احمدی", Kind = ActorKinds.Person, Name = "احمدی" },
            new ResolveContext { StepId = "s1", Catalog = s }));
        Assert.False(r.Resolved);
        Assert.NotNull(r.Question);
        Assert.DoesNotContain(r.Question!.Options, o => o.Value.StartsWith("user:", StringComparison.Ordinal));
        Assert.DoesNotContain("احمد احمدی", r.Question.Text + string.Join(" ", r.Question.Options.Select(o => o.Label + o.Detail)));

        // nor are groups or units hinted to them
        var hints = await app.Knowledge((_, d) => d.Hints(who, "کمیته اعتباری و اداره حقوقی و رئیس شعبه", 20));
        Assert.DoesNotContain(hints, h => h.Kind is "group" or "unit");
        Assert.Contains(hints, h => h.Kind == "role" && h.Name == "رئیس شعبه");
    }

    [Fact]
    public async Task The_writer_of_a_description_is_known_without_a_name_in_the_plan()
    {
        // «بعد من تأیید می‌کنم»: also for someone who may not see the directory
        var other = await app.Workspace();
        var name = ComposerTestAppNames.Name("writer");
        var user = await app.CreateUser(name);
        await app.Grant(other, user, Raval.Core.Access.BuiltinLevels.Design.Id);
        await app.DenyDirectory(user);
        var who = Pipeline.ComposerTestApp.Ctx(user, name);
        var r = await Resolve(who, new PlanActor { Text = "من", Kind = ActorKinds.Person, Name = "من" });
        Assert.True(r.Resolved);
        Assert.Equal("user", (string?)r.Rule!["rule"]);
        Assert.Equal(user.ToString(), (string?)r.Rule["principals"]![0]!["id"]);
    }

    [Fact]
    public async Task Catalog_leaves_out_an_archived_workspace()
    {
        var (ws, designerId, _, designer) = await app.Designer();
        var who = Pipeline.ComposerTestApp.Ctx(designerId, designer);
        var admin = await app.AdminCtx();
        await app.WithScope(async sp =>
        {
            var forms = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Raval.Modules.Forms.Services.FormStore>(sp);
            var id = await forms.Create(admin, new Raval.Modules.Forms.Services.FormInput(ws, "archived-one", "فرم بایگانی", null, null, "form",
                new JsonObject { ["components"] = new JsonArray(new JsonObject { ["key"] = "x", ["label"] = "فیلد بایگانی", ["type"] = "text" }) }));
            await forms.Publish(admin, id, null);
            return 0;
        });
        Assert.Contains((await app.Knowledge((c, _) => c.Load(who, ws))).Forms, f => f.Key == "archived-one");
        await app.Archive(ws);
        Assert.DoesNotContain((await app.Knowledge((c, _) => c.Load(who, ws))).Forms, f => f.Key == "archived-one");
    }

    // ================================================================== roles

    [Fact]
    public async Task A_role_held_in_many_units_is_the_nearest_holder_above_the_initiator()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "رئیس شعبه", Kind = ActorKinds.Role, Name = "رئیس شعبه" });
        Assert.Equal("initiatorRole", S(r.Rule, "rule"));
        Assert.Equal(B.Roles["رئیس شعبه"].ToString(), S(r.Rule, "roleId"));
        Assert.Contains("رئیس شعبه", r.Display);
        Assert.Contains("نزدیک‌ترین", r.Display);

        // «رئیس شعبهٔ متقاضی», in Arabic letters: the same
        var a = await Resolve(who, new PlanActor { Text = "رييس شعبهٔ متقاضی", Kind = ActorKinds.Role, Name = "رييس شعبهٔ متقاضی" });
        Assert.Equal("initiatorRole", S(a.Rule, "rule"));
        Assert.Equal(B.Roles["رئیس شعبه"].ToString(), S(a.Rule, "roleId"));
    }

    [Fact]
    public async Task A_role_placed_in_a_kind_of_unit_is_that_kind_above_the_initiator()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "کارشناس اعتبارات شعبه", Kind = ActorKinds.Role, Name = "کارشناس اعتبارات", Unit = "شعبه" });
        Assert.Equal("roleInUnit", S(r.Rule, "rule"));
        Assert.Equal("initiator", S(r.Rule, "unitFrom"));
        Assert.Equal("branch", S(r.Rule, "unitKind"));

        // the place written into the name («كارشناس اعتبارات شعبه», Arabic kaf)
        var s = await Resolve(who, new PlanActor { Text = "كارشناس اعتبارات شعبه", Kind = ActorKinds.Role, Name = "كارشناس اعتبارات شعبه" });
        Assert.Equal("roleInUnit", S(s.Rule, "rule"));
        Assert.Equal("branch", S(s.Rule, "unitKind"));
    }

    [Fact]
    public async Task A_role_in_a_named_unit_and_a_role_held_in_one_unit()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "کارشناس اعتبارات اداره اعتبارات", Kind = ActorKinds.Role, Name = "کارشناس اعتبارات", Unit = "اداره اعتبارات" });
        Assert.Equal("roleInUnit", S(r.Rule, "rule"));
        Assert.Equal("fixed", S(r.Rule, "unitFrom"));
        Assert.Equal(B.Units["اداره اعتبارات"].ToString(), S(r.Rule, "unitId"));

        var legal = await Resolve(who, new PlanActor { Text = "کارشناس حقوقی", Kind = ActorKinds.Role, Name = "کارشناس حقوقی" });
        Assert.Equal("candidates", S(legal.Rule, "rule"));
        var p = Assert.IsType<JsonObject>(Assert.Single(legal.Rule!["principals"]!.AsArray()));
        Assert.Equal("role", S(p, "type"));
        Assert.Equal(B.Units["اداره حقوقی"].ToString(), S(p, "unitId"));
        Assert.Contains("اداره حقوقی", legal.Display);
    }

    [Fact]
    public async Task A_role_placed_in_a_kind_it_is_held_in_once_is_that_unit()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "کارشناس منابع انسانی", Kind = ActorKinds.Role, Name = "کارشناس منابع انسانی", Unit = "اداره" });
        Assert.Equal("candidates", S(r.Rule, "rule"));
        Assert.Equal(B.Units["اداره منابع انسانی"].ToString(), S(r.Rule!["principals"]![0] as JsonObject, "unitId"));
        // the initiator's own one is still the initiator's
        var mine = await Resolve(who, new PlanActor { Text = "کارشناس منابع انسانی", Kind = ActorKinds.Role, Name = "کارشناس منابع انسانی", Unit = "اداره متقاضی" });
        Assert.Equal("roleInUnit", S(mine.Rule, "rule"));
    }

    [Fact]
    public async Task A_role_nobody_holds_is_kept_with_a_warning()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "بازرس", Kind = ActorKinds.Role, Name = "بازرس" });
        Assert.Equal("initiatorRole", S(r.Rule, "rule"));
        Assert.Contains(r.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("کسی این سمت را ندارد"));
    }

    [Fact]
    public async Task An_unknown_role_is_a_question_with_near_roles()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "کارشناس اعتباری", Kind = ActorKinds.Role, Name = "کارشناس اعتباری ارشد" });
        Assert.False(r.Resolved);
        Assert.Equal("actor:s1", r.Question!.Id);
        Assert.Contains(r.Question.Options, o => o.Value == "role:" + B.Roles["کارشناس اعتبارات"]);
        // the answer wins
        var a = await Resolve(who, new PlanActor { Text = "کارشناس اعتباری", Kind = ActorKinds.Role, Name = "کارشناس اعتباری ارشد", Unit = "شعبه" },
            "role:" + B.Roles["کارشناس اعتبارات"]);
        Assert.Equal("roleInUnit", S(a.Rule, "rule"));
        Assert.Equal("branch", S(a.Rule, "unitKind"));
    }

    [Fact]
    public async Task Without_the_directory_who_holds_a_role_is_not_told()
    {
        var (_, who) = await app.BankDesigner(directory: false);
        // a role held in one unit only: no unit id in the rule, no «در یک واحد»
        var legal = await Resolve(who, new PlanActor { Text = "کارشناس حقوقی", Kind = ActorKinds.Role, Name = "کارشناس حقوقی" });
        Assert.Equal("initiatorRole", S(legal.Rule, "rule"));
        Assert.DoesNotContain(B.Units["اداره حقوقی"].ToString(), legal.Rule!.ToJsonString());
        // a role nobody holds: no warning saying so
        var nobody = await Resolve(who, new PlanActor { Text = "بازرس", Kind = ActorKinds.Role, Name = "بازرس" });
        Assert.DoesNotContain(nobody.Issues, i => i.Message.Contains("کسی این سمت را ندارد"));
        // options name roles without their holders, hints too
        var q = await Resolve(who, new PlanActor { Text = "کارشناس اعتباری", Kind = ActorKinds.Role, Name = "کارشناس اعتباری ارشد" });
        Assert.All(q.Question!.Options, o => Assert.Null(o.Detail));
        var hints = await app.Knowledge((_, d) => d.Hints(who, "بازرس و رئیس شعبه", 10));
        Assert.All(hints.Where(h => h.Kind == "role"), h => Assert.Null(h.Detail));
        Assert.DoesNotContain("در چند واحد", CatalogHints.ForStructure(await Snapshot(who), hints, "رئیس شعبه", 2000));
    }

    [Fact]
    public void A_known_field_is_as_sensitive_as_the_strictest_form_using_its_key()
    {
        static CatalogForm Form(string title, int version, bool sensitive, string? mask) => new()
        {
            Id = Guid.NewGuid(), Key = title, Title = title, Version = version,
            Fields =
            [
                new CatalogField
                {
                    Key = "nationalCode", Label = "کد ملی", Type = "nationalCode", Sensitive = sensitive,
                    Definition = sensitive
                        ? new JsonObject { ["key"] = "nationalCode", ["label"] = "کد ملی", ["type"] = "nationalCode", ["sensitive"] = true, ["mask"] = mask }
                        : new JsonObject { ["key"] = "nationalCode", ["label"] = "کد ملی", ["type"] = "nationalCode" },
                },
            ],
        };
        // the newest form does not mark it; an older one masks it whole
        var known = Assert.Single(ComposerCatalog.KnownFields([Form("الف", 5, false, null), Form("ب", 2, true, "all"), Form("پ", 3, true, "last4")]));
        Assert.True(known.Sensitive);
        Assert.True(known.Definition["sensitive"]!.GetValue<bool>());
        Assert.Equal("all", known.Definition["mask"]!.GetValue<string>());
    }

    // ================================================================== people

    [Fact]
    public async Task A_person_by_surname_courtesy_words_dropped()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "جناب آقای احمدی", Kind = ActorKinds.Person, Name = "آقای احمدی" });
        Assert.Equal("user", S(r.Rule, "rule"));
        Assert.Equal(B.People["احمد احمدی"].ToString(), S(r.Rule!["principals"]![0] as JsonObject, "id"));
        Assert.Equal("احمد احمدی (کارشناس اعتبارات · اداره اعتبارات)", r.Display);
    }

    [Fact]
    public async Task Two_namesakes_are_a_question_unless_the_unit_tells_them_apart()
    {
        var (_, who) = await app.BankDesigner();
        var q = await Resolve(who, new PlanActor { Text = "آقای محمدی", Kind = ActorKinds.Person, Name = "محمدی" });
        Assert.False(q.Resolved);
        Assert.Equal(2, q.Question!.Options.Count(o => o.Value.StartsWith("user:", StringComparison.Ordinal)));
        Assert.True(q.Question.AllowText);

        var r = await Resolve(who, new PlanActor { Text = "آقای محمدی از اداره مالی", Kind = ActorKinds.Person, Name = "محمدی", Unit = "اداره مالی" });
        Assert.Equal(B.People["رضا محمدی"].ToString(), S(r.Rule!["principals"]![0] as JsonObject, "id"));

        // an answer naming one wins; an answer naming nobody asks again, saying so
        var a = await Resolve(who, new PlanActor { Text = "آقای محمدی", Kind = ActorKinds.Person, Name = "محمدی" }, "user:" + B.People["علی محمدی"]);
        Assert.Equal(B.People["علی محمدی"].ToString(), S(a.Rule!["principals"]![0] as JsonObject, "id"));
        var bad = await Resolve(who, new PlanActor { Text = "آقای محمدی", Kind = ActorKinds.Person, Name = "محمدی" }, "user:" + Guid.NewGuid());
        Assert.False(bad.Resolved);
        Assert.Contains("پاسخ پیشین", bad.Question!.Text);
        // the person's own words
        var text = await Resolve(who, new PlanActor { Text = "آقای محمدی", Kind = ActorKinds.Person, Name = "محمدی" }, "علی محمدی");
        Assert.Equal(B.People["علی محمدی"].ToString(), S(text.Rule!["principals"]![0] as JsonObject, "id"));
    }

    [Fact]
    public async Task A_person_named_in_full_in_a_roles_words_is_that_person()
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = "مدیر مالی حسین موسوی", Kind = ActorKinds.Role, Name = "مدیر مالی" });
        Assert.Equal("user", S(r.Rule, "rule"));
        Assert.Equal(B.People["حسین موسوی"].ToString(), S(r.Rule!["principals"]![0] as JsonObject, "id"));
        // without the directory: the role
        var (_, blind) = await app.BankDesigner(directory: false);
        Assert.Equal("initiatorRole", S((await Resolve(blind, new PlanActor { Text = "مدیر مالی حسین موسوی", Kind = ActorKinds.Role, Name = "مدیر مالی" })).Rule, "rule"));
    }

    /// <summary>«مدیر منابع انسانی خانم رضایی» is found by what the directory shows of people (their title): who holds a role is the
    /// organisation chart's to show, so a name that only holds it is not confirmed.</summary>
    [Fact]
    public async Task A_surname_after_a_role_is_found_by_the_title_and_never_tells_who_holds_the_role()
    {
        var (_, who) = await app.BankDesigner();
        var titled = await Resolve(who, new PlanActor { Text = "مدیر منابع انسانی خانم رضایی", Kind = ActorKinds.Role, Name = "مدیر منابع انسانی خانم رضایی" });
        Assert.Equal(("user", B.People["مریم رضایی"].ToString()), (S(titled.Rule, "rule"), S(titled.Rule!["principals"]![0] as JsonObject, "id")));

        // she holds the role, but her title does not say so: the role, whoever holds it
        await app.Db.Exec("update iam.users set title = 'کارشناس' where id = @id", new { id = B.People["مریم رضایی"] });
        try
        {
            var held = await Resolve(who, new PlanActor { Text = "مدیر منابع انسانی خانم رضایی", Kind = ActorKinds.Role, Name = "مدیر منابع انسانی خانم رضایی" });
            Assert.NotEqual("user", S(held.Rule, "rule"));
            Assert.DoesNotContain("مریم", held.Display ?? "");
        }
        finally { await app.Db.Exec("update iam.users set title = 'مدیر منابع انسانی' where id = @id", new { id = B.People["مریم رضایی"] }); }
    }

    /// <summary>
    /// A name in a role's words, a family name after a role, the person a step names and the names a description says are looked up
    /// through the indexes on names (migration 0261): a step costs a few lookups however many people the organisation has. Each once read
    /// every active person, for every step, so a description repeating a role or a person kept the database busy for minutes; a name with a
    /// word of two letters («خانم به‌روزی») did until its words of three letters at least were the ones looked up (a shorter one gives the
    /// trigram index nothing to look up).
    /// </summary>
    [Fact]
    public async Task Names_said_are_looked_up_without_reading_every_person()
    {
        var (_, who) = await app.BankDesigner();
        var snapshot = await Snapshot(who);
        static PlanActor Role(string words) => new() { Text = words, Kind = ActorKinds.Role, Name = words };
        async Task<string> Found()
        {
            var named = await app.Knowledge((_, d) => d.Resolve(who, Role("مدیر مالی حسین موسوی"), new ResolveContext { StepId = "s1", Catalog = snapshot }));
            var titled = await app.Knowledge((_, d) => d.Resolve(who, Role("مدیر منابع انسانی خانم رضایی"), new ResolveContext { StepId = "s2", Catalog = snapshot }));
            var person = await app.Knowledge((_, d) => d.Resolve(who, new PlanActor { Text = "آقای احمدی", Kind = ActorKinds.Person, Name = "احمدی" },
                new ResolveContext { StepId = "s3", Catalog = snapshot }));
            var names = await app.Knowledge((_, d) => d.Names(who, "بعد خانم سارا کریمی از اداره حقوقی تأیید می‌کند و آقای حسین موسوی باخبر می‌شود."));
            var part = await app.Knowledge((_, d) => d.Resolve(who, new PlanActor { Text = "خانم به‌روزی", Kind = ActorKinds.Person, Name = "به‌روزی" },
                new ResolveContext { StepId = "s4", Catalog = snapshot }));
            return string.Join(" | ", S(named.Rule!["principals"]![0] as JsonObject, "id"), S(titled.Rule!["principals"]![0] as JsonObject, "id"),
                S(person.Rule!["principals"]![0] as JsonObject, "id"), string.Join("، ", names.Where(n => n.Kind == "person").Select(n => n.Name).Order(StringComparer.Ordinal)), part.Resolved);
        }
        var expected = string.Join(" | ", B.People["حسین موسوی"], B.People["مریم رضایی"], B.People["احمد احمدی"], "حسین موسوی، سارا کریمی", false);
        Assert.Equal(expected, await Found());

        // the same in an organisation of thirty thousand more, each statement on one transaction that is undone at the end, planned as the
        // installer's PostgreSQL plans (PgConfig: random_page_cost 1.1): the near names of a person are read through their index from about
        // twenty thousand people on (fewer are read whole, which costs less); the other lookups are made by their index however many there are
        var db = app.Services.GetRequiredService<Raval.Core.Data.Db>();
        await using var c = await db.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, title)
            select gen_random_uuid(), 'zzmany' || g, (array['علی', 'زهرا', 'سید محمد', 'مریم'])[1 + g % 4] || ' کارمند' || g, case when g % 3 = 0 then 'کارشناس' end
            from generate_series(1, 30000) g;
            analyze iam.users;
            set local random_page_cost = 1.1;
            """, transaction: tx);
        const string scans = "select seq_scan from pg_stat_xact_user_tables where relid = 'iam.users'::regclass";
        var (before, found, after) = await db.Within(tx, async () => (await db.Scalar<long>(scans), await Found(), await db.Scalar<long>(scans)));
        await tx.RollbackAsync();
        Assert.Equal(expected, found);
        Assert.True(after == before, $"the users were read whole {after - before} times");
    }

    /// <summary>
    /// «خانم به‌روزی» among five hundred whose names hold «به» or «روزی» and come before hers by name: the first two hundred by name were
    /// kept, none of them her (the «به» of her name is a part of every «بهرام»). Names are looked up by their words of three letters at
    /// least, and the nearest are kept.
    /// </summary>
    [Fact]
    public async Task A_name_among_many_that_hold_its_words_is_found()
    {
        var (_, who) = await app.BankDesigner();
        var snapshot = await Snapshot(who);
        var db = app.Services.GetRequiredService<Raval.Core.Data.Db>();
        await using var c = await db.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var her = Guid.NewGuid();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name)
            select gen_random_uuid(), 'zzpart' || g, case when g % 2 = 0 then 'بهرام کارمند' else 'اکرم فیروزی' end || g from generate_series(1, 500) g;
            insert into iam.users (id, username, display_name) values (@her, 'zzbehroozi', 'یاسمن به‌روزی');
            """, new { her }, transaction: tx);
        var found = await db.Within(tx, () => app.Knowledge((_, d) => d.Resolve(who, new PlanActor { Text = "خانم به‌روزی", Kind = ActorKinds.Person, Name = "به‌روزی" },
            new ResolveContext { StepId = "s1", Catalog = snapshot })));
        await tx.RollbackAsync();
        Assert.True(found.Resolved, found.Question?.Text);
        Assert.Equal(her.ToString(), S(found.Rule!["principals"]![0] as JsonObject, "id"));
    }

    [Fact]
    public async Task A_person_nobody_has_is_a_question_and_a_role_named_as_a_person_is_found_as_the_role()
    {
        var (_, who) = await app.BankDesigner();
        var none = await Resolve(who, new PlanActor { Text = "خانم تهرانی", Kind = ActorKinds.Person, Name = "تهرانی" });
        Assert.False(none.Resolved);
        Assert.True(none.Question!.AllowText);

        var role = await Resolve(who, new PlanActor { Text = "مدیر مالی", Kind = ActorKinds.Person, Name = "مدیر مالی" });
        Assert.True(role.Resolved);
        Assert.Contains(role.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("سمت"));
    }

    /// <summary>«معاون شعب» looks after all the branches: a letter away from «معاون شعبه», and somebody else, so it is asked and never taken for it.</summary>
    [Fact]
    public async Task Whoever_looks_after_the_branches_is_not_taken_for_whoever_looks_after_one()
    {
        var (_, who) = await app.BankDesigner();
        var all = await Resolve(who, new PlanActor { Text = "معاون شعب", Kind = ActorKinds.Role, Name = "معاون شعب" });
        Assert.False(all.Resolved);
        Assert.Contains(all.Question!.Options, o => o.Label == "معاون شعبه");
        // a spelling of the one is still the one
        Assert.True((await Resolve(who, new PlanActor { Text = "معاون شعبهٔ", Kind = ActorKinds.Role, Name = "معاون شعبهٔ" })).Resolved);
    }

    // ================================================================== groups, units, managers, skills

    /// <summary>«کارپرداز خرید می‌کند» where nobody's job is called so and a group is «کارپردازان»: one of them, and it is said.</summary>
    [Fact]
    public async Task Somebody_called_by_a_job_is_one_of_the_group_of_them()
    {
        var (_, who) = await app.BankDesigner();
        var one = await Resolve(who, new PlanActor { Text = "کارپرداز", Kind = ActorKinds.Role, Name = "کارپرداز" });
        Assert.Equal(B.Groups["کارپردازان"].ToString(), S(one.Rule!["principals"]![0] as JsonObject, "id"));
        Assert.Contains(one.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("گروه کارپردازان"));
        // another job is asked about
        Assert.NotNull((await Resolve(who, new PlanActor { Text = "کارگزار", Kind = ActorKinds.Role, Name = "کارگزار" })).Question);
    }

    [Fact]
    public async Task Groups_with_and_without_their_leading_word_and_picked_by_turns()
    {
        var (_, who) = await app.BankDesigner();
        var g = await Resolve(who, new PlanActor { Text = "کارشناسان حقوقی", Kind = ActorKinds.Group, Name = "کارشناسان حقوقی" });
        Assert.Equal("candidates", S(g.Rule, "rule"));
        Assert.Equal(B.Groups["گروه کارشناسان حقوقی"].ToString(), S(g.Rule!["principals"]![0] as JsonObject, "id"));
        Assert.Equal("گروه کارشناسان حقوقی", g.Display);

        var rr = await Resolve(who, new PlanActor { Text = "به نوبت بین اعضای میز خدمت", Kind = ActorKinds.Group, Name = "میز خدمت فناوری اطلاعات", Pick = "roundRobin" });
        Assert.Equal("roundRobin", S(rr.Rule, "rule"));
        Assert.Equal("group", S(rr.Rule!["principals"]![0] as JsonObject, "type"));
    }

    [Fact]
    public async Task Units_and_their_managers()
    {
        var (_, who) = await app.BankDesigner();
        var u = await Resolve(who, new PlanActor { Text = "یکی از کارکنان اداره فناوری اطلاعات", Kind = ActorKinds.Unit, Name = "اداره فناوری اطلاعات" });
        Assert.Equal("candidates", S(u.Rule, "rule"));
        Assert.Equal("org_unit", S(u.Rule!["principals"]![0] as JsonObject, "type"));

        var near = await Resolve(who, new PlanActor { Text = "واحد حقوقی", Kind = ActorKinds.Unit, Name = "واحد حقوقی" });
        Assert.Equal(B.Units["اداره حقوقی"].ToString(), S(near.Rule!["principals"]![0] as JsonObject, "id"));

        var m = await Resolve(who, new PlanActor { Text = "مدیر اداره مالی", Kind = ActorKinds.UnitManager, Name = "اداره مالی" });
        Assert.Equal("unitManager", S(m.Rule, "rule"));
        Assert.Equal("fixed", S(m.Rule, "unitFrom"));
        Assert.Equal(B.Units["اداره مالی"].ToString(), S(m.Rule, "unitId"));
        Assert.Empty(m.Issues);

        var noManager = await Resolve(who, new PlanActor { Text = "مدیر اداره فناوری اطلاعات", Kind = ActorKinds.UnitManager, Name = "اداره فناوری اطلاعات" });
        Assert.Contains(noManager.Issues, i => i.Message.Contains("مدیری"));

        var kind = await Resolve(who, new PlanActor { Text = "رئیس شعبه", Kind = ActorKinds.UnitManager, Unit = "شعبه" });
        Assert.Equal("initiator", S(kind.Rule, "unitFrom"));
        Assert.Equal("branch", S(kind.Rule, "unitKind"));

        var mine = await Resolve(who, new PlanActor { Text = "مدیر واحد", Kind = ActorKinds.UnitManager, Name = "مدیر واحد" });
        Assert.Equal("initiator", S(mine.Rule, "unitFrom"));
        Assert.Null(S(mine.Rule, "unitKind"));

        // «سرپرست واحدش»: whoever heads it, by whatever title
        var head = await Resolve(who, new PlanActor { Text = "سرپرست واحد", Kind = ActorKinds.UnitManager });
        Assert.Equal("initiator", S(head.Rule, "unitFrom"));
        Assert.Null(S(head.Rule, "unitKind"));
    }

    /// <summary>«مدیر بخش»، «سرپرست قسمت» in a bank with no job of that name: the head of the unit whoever starts works in — and it is told, with the units that have no head.</summary>
    [Theory]
    [InlineData("مدیر بخش")]
    [InlineData("سرپرست قسمت")]
    [InlineData("رئیس واحد")]
    public async Task A_head_no_job_is_named_after_is_that_of_the_requesters_own_unit(string said)
    {
        var (_, who) = await app.BankDesigner();
        var r = await Resolve(who, new PlanActor { Text = said, Kind = ActorKinds.Role, Name = said });
        Assert.True(r.Resolved);
        Assert.Equal("unitManager", S(r.Rule, "rule"));
        Assert.Equal("initiator", S(r.Rule, "unitFrom"));
        Assert.Null(S(r.Rule, "unitKind"));
        Assert.Contains(r.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains($"«{said}» تعریف نشده است"));
        // eight of the bank's units with people in them have no head: four of them by name (the finance office has one)
        var told = Assert.Single(r.Issues, i => i.Severity == ComposerIssue.Warning);
        Assert.StartsWith("برای «اداره اعتبارات»، ", told.Message);
        Assert.Contains("» و ۴ واحد دیگر مدیری در نمودار سازمانی تعریف نشده است؛", told.Message);
        Assert.DoesNotContain("اداره مالی", told.Message);
        // (of a kind of unit this bank has none of: asked, as any other name)
        var unknown = await Resolve(who, new PlanActor { Text = "مدیر کارخانه", Kind = ActorKinds.Role, Name = "مدیر کارخانه" });
        Assert.False(unknown.Resolved);
        Assert.NotNull(unknown.Question);
    }

    /// <summary>
    /// «رئیس اداره» in a bank whose branches are in no «اداره»: the head of the requester's office is nobody for them, so whom it means is asked, with that head and the head of
    /// whatever unit they work in among the answers; the units left without anybody are named.
    /// </summary>
    [Theory]
    [InlineData("رئیس اداره", "اداره", "شعبه ونک", "اداره مالی")]
    [InlineData("مدیر اداره", "اداره", "شعبه بازار", "اداره حقوقی")]
    [InlineData("سرپرست شعبه", "branch", "اداره حقوقی", "شعبه ونک")]
    public async Task A_head_of_a_kind_of_unit_some_work_in_none_of_is_asked(string said, string kind, string without, string with)
    {
        var (_, who) = await app.BankDesigner();
        var actor = new PlanActor { Text = said, Kind = ActorKinds.Role, Name = said };
        var r = await Resolve(who, actor);
        Assert.False(r.Resolved);
        Assert.True(r.Question!.Required);
        Assert.Contains($"«{said}» پیدا نشد", r.Question.Text);
        if (kind == "اداره") Assert.Contains($"«{without}»", r.Question.Text);
        Assert.DoesNotContain($"«{with}»", r.Question.Text);
        Assert.Equal(["unitManager", "unitManager:" + kind], r.Question.Options.Select(o => o.Value).TakeLast(2));

        // their own unit's, whatever it is; or that kind's all the same, and who is left out is told
        var own = await Resolve(who, actor, "unitManager");
        Assert.Equal("""{"rule":"unitManager","unitFrom":"initiator"}""", own.Rule!.ToJsonString());
        var ofKind = await Resolve(who, actor, "unitManager:" + kind);
        Assert.Equal(("unitManager", "initiator", kind), (S(ofKind.Rule, "rule"), S(ofKind.Rule, "unitFrom"), S(ofKind.Rule, "unitKind")));
        Assert.Contains(ofKind.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("در هیچ «") && i.Message.Contains("در این مرحله می‌ماند"));

        // whoever may not see the directory is asked too, and learns no unit's name
        var (_, outsider) = await app.BankDesigner(directory: false);
        var asked = await Resolve(outsider, actor);
        Assert.False(asked.Resolved);
        Assert.DoesNotContain("شعبه ونک", asked.Question!.Text + string.Join(' ', asked.Question.Options.Select(o => o.Detail)));
        Assert.DoesNotContain((await Resolve(outsider, actor, "unitManager:" + kind)).Issues, i => i.Severity == ComposerIssue.Warning);
    }

    /// <summary>Where everybody works under an «اداره» with a head, «رئیس اداره» is taken for it, and only that is told.</summary>
    [Fact]
    public async Task A_head_of_a_kind_of_unit_everybody_works_in_is_taken()
    {
        var (_, who) = await app.BankDesigner();
        var snapshot = await Snapshot(who);
        var db = app.Services.GetRequiredService<Raval.Core.Data.Db>();
        await using var c = await db.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("update iam.org_units set kind = 'اداره' where parent_id is null; update iam.org_units set manager_id = @head where kind = 'اداره' and manager_id is null", new { head = B.People["حسین موسوی"] }, tx);
        async Task<ActorResolution> Found() => await db.Within(tx, () => app.Knowledge((_, d) => d.Resolve(who, new PlanActor { Text = "رئیس اداره", Kind = ActorKinds.Role, Name = "رئیس اداره" }, new ResolveContext { StepId = "s1", Catalog = snapshot })));
        var all = await Found();
        // (one office loses its head: it is named, and nothing is asked)
        await c.ExecuteAsync("update iam.org_units set manager_id = null where id = @id", new { id = B.Units["اداره حقوقی"] }, tx);
        var one = await Found();
        await tx.RollbackAsync();
        Assert.Equal("اداره", S(all.Rule, "unitKind"));
        Assert.Equal(ComposerIssue.Info, Assert.Single(all.Issues).Severity);
        Assert.Equal("اداره", S(one.Rule, "unitKind"));
        Assert.Equal("برای «اداره حقوقی» مدیری در نمودار سازمانی تعریف نشده است؛ درخواست کارکنان آن در این مرحله می‌ماند.", Assert.Single(one.Issues, i => i.Severity == ComposerIssue.Warning).Message);
    }

    [Fact]
    public async Task Skills_managers_and_earlier_steps()
    {
        var (_, who) = await app.BankDesigner();
        var s = await Resolve(who, new PlanActor { Text = "کارشناس با مهارت حقوق قراردادها", Kind = ActorKinds.Skill, Name = "حقوق قراردادها", Levels = 3 });
        Assert.Equal("skill", S(s.Rule, "rule"));
        var skill = s.Rule!["skills"]![0]!.AsObject();
        Assert.Equal(B.Skills["حقوق قراردادها"].ToString(), S(skill, "skillId"));
        Assert.Equal(3, skill["minLevel"]!.GetValue<int>());

        var chain = await Resolve(who, new PlanActor { Text = "دو سطح بالاتر", Kind = ActorKinds.ManagerChain, Levels = 2 });
        Assert.Equal("managerChain", S(chain.Rule, "rule"));
        Assert.Equal(2, chain.Rule!["levels"]!.GetValue<int>());

        StepRef[] earlier = [new("s1", "Activity_s1", "تأیید مدیر واحد", StepKinds.Approval)];
        var same = await Resolve(who, new PlanActor { Text = "همان مدیر", Kind = ActorKinds.SameAs, Step = "s1" }, earlier: earlier);
        Assert.Equal("sameAs", S(same.Rule, "rule"));
        Assert.Equal("Activity_s1", S(same.Rule, "nodeId"));
        var unnamed = await Resolve(who, new PlanActor { Text = "همان کسی که تأیید کرد", Kind = ActorKinds.SameAs }, earlier: [.. earlier, new("s2", "Activity_s2", "ثبت حکم", StepKinds.Task)]);
        Assert.False(unnamed.Resolved);
        Assert.Contains(unnamed.Question!.Options, o => o.Value == "step:s1");
        var answered = await Resolve(who, new PlanActor { Text = "همان کسی که تأیید کرد", Kind = ActorKinds.SameAs }, "step:s1", earlier);
        Assert.Equal("Activity_s1", S(answered.Rule, "nodeId"));
    }

    // ================================================================== hints

    /// <summary>What a description is read by: the names it says, of people only those it says in full, and none of units, groups or people
    /// for someone who may not see the directory.</summary>
    [Fact]
    public async Task Names_to_read_by_are_those_the_text_says()
    {
        const string text = "بعد خانم سارا کریمی از اداره حقوقی تأیید می‌کند و کمیته اعتباری تصمیم می‌گیرد؛ آقای محمدی و رئیس شعبه هم باخبر شوند.";
        var (_, who) = await app.BankDesigner();
        var names = await app.Knowledge((_, d) => d.Names(who, text));
        Assert.Equal(["سارا کریمی"], names.Where(n => n.Kind == "person").Select(n => n.Name));
        Assert.Contains(names, n => n is { Kind: "unit", Name: "اداره حقوقی" });
        Assert.DoesNotContain(names, n => n is { Kind: "unit", Name: "شعبه ونک" });
        Assert.Contains(names, n => n is { Kind: "group", Name: "کمیته اعتباری" });
        Assert.Contains(names, n => n is { Kind: "role", Name: "رئیس شعبه" });
        // the head office is called by its first word alone («ستاد مرکزی»), and not named where the text says nothing of it
        Assert.DoesNotContain(names, n => n is { Kind: "unit", Name: "ستاد مرکزی" });
        foreach (var said in new[] { "کارشناس حقوقی ستاد نظر خود را ثبت می‌کند.", "پرونده به ستاد مرکزی فرستاده می‌شود." })
            Assert.Contains(await app.Knowledge((_, d) => d.Names(who, said)), n => n is { Kind: "unit", Name: "ستاد مرکزی" });

        var (_, outsider) = await app.BankDesigner(directory: false);
        Assert.All(await app.Knowledge((_, d) => d.Names(outsider, text)), n => Assert.Contains(n.Kind, new[] { "role", "skill" }));
    }

    /// <summary>«کارمند درخواست مرخصی را ثبت می‌کند»: the organisation has that form, for whoever may see it.</summary>
    [Fact]
    public async Task A_form_the_text_names_is_the_organisations_own()
    {
        const string text = "کارمند درخواست مرخصی را ثبت می‌کند. مدیر مستقیم او تأیید می‌کند.";
        var (_, who) = await app.BankDesigner();
        async Task<ReadPlan> Read(CatalogSnapshot catalog, params string[] later) =>
            (await app.WithScope(sp => new ComposerReader(sp.GetRequiredService<IComposerDirectory>(), NullLogger<ComposerReader>.Instance).Read(who, text, later, null, null, catalog)))!;

        var seen = await Snapshot(who);
        var read = await Read(seen);
        var form = Assert.Single(read.Plan.Forms);
        Assert.Equal("leave-request", form.Existing);
        Assert.Equal(["نوع مرخصی", "از تاریخ", "تا تاریخ", "تعداد روز", "توضیحات"], form.Sections[0].Fields.Select(f => f.Label));
        Assert.False(read.NoStartFields);
        // one more thing asked for later is added to it (the compiler asks: that form without it, or a new one like it)
        var more = Assert.Single((await Read(seen, "شماره تماس را هم از کارمند بپرس")).Plan.Forms);
        Assert.Equal("leave-request", more.Existing);
        Assert.Equal(["نوع مرخصی", "از تاریخ", "تا تاریخ", "تعداد روز", "توضیحات", "شماره تماس"], more.Sections.SelectMany(s => s.Fields).Select(f => f.Label));

        // without that form in what the person may see, the text says nothing of what is entered
        seen.Forms.RemoveAll(f => f.Key == "leave-request");
        var blind = await Read(seen);
        Assert.All(blind.Plan.Forms, f => Assert.Null(f.Existing));
        Assert.True(blind.NoStartFields);
    }

    [Fact]
    public async Task Hints_name_what_the_text_mentions_first_and_fit_their_budget()
    {
        var (_, who) = await app.BankDesigner();
        const string text = "متقاضی کد ملی و مبلغ وام را ثبت می‌کند، رئیس شعبه تأیید می‌کند و کمیته اعتباری تصمیم می‌گیرد. کسورات قانونی محاسبه شود.";
        var names = await app.Knowledge((_, d) => d.Hints(who, text, 30));
        Assert.Contains(names, h => h.Kind == "role" && h.Name == "رئیس شعبه" && h.Detail == "در چند واحد");
        Assert.Contains(names, h => h.Kind == "group" && h.Name == "کمیته اعتباری");
        Assert.DoesNotContain(names, h => h.Name.Contains("احمدی"));

        var s = await Snapshot(who);
        var structure = CatalogHints.ForStructure(s, names, text, 2000);
        var lines = structure.Split('\n');
        Assert.StartsWith("سمت: رئیس شعبه", lines.First(l => l.Contains("رئیس شعبه")));
        Assert.True(Array.FindIndex(lines, l => l.Contains("رئیس شعبه")) < Array.FindIndex(lines, l => l.Contains("مسئول تدارکات")));
        Assert.Contains("جدول تصمیم: کسورات قانونی", structure);
        Assert.True(CatalogHints.ForStructure(s, names, text, 120).Length <= 120);

        var forms = CatalogHints.ForForms(s, text, 2000);
        Assert.Contains("فیلد: کد ملی (nationalCode، حساس)", forms);
        Assert.Contains("فیلد: مبلغ وام (currency)", forms);
        Assert.DoesNotContain("نوع مرخصی", forms.Split('\n').FirstOrDefault() ?? "");
    }

    /// <summary>
    /// The hints of the longest description in an organisation of five thousand units and two thousand groups (as many as are read), each
    /// name near a run of its words: each name read the whole text again, and the trigrams of every run of its words, so three thousand
    /// units took eighteen seconds before a model was asked. The text is read once.
    /// </summary>
    [Fact]
    public async Task Hints_of_a_long_text_among_thousands_of_units_and_groups_take_a_moment()
    {
        var (_, who) = await app.BankDesigner();
        const string sentence = "متقاضی درخواست را در شعبه ونک ثبت می‌کند، رئیس شعبه تأیید می‌کند، اگر مبلغ بیش از ۵۰۰ میلیون ریال بود کمیته اعتباری تصمیم می‌گیرد و اداره امور شعب منطقه سه تهران باخبر می‌شود. ";
        var text = string.Concat(Enumerable.Repeat(sentence, 8000 / sentence.Length + 1))[..8000];
        var db = app.Services.GetRequiredService<Raval.Core.Data.Db>();
        await using var c = await db.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("""
            insert into iam.org_units (id, name, kind) select gen_random_uuid(), 'اداره امور شعب منطقه ' || g, 'department' from generate_series(1, 5000) g;
            insert into iam.groups (id, name) select gen_random_uuid(), 'کمیته اعتباری منطقه ' || g from generate_series(1, 2000) g;
            """, transaction: tx);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var hints = await db.Within(tx, () => app.Knowledge((_, d) => d.Hints(who, text, 30)));
        clock.Stop();
        await tx.RollbackAsync();
        Assert.Contains(hints, h => h.Kind == "group" && h.Name == "کمیته اعتباری");
        Assert.Contains(hints, h => h.Kind == "unit" && h.Name.StartsWith("اداره امور شعب منطقه ", StringComparison.Ordinal));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"the hints took {clock.Elapsed}");
    }
}

/// <summary>Names unique per test run.</summary>
internal static class ComposerTestAppNames
{
    public static string Name(string prefix) => Pipeline.ComposerTestApp.Name(prefix);
}
