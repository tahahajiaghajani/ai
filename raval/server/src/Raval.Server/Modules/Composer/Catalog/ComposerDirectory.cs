using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Catalog;

/// <summary>
/// Who does a step, by the words the person used (docs/spec/COMPOSER.md §3.3): people, groups, roles, units and skills by
/// Persian name → the engine's assignment rule (<c>Bpm.Engine.AssignmentResolver</c>), a Persian description, and a
/// question when it cannot decide. Code decides, never the model:
/// - names match on the search form (<see cref="ComposerText.Norm"/> ↔ <c>core.fa_normalize</c>), courtesy words dropped:
///   an exact name, then a name containing the phrase or the phrase containing the name (whole words), then trigram
///   similarity above <see cref="Near"/>;
/// - people, groups and units only for someone who may browse the directory (ViewDirectory, as every picker; never an API token); roles, unit
///   kinds and skills are the designers' catalogue (the properties panel offers them to anyone designing);
/// - an answer to actor:&lt;step&gt; (<c>user:&lt;id&gt;</c>, <c>group:</c>, <c>role:</c>, <c>unit:</c>, <c>skill:</c>,
///   <c>unitManager[:&lt;unit or kind of unit&gt;]</c>, <c>initiator</c>, <c>initiatorManager</c>, <c>previousManager</c>,
///   <c>managerChain:&lt;n&gt;</c>, or the person's own text) wins once its id exists and is visible to them.
/// </summary>
public sealed class ComposerDirectory(Db db, AccessService access) : IComposerDirectory
{
    /// <summary>Least trigram similarity of a near name.</summary>
    public const double Near = 0.55;
    /// <summary>Similarity of a near name taken without asking (a spelling, not another name).</summary>
    public const double Sure = 0.8;
    /// <summary>Most options of a question.</summary>
    public const int MaxOptions = 8;

    private const string InitiatorText = "آغازکنندهٔ درخواست";

    /// <summary>The issue code of units without a head: about the organisation, so it is told once however many steps are their heads'.</summary>
    public const string NoHead = "no_head";

    /// <summary>Persian names of the unit kinds the org chart page offers (web admin/shared.tsx UNIT_KINDS).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> KindLabels = new Dictionary<string, string[]>
    {
        ["organization"] = ["سازمان", "بانک"],
        ["region"] = ["منطقه", "استان", "منطقه/استان"],
        ["branch"] = ["شعبه"],
        ["department"] = ["اداره", "دایره"],
        ["team"] = ["گروه کاری", "تیم"],
    };

    /// <summary>Words that say «the initiator's own unit» («شعبهٔ متقاضی»).</summary>
    private static readonly HashSet<string> InitiatorWords =
        [.. new[] { "متقاضی", "آغازکننده", "آغازگر", "درخواست کننده", "درخواست‌کننده", "درخواستکننده", "کارمند", "مربوط", "مربوطه",
            "مستقیم", "خود", "او", "initiator" }.Select(ComposerText.Norm)];

    /// <summary>Whoever heads a unit («رئیس اداره»، «سرپرست واحد»).</summary>
    private static readonly string[] Chiefs = ["مدیر", "رئیس", "سرپرست", "مسئول"];

    /// <summary>Words for a unit that say nothing of its kind («مدیر واحد»، «مدیر بخش»).</summary>
    private static readonly string[] OfNoKind = ["واحد", "قسمت", "بخش"];

    /// <summary>Leading words of a group's or a unit's name that people leave out («گروه کمیته اعتباری» ↔ «کمیته اعتباری»).</summary>
    private static readonly string[] Leading = [.. new[] { "گروه", "واحد", "اعضای", "اعضا", "یکی از", "کارکنان", "همکاران" }.Select(ComposerText.Norm)];

    // ================================================================== resolve

    public async Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default)
    {
        var run = new Run(db, who, actor, context, _headless, ct);
        return await run.Go();
    }

    /// <summary>What was found of the units without a head, by the kind asked for: every step of a composition finds its people through one directory, and the units are gone through
    /// once for all of them.</summary>
    private readonly Dictionary<string, Headless> _headless = new(StringComparer.Ordinal);

    /// <summary>The units whose people have no head of «their own unit»: units with people and no unit of the kind at or above them, and units that are people's own (or their nearest of
    /// the kind) and have no head. A few names of each, and how many there are.</summary>
    private sealed record Headless(string[] Without, int WithoutCount, string[] Empty, int EmptyCount);

    private sealed class Run(Db db, UserContext me, PlanActor actor, ResolveContext context, Dictionary<string, Headless> headless, CancellationToken ct)
    {
        private CatalogSnapshot Catalog => context.Catalog;
        private bool Directory => Catalog.CanViewDirectory;
        private readonly List<ComposerIssue> _issues = [];
        private string? _answerNote;

        private string Kind => (actor.Kind ?? "").Trim() switch
        {
            var k when ActorKinds.All.Contains(k, StringComparer.OrdinalIgnoreCase) => ActorKinds.All.First(x => x.Equals(k, StringComparison.OrdinalIgnoreCase)),
            _ => ActorKinds.Role,
        };

        private string Words => PersianText.Clean(!string.IsNullOrWhiteSpace(actor.Text) ? actor.Text : actor.Name ?? "");

        /// <summary>The name looked up: the plan's name, else its words.</summary>
        private string LookupName => !string.IsNullOrWhiteSpace(actor.Name) ? actor.Name! : actor.Text ?? "";

        public async Task<ActorResolution> Go()
        {
            if (context.Answer is { } answer && await FromAnswer(answer.Trim()) is { } answered) return With(answered);
            return With(await ByKind(Kind, LookupName, actor.Unit));
        }

        private ActorResolution With(ActorResolution r)
        {
            var issues = _issues.Concat(r.Issues).ToList();
            if (r.Question is { } q && _answerNote is { } note) q.Text = note + " " + q.Text;
            return new ActorResolution { Rule = r.Rule, Display = r.Display, Question = r.Question, Issues = issues, Unanswered = _answerNote };
        }

        // ---------------------------------------------------------------- answers

        /// <summary>The person's answer, when it names something that exists and they may see; null to resolve as if unanswered
        /// (the question is asked again, saying why).</summary>
        private async Task<ActorResolution?> FromAnswer(string answer)
        {
            if (answer.Length == 0) return null;
            var colon = answer.IndexOf(':');
            var head = (colon < 0 ? answer : answer[..colon]).Trim();
            var tail = colon < 0 ? "" : answer[(colon + 1)..].Trim();
            Guid? id = Guid.TryParse(tail, out var g) ? g : null;
            switch (head)
            {
                case "initiator": return Fixed(new JsonObject { ["rule"] = "initiator" }, InitiatorText);
                case "initiatorManager": return Fixed(new JsonObject { ["rule"] = "initiatorManager" }, "مدیر مستقیم آغازکننده");
                case "previousManager": return Fixed(new JsonObject { ["rule"] = "previousAssigneeManager" }, "مدیر انجام‌دهندهٔ مرحلهٔ پیش");
                case "managerChain" when int.TryParse(tail, out var n):
                    return Chain(n);
                case "unitManager" when tail.Length == 0:
                    return await OwnHead(null);
                case "unitManager" when id is { } unitId:
                    return Directory && await Unit(unitId) is { } um ? UnitManagerOf(um) : Refused(answer);
                case "unitManager":
                    return KindOf(tail) is { } ofKind ? await OwnHead(ofKind) : Refused(answer);
                case "user" when id is { } userId:
                    return Directory && await User(userId) is { } u ? Person(u) : Refused(answer);
                case "group" when id is { } groupId:
                    return Directory && await Group(groupId) is { } gr ? GroupRule(gr) : Refused(answer);
                case "unit" when id is { } unit:
                    return Directory && await Unit(unit) is { } un ? UnitRule(un) : Refused(answer);
                case "role" when id is { } roleId:
                    return Catalog.Roles.FirstOrDefault(r => r.Id == roleId) is { } role ? await RoleRule(role, actor.Unit) : Refused(answer);
                case "skill" when id is { } skillId:
                    return Catalog.Skills.FirstOrDefault(s => s.Id == skillId) is { } skill ? SkillRule(skill) : Refused(answer);
                case "step" when tail.Length > 0:
                    return context.Earlier.FirstOrDefault(e => e.Id == tail) is { } step ? SameAs(step) : Refused(answer);
            }
            if (colon >= 0 && id is not null) return Refused(answer);
            // the person's own words: looked up as the plan's kind, then as anything
            var r = await ByKind(Kind == ActorKinds.System ? ActorKinds.Role : Kind, answer, actor.Unit);
            if (r.Resolved) return r;
            _answerNote = $"«{PersianText.Clean(answer)}» هم پیدا نشد.";
            return null;
        }

        private ActorResolution? Refused(string answer)
        {
            _answerNote = "پاسخ پیشین در فهرست‌هایی که می‌بینید پیدا نشد.";
            return null;
        }

        private static ActorResolution Fixed(JsonObject rule, string display) => new() { Rule = rule, Display = display };

        // ---------------------------------------------------------------- kinds

        private async Task<ActorResolution> ByKind(string kind, string name, string? unit)
        {
            // «متقاضی», «خود کارمند»: whoever started the case, whatever kind the plan gave it
            if (kind is ActorKinds.Person or ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit && Pipeline.PlanParser.IsApplicant(name))
                kind = ActorKinds.Initiator;
            switch (kind)
            {
                case ActorKinds.Initiator:
                    return Fixed(new JsonObject { ["rule"] = "initiator" }, InitiatorText);
                case ActorKinds.InitiatorManager:
                    return Fixed(new JsonObject { ["rule"] = "initiatorManager" }, "مدیر مستقیم آغازکننده");
                case ActorKinds.PreviousManager:
                    return Fixed(new JsonObject { ["rule"] = "previousAssigneeManager" }, "مدیر انجام‌دهندهٔ مرحلهٔ پیش");
                case ActorKinds.ManagerChain:
                    return Chain(actor.Levels ?? 1);
                case ActorKinds.SameAs:
                    return SameAsStep();
                case ActorKinds.System:
                    return new ActorResolution { Display = "سامانه" };
                case ActorKinds.Person:
                    return await PersonByName(name, unit);
                case ActorKinds.Group:
                    return await GroupByName(name);
                case ActorKinds.Unit:
                    return await UnitByName(name);
                case ActorKinds.UnitManager:
                    return await UnitManagerByName(name, unit);
                case ActorKinds.Skill:
                    return SkillByName(name);
                default:
                    return await RoleByName(name, unit);
            }
        }

        private ActorResolution Chain(int levels)
        {
            var n = Math.Clamp(levels, 1, 5);
            if (levels is < 1 or > 5)
                _issues.Add(new ComposerIssue(ComposerIssue.Warning, $"زنجیرهٔ مدیران {Fa(levels)} سطح شدنی نیست؛ {Fa(n)} سطح گذاشته شد.", context.StepId));
            return Fixed(new JsonObject { ["rule"] = "managerChain", ["levels"] = n },
                n == 1 ? "مدیر مستقیم آغازکننده" : $"مدیر {Fa(n)} سطح بالاتر از آغازکننده");
        }

        // ---------------------------------------------------------------- sameAs

        private ActorResolution SameAsStep()
        {
            var want = (actor.Step ?? "").Trim();
            var step = want.Length == 0 ? null : context.Earlier.FirstOrDefault(e => string.Equals(e.Id, want, StringComparison.OrdinalIgnoreCase));
            if (step is null && want.Length == 0)
            {
                // «همان کسی که تأیید کرده بود»: the step named by its words
                var words = actor.Name ?? actor.Text;
                step = context.Earlier.Where(e => e.Kind is StepKinds.Task or StepKinds.Approval)
                    .Select(e => (e, s: ComposerText.ContainsWords(words, e.Name) ? 1 : ComposerText.Similarity(words, e.Name)))
                    .Where(x => x.s >= Near).OrderByDescending(x => x.s).Select(x => x.e).FirstOrDefault();
            }
            if (step is not null) return SameAs(step);
            if (want.Length > 0)
                // a step that is not before this one: the compiler tells it (same_as_later) with the step's name
                return Fixed(new JsonObject { ["rule"] = "sameAs", ["nodeId"] = "Activity_" + want }, $"انجام‌دهندهٔ مرحلهٔ «{want}»");
            var options = context.Earlier.Where(e => e.Kind is StepKinds.Task or StepKinds.Approval)
                .Select(e => new QuestionOption("step:" + e.Id, e.Name, "همان انجام‌دهنده")).Take(MaxOptions).ToList();
            options.Add(new QuestionOption("initiator", InitiatorText));
            return Ask($"«{Words}» انجام‌دهندهٔ کدام مرحلهٔ پیشین است؟", options, allowText: false);
        }

        private static ActorResolution SameAs(StepRef step) =>
            Fixed(new JsonObject { ["rule"] = "sameAs", ["nodeId"] = step.NodeId }, $"انجام‌دهندهٔ «{step.Name}»");

        // ---------------------------------------------------------------- people

        private async Task<ActorResolution> PersonByName(string name, string? unit)
        {
            var n = ComposerText.Name(name);
            // «بعد من تأیید می‌کنم»: whoever writes the description, whom they may always name
            if (ComposerText.Norm(name) == Reading.WriterText.Writer && await User(me.Id) is { } writer) return Person(writer);
            if (!Directory) return NoDirectory("شخص");
            if (n.Length == 0) return Ask($"«{Words}» کیست؟", [], allowText: true);
            var people = await Users(n);
            var ranked = Rank(people, p => p.DisplayName, n);
            var top = Top(ranked, p => p.DisplayName);
            // «آقای محمدی از اداره مالی»: the unit or the title the plan gives tells two namesakes apart
            if (top.Count > 1 && !string.IsNullOrWhiteSpace(unit ?? actor.Text))
            {
                var hint = unit ?? actor.Text;
                var narrowed = top.Where(p => (p.UnitName is { } un && (ComposerText.ContainsWords(hint, un) || ComposerText.ContainsWords(un, hint)))
                                              || (p.Title is { Length: > 0 } t && ComposerText.ContainsWords(hint, t))).ToList();
                if (narrowed.Count > 0) top = narrowed;
            }
            if (top.Count == 1) return Person(top[0]);
            if (top.Count > 1)
                return Ask($"منظور از «{Words}» کدام شخص است؟", top.Take(MaxOptions).Select(PersonOption).ToList(), allowText: true);
            // nobody by that name: maybe a role, a group or a unit was meant
            if (await Other(n, unit) is { } other) return other;
            var near = people.Select(p => (p, s: ComposerText.Similarity(p.DisplayName, n))).Where(x => x.s >= 0.3).OrderByDescending(x => x.s)
                .Take(MaxOptions).Select(x => PersonOption(x.p)).ToList();
            return Ask($"کسی به نام «{Words}» پیدا نشد؛ منظور کیست؟", near, allowText: true);
        }

        private static QuestionOption PersonOption(UserRow u) => new("user:" + u.Id, u.DisplayName, Detail(u));

        private static string? Detail(UserRow u) =>
            string.Join(" · ", new[] { u.Title, u.UnitName }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } d ? d : null;

        private static ActorResolution Person(UserRow u) => Fixed(
            new JsonObject { ["rule"] = "user", ["principals"] = new JsonArray(new JsonObject { ["type"] = "user", ["id"] = u.Id.ToString(), ["name"] = u.DisplayName }) },
            Detail(u) is { } d ? $"{u.DisplayName} ({d})" : u.DisplayName);

        /// <summary>Active people whose name holds a word of the phrase, or comes near it (through the trigram index of migration 0261:
        /// <c>%</c> finds the near names there, the similarity keeps the threshold whatever pg_trgm's setting), the nearest first. A word
        /// of three letters at least: a shorter one gives the index no trigram to look up, so every person was read, and it is a part of
        /// many names (the «به» of «به‌روزی» in every «بهرام»), which filled the two hundred kept.</summary>
        private async Task<List<UserRow>> Users(string n)
        {
            var words = n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3).ToArray();
            return [.. await db.Query<UserRow>("""
                select u.id, u.display_name, u.title, ou.name as unit_name
                from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
                where u.deleted_at is null and u.status = 'active'
                  and (core.fa_normalize(u.display_name) like any (@patterns)
                       or core.fa_normalize(u.display_name) % @n and similarity(core.fa_normalize(u.display_name), @n) > 0.3)
                order by similarity(core.fa_normalize(u.display_name), @n) desc, u.display_name, u.id
                limit 200
                """, new { patterns = words.Select(w => "%" + Like(w) + "%").ToArray(), n }, ct)];
        }

        /// <summary>The one active person whose whole name (two words at least) the words hold: a run of them, through the index on names.</summary>
        private async Task<UserRow?> NamedInFull(string words)
        {
            var t = ComposerText.Norm(words);
            if (t.Split(' ').Length < 2) return null;
            var rows = await db.Query<UserRow>("""
                select u.id, u.display_name, u.title, ou.name as unit_name
                from unnest(@runs) r(said)
                cross join lateral (
                  select x.id, x.display_name, x.title, x.org_unit_id from iam.users x
                  where core.fa_normalize(btrim(x.display_name)) = r.said and x.deleted_at is null and x.status = 'active'
                    and position(' ' in btrim(x.display_name)) > 0
                  limit 3) u
                left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
                limit 3
                """, new { runs = Runs(t, 2, NameWords) }, ct);
            return rows.Where(u => ComposerText.ContainsWords(t, u.DisplayName)).ToList() is [var one] ? one : null;
        }

        private async Task<UserRow?> User(Guid id) => await db.One<UserRow>("""
            select u.id, u.display_name, u.title, ou.name as unit_name
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
            where u.id = @id and u.deleted_at is null and u.status = 'active'
            """, new { id }, ct);

        // ---------------------------------------------------------------- groups

        private async Task<ActorResolution> GroupByName(string name)
        {
            if (!Directory) return NoDirectory("گروه");
            var n = ComposerText.Name(name);
            var groups = await Groups();
            var top = Top(Rank(groups, x => x.Name, n), x => x.Name);
            if (top.Count == 1) return GroupRule(top[0]);
            if (top.Count > 1) return Ask($"منظور از «{Words}» کدام گروه است؟", top.Take(MaxOptions).Select(GroupOption).ToList(), allowText: true);
            if (await Other(n, actor.Unit, skip: ActorKinds.Group) is { } other) return other;
            return Ask($"گروهی به نام «{Words}» پیدا نشد؛ کدام گروه؟", Nearest(groups, x => x.Name, n).Select(GroupOption).ToList(), allowText: true);
        }

        private static QuestionOption GroupOption(NamedRow g) => new("group:" + g.Id, g.Name, g.Detail);

        private ActorResolution GroupRule(NamedRow g)
        {
            var principal = new JsonObject { ["type"] = "group", ["id"] = g.Id.ToString(), ["name"] = g.Name };
            var display = ComposerText.Norm(g.Name).StartsWith(ComposerText.Norm("گروه"), StringComparison.Ordinal) ? g.Name : "گروه " + g.Name;
            return Picked(principal, display);
        }

        /// <summary>Candidates who claim the task, or one picked by turns or by load (<see cref="PlanActor.Pick"/>).</summary>
        private ActorResolution Picked(JsonObject principal, string display)
        {
            var pick = (actor.Pick ?? "").Trim();
            if (pick is "roundRobin" or "leastLoaded")
                return Fixed(new JsonObject { ["rule"] = pick, ["principals"] = new JsonArray(principal) },
                    display + (pick == "roundRobin" ? " (به نوبت)" : " (کم‌کارترین)"));
            return Fixed(new JsonObject { ["rule"] = "candidates", ["principals"] = new JsonArray(principal) }, display);
        }

        private async Task<List<NamedRow>> Groups() => [.. await db.Query<NamedRow>(
            "select id, name, description as detail from iam.groups where deleted_at is null order by name, id limit 2000", ct: ct)];

        private async Task<NamedRow?> Group(Guid id) => await db.One<NamedRow>(
            "select id, name, description as detail from iam.groups where id = @id and deleted_at is null", new { id }, ct);

        // ---------------------------------------------------------------- units

        private async Task<ActorResolution> UnitByName(string name)
        {
            if (!Directory) return NoDirectory("واحد");
            var n = ComposerText.Name(name);
            var units = await Units();
            var top = Top(Rank(units, u => u.Name, n), u => u.Name);
            if (top.Count == 1) return UnitRule(top[0]);
            if (top.Count > 1) return Ask($"منظور از «{Words}» کدام واحد است؟", top.Take(MaxOptions).Select(UnitOption).ToList(), allowText: true);
            if (await Other(n, actor.Unit, skip: ActorKinds.Unit) is { } other) return other;
            return Ask($"واحدی به نام «{Words}» پیدا نشد؛ کدام واحد؟", Nearest(units, u => u.Name, n).Select(UnitOption).ToList(), allowText: true);
        }

        private QuestionOption UnitOption(UnitRow u) => new("unit:" + u.Id, u.Name, KindLabel(u.Kind));

        private ActorResolution UnitRule(UnitRow u) =>
            Picked(new JsonObject { ["type"] = "org_unit", ["id"] = u.Id.ToString(), ["name"] = u.Name }, $"کارکنان {u.Name}");

        private async Task<ActorResolution> UnitManagerByName(string name, string? unit)
        {
            // «مدیر واحد» alone, «مدیر واحد متقاضی»: the initiator's unit; a kind: the nearest unit of that kind above them
            var text = !string.IsNullOrWhiteSpace(unit) ? unit! : name;
            var n = Strip(ComposerText.Name(text), Chiefs);
            n = Strip(n, OfNoKind);
            if (n.Length == 0 || InitiatorWords.Contains(n) || n.Split(' ').All(InitiatorWords.Contains)) return await OwnHead(null);
            if (KindOf(n) is { } kind) return await OwnHead(kind);
            if (!Directory) return NoDirectory("واحد");
            var units = await Units();
            var top = Top(Rank(units, u => u.Name, n), u => u.Name);
            if (top.Count == 1) return UnitManagerOf(top[0]);
            var options = (top.Count > 1 ? top : Nearest(units, u => u.Name, n)).Take(MaxOptions - 1)
                .Select(u => new QuestionOption("unitManager:" + u.Id, "مدیر " + u.Name, KindLabel(u.Kind))).ToList();
            options.Add(new QuestionOption("unitManager", "مدیر واحد آغازکننده"));
            return Ask(top.Count > 1 ? $"منظور از «{Words}» مدیر کدام واحد است؟" : $"واحد «{PersianText.Clean(text)}» پیدا نشد؛ مدیر کدام واحد؟",
                options, allowText: true);
        }

        private ActorResolution UnitManagerOf(UnitRow u)
        {
            var r = Fixed(new JsonObject { ["rule"] = "unitManager", ["unitFrom"] = "fixed", ["unitId"] = u.Id.ToString(), ["unitName"] = u.Name },
                $"مدیر {u.Name}");
            if (u.ManagerId is null)
                _issues.Add(new ComposerIssue(ComposerIssue.Warning, $"برای «{u.Name}» مدیری در نمودار سازمانی تعریف نشده است.", context.StepId));
            return r;
        }

        /// <summary>
        /// Whoever heads the unit whoever starts works in, or the nearest unit of a kind at or above it. Where some units have nobody there, the requests of their people stop at the
        /// step: those units are named, to whoever may browse the directory.
        /// </summary>
        private async Task<ActorResolution> OwnHead(string? kind)
        {
            if (Directory && await WithoutHead(kind) is var lacking)
            {
                void Tell(int count, string lack)
                {
                    if (count > 0) _issues.Add(new ComposerIssue(ComposerIssue.Warning, $"{lack}؛ {Stops(count > 1 ? "آن‌ها" : "آن")}.", context.StepId, NoHead));
                }
                Tell(lacking.WithoutCount, InNone(lacking, kind));
                Tell(lacking.EmptyCount, $"برای {Some(lacking.Empty, lacking.EmptyCount)} مدیری در نمودار سازمانی تعریف نشده است");
            }
            var rule = new JsonObject { ["rule"] = "unitManager", ["unitFrom"] = "initiator" };
            if (kind is not null) rule["unitKind"] = kind;
            return Fixed(rule, OwnHeadText(kind));
        }

        private static string OwnHeadText(string? kind) => kind is null ? "مدیر واحد آغازکننده" : $"مدیر نزدیک‌ترین «{KindLabel(kind)}» بالای آغازکننده";

        /// <summary>What becomes of the requests of these units' people («s3.escalation»: whom the step's being late is told to).</summary>
        private string Stops(string units) => context.StepId.Contains('.') ? $"اگر کارِ درخواست کارکنان {units} دیر شود کسی باخبر نمی‌شود" : $"درخواست کارکنان {units} در این مرحله می‌ماند";

        /// <summary>«شعبه ونک» در هیچ «اداره»ای نیست.</summary>
        private static string InNone(Headless lacking, string? kind) => $"{Some(lacking.Without, lacking.WithoutCount)} در هیچ «{KindLabel(kind)}»ای {(lacking.WithoutCount > 1 ? "نیستند" : "نیست")}";

        /// <summary>A few names and how many more: «شعبه بازار»، «شعبه ونک» و ۳ واحد دیگر.</summary>
        private static string Some(string[] names, int count) => count <= names.Length ? Compile.CompileText.Quoted(names)
            : $"{string.Join("، ", names.Select(n => $"«{n}»"))} و {Fa(count - names.Length)} واحد دیگر";

        /// <summary>Looks for the heads as the engine does (<c>AssignmentResolver</c>): the nearest unit of the kind on a unit's path, itself first, and its head an active person.</summary>
        private async Task<Headless> WithoutHead(string? kind)
        {
            if (headless.TryGetValue(kind ?? "", out var known)) return known;
            var rows = (await db.Query<HeadlessRow>("""
                with lacking as (
                  select distinct h.id is null as without, coalesce(h.id, me.id) as id, coalesce(h.name, me.name) as name
                  from iam.org_units me
                  left join lateral (
                    select ou.id, ou.name, ou.manager_id, ou.deleted_at from unnest(me.path) with ordinality as p(id, ord) join iam.org_units ou on ou.id = p.id
                    where case when @kind::text is null then ou.id = me.id else ou.kind = @kind end order by p.ord desc limit 1) h on true
                  where me.deleted_at is null
                    and exists (select 1 from iam.users u where u.org_unit_id = me.id and u.status = 'active' and u.deleted_at is null)
                    and not exists (select 1 from iam.users m where m.id = h.manager_id and h.deleted_at is null and m.status = 'active' and m.deleted_at is null))
                select without, count(*)::int as count, (array_agg(name order by name, id))[1:4] as names from lacking group by without
                """, new { kind }, ct)).ToList();
            var (without, empty) = (rows.Find(r => r.Without), rows.Find(r => !r.Without));
            return headless[kind ?? ""] = new Headless(without?.Names ?? [], without?.Count ?? 0, empty?.Names ?? [], empty?.Count ?? 0);
        }

        private async Task<List<UnitRow>> Units() => [.. await db.Query<UnitRow>(
            "select id, name, kind, manager_id from iam.org_units where deleted_at is null order by name, id limit 5000", ct: ct)];

        private async Task<UnitRow?> Unit(Guid id) => await db.One<UnitRow>(
            "select id, name, kind, manager_id from iam.org_units where id = @id and deleted_at is null", new { id }, ct);

        /// <summary>The unit kind a word names: a stored kind or its Persian name («شعبه» → branch).</summary>
        private string? KindOf(string text)
        {
            var n = ComposerText.Norm(text);
            if (n.Length == 0) return null;
            foreach (var k in Catalog.UnitKinds)
            {
                if (ComposerText.Norm(k) == n) return k;
                if (KindLabels.TryGetValue(k, out var labels) && labels.Any(l => ComposerText.Norm(l) == n)) return k;
            }
            return null;
        }

        // ---------------------------------------------------------------- roles

        private async Task<ActorResolution> RoleByName(string name, string? unit)
        {
            // «مدیر مالی حسین موسوی»: a person named in full in the words, or right after them, is that person
            if (Directory && await NamedInFull(Words + " " + PersianText.Clean(actor.After)) is { } named) return Person(named);
            var n = ComposerText.Name(name);
            var (roles, rest) = FindRole(n);
            // «مدیر منابع انسانی خانم رضایی»: the one called so whose title is that
            if (roles.Count == 1 && Directory && await Titled(roles[0], rest + " " + actor.After) is { } titled) return Person(titled);
            if (roles.Count == 1) return await RoleRule(roles[0], !string.IsNullOrWhiteSpace(unit) ? unit : rest);
            if (roles.Count > 1)
                return Ask($"منظور از «{Words}» کدام سمت است؟", roles.Take(MaxOptions).Select(RoleOption).ToList(), allowText: true);
            if (await Other(n, unit, skip: ActorKinds.Role) is { } other) return other;
            var near = Nearest(Catalog.Roles, r => r.Name, n).Select(RoleOption).ToList();
            // «مدیر بخش»، «رئیس اداره» where no job is called so: whoever heads the unit the one who started works in
            if (string.IsNullOrWhiteSpace(unit) && n.Split(' ') is [var chief, var place] && Strip(chief, Chiefs).Length == 0 && (Strip(place, OfNoKind).Length == 0 ? "" : KindOf(place)) is { } kind)
            {
                // («رئیس اداره» where some work in no «اداره», as in a branch: who does it for them is asked, not taken to be nobody)
                if (kind.Length > 0 && (Directory ? await WithoutHead(kind) : null) is not { WithoutCount: 0 } and var lacking)
                {
                    return Ask($"سمتی به نام «{Words}» پیدا نشد{(lacking is null ? "" : " و " + InNone(lacking, kind))}؛ منظور کیست؟",
                    [
                        .. near.Take(MaxOptions - 2), new QuestionOption("unitManager", OwnHeadText(null), "واحد او از هر نوعی که باشد"),
                        new QuestionOption("unitManager:" + kind, OwnHeadText(kind), lacking is null ? null : Stops(Some(lacking.Without, lacking.WithoutCount))),
                    ], allowText: true);
                }
                var head = await UnitManagerByName(n, null);
                _issues.Add(new ComposerIssue(ComposerIssue.Info, $"سمتی به نام «{Words}» تعریف نشده است؛ «{head.Display}» گرفته شد.", context.StepId));
                return head;
            }
            return Ask($"سمتی به نام «{Words}» پیدا نشد؛ منظور کدام سمت است؟", near, allowText: true);
        }

        /// <summary>
        /// The one active person whose family name the words hold and whose own title is the role's name; null for none or several. By what
        /// the directory shows everyone who may browse it: who <em>holds</em> a role is the organisation chart's (ManageOrgChart,
        /// ManageUsers), and finding a name here would confirm it to anybody.
        /// </summary>
        private async Task<UserRow?> Titled(CatalogRole role, string words)
        {
            var said = ComposerText.Norm(words);
            if (said.Length == 0) return null;
            // (a run of the words, through the index on family names)
            var named = await db.Query<UserRow>("""
                select u.id, u.display_name, u.title, ou.name as unit_name
                from unnest(@runs) r(said)
                cross join lateral (
                  select x.id, x.display_name, x.title, x.org_unit_id from iam.users x
                  where core.fa_normalize(substring(btrim(x.display_name) from position(' ' in btrim(x.display_name)) + 1)) = r.said
                    and x.deleted_at is null and x.status = 'active' and position(' ' in btrim(x.display_name)) > 0 and btrim(coalesce(x.title, '')) <> ''
                  limit 200) u
                left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
                order by u.display_name, u.id limit 200
                """, new { runs = Runs(said, 1, NameWords - 1) }, ct);
            return named.Where(u => ComposerText.Words(u.DisplayName) is { Length: > 1 } name && ComposerText.ContainsWords(said, string.Join(' ', name[1..]))
                && (ComposerText.ContainsWords(u.Title, role.Name) || ComposerText.ContainsWords(role.Name, u.Title))).ToList() is [var one] ? one : null;
        }

        /// <summary>
        /// The roles a phrase names, and the words left over: the whole phrase first; else the phrase without trailing words
        /// that place it («کارشناس اعتبارات شعبه» → «کارشناس اعتبارات», «شعبه»; «رئیس شعبهٔ متقاضی» → «رئیس شعبه»,
        /// «متقاضی»); else roles contained in it or containing it; else near ones.
        /// </summary>
        private (List<CatalogRole> Roles, string? Left) FindRole(string n)
        {
            if (n.Length == 0) return ([], null);
            var words = n.Split(' ');
            for (var cut = words.Length; cut >= 1; cut--)
            {
                var head = string.Join(' ', words[..cut]);
                var exact = Catalog.Roles.Where(r => Same(r.Name, head) || Same(r.Code, head)).ToList();
                if (exact.Count > 0) return (exact, cut < words.Length ? string.Join(' ', words[cut..]) : null);
            }
            var top = Top(Rank(Catalog.Roles, r => r.Name, n), r => r.Name);
            return (top, null);
        }

        /// <summary>A role to choose; who holds it (nobody, one unit, many) only for someone who may browse the directory.</summary>
        private QuestionOption RoleOption(CatalogRole r) => new("role:" + r.Id, r.Name,
            !Directory ? null : r.Holders == 0 ? "کسی این سمت را ندارد" : r.Units > 1 ? "در چند واحد" : "در یک واحد");

        private async Task<ActorResolution> RoleRule(CatalogRole role, string? where)
        {
            var roleId = role.Id.ToString();
            var pick = (actor.Pick ?? "").Trim();
            var w = ComposerText.Norm(where);
            if (w.Length > 0 && !(InitiatorWords.Contains(w) || w.Split(' ').All(InitiatorWords.Contains)))
            {
                // a kind of unit («شعبه»), maybe with the initiator's words around it («شعبهٔ متقاضی»)
                var kindWords = w.Split(' ').Where(x => !InitiatorWords.Contains(x)).ToArray();
                if (KindOf(string.Join(' ', kindWords)) is { } kind)
                {
                    // «کارشناس منابع انسانی (اداره)»: a role held in one unit of that kind only is that unit's, not the
                    // initiator's — unless the words say the initiator's («شعبهٔ متقاضی»)
                    if (Directory && role.Units == 1 && kindWords.Length == w.Split(' ').Length
                        && await OnlyUnit(role.Id) is { } only && only.Kind == kind)
                        return Picked(new JsonObject { ["type"] = "role", ["id"] = roleId, ["name"] = role.Name, ["unitId"] = only.Id.ToString(), ["unitName"] = only.Name },
                            $"سمت {role.Name} ({only.Name})");
                    var rule = new JsonObject { ["rule"] = "roleInUnit", ["unitFrom"] = "initiator", ["unitKind"] = kind, ["roleId"] = roleId, ["roleName"] = role.Name };
                    if (pick == "leastLoaded") rule["pick"] = "leastLoaded";
                    NoHolder(role);
                    return Fixed(rule, $"سمت {role.Name} در نزدیک‌ترین «{KindLabel(kind)}» بالای آغازکننده");
                }
                // a unit by name («کارشناس حقوقی اداره حقوقی»)
                if (Directory)
                {
                    var units = await Units();
                    var top = Top(Rank(units, u => u.Name, w), u => u.Name);
                    if (top.Count == 1)
                    {
                        var u = top[0];
                        var rule = new JsonObject
                        {
                            ["rule"] = "roleInUnit", ["unitFrom"] = "fixed", ["unitId"] = u.Id.ToString(), ["unitName"] = u.Name,
                            ["roleId"] = roleId, ["roleName"] = role.Name,
                        };
                        if (pick == "leastLoaded") rule["pick"] = "leastLoaded";
                        if (!await HoldsIn(role.Id, u.Id))
                            _issues.Add(new ComposerIssue(ComposerIssue.Warning, $"کسی سمت «{role.Name}» را در «{u.Name}» ندارد.", context.StepId));
                        return Fixed(rule, $"سمت {role.Name} در {u.Name}");
                    }
                }
                _issues.Add(new ComposerIssue(ComposerIssue.Info,
                    $"«{PersianText.Clean(where!)}» برای سمت «{role.Name}» واحد یا نوع واحد شناخته‌شده‌ای نیست؛ سمت بدون آن پیدا شد.", context.StepId));
            }
            // without the directory the holders are not the person's to know: the nearest holder above the initiator
            if (w.Length > 0 || role.Units > 1 || role.Holders == 0 || !Directory)
            {
                NoHolder(role);
                var rule = new JsonObject { ["rule"] = "initiatorRole", ["roleId"] = roleId, ["roleName"] = role.Name };
                if (pick == "leastLoaded") rule["pick"] = "leastLoaded";
                return Fixed(rule, $"سمت {role.Name} (نزدیک‌ترین واحد بالای آغازکننده)");
            }
            // held in one unit only: its holders there claim the task
            var unitId = await db.Scalar<Guid?>("""
                select ur.org_unit_id from iam.user_roles ur join iam.users u on u.id = ur.user_id and u.status = 'active' and u.deleted_at is null
                where ur.role_id = @id and (ur.valid_to is null or ur.valid_to > now()) limit 1
                """, new { id = role.Id }, ct);
            var principal = new JsonObject { ["type"] = "role", ["id"] = roleId, ["name"] = role.Name };
            var unitName = "";
            if (unitId is { } uid)
            {
                principal["unitId"] = uid.ToString();
                if (Directory && await Unit(uid) is { } u) { principal["unitName"] = u.Name; unitName = u.Name; }
            }
            return Picked(principal, unitName.Length > 0 ? $"سمت {role.Name} ({unitName})" : $"سمت {role.Name}");
        }

        /// <summary>The unit of a role's holders when they all sit in one.</summary>
        private async Task<UnitRow?> OnlyUnit(Guid roleId) => await db.One<UnitRow>("""
            select ou.id, ou.name, ou.kind, ou.manager_id from iam.org_units ou
            where ou.deleted_at is null and ou.id = (
              select min(ur.org_unit_id::text)::uuid from iam.user_roles ur join iam.users u on u.id = ur.user_id and u.status = 'active' and u.deleted_at is null
              where ur.role_id = @roleId and (ur.valid_to is null or ur.valid_to > now()))
            """, new { roleId }, ct);

        private void NoHolder(CatalogRole role)
        {
            if (role.Holders == 0 && Directory)
                _issues.Add(new ComposerIssue(ComposerIssue.Warning, $"کسی این سمت را ندارد: «{role.Name}»؛ تا کسی آن را نگیرد این مرحله کارتابلی ندارد.", context.StepId));
        }

        private async Task<bool> HoldsIn(Guid roleId, Guid unitId) => await db.Scalar<bool>("""
            select exists (select 1 from iam.user_roles ur join iam.users u on u.id = ur.user_id and u.status = 'active' and u.deleted_at is null
                           where ur.role_id = @roleId and (ur.org_unit_id = @unitId or ur.org_unit_id is null) and (ur.valid_to is null or ur.valid_to > now()))
            """, new { roleId, unitId }, ct);

        // ---------------------------------------------------------------- skills

        private ActorResolution SkillByName(string name)
        {
            var n = Strip(ComposerText.Name(name), ["مهارت", "دارای", "دارنده", "با"]);
            var top = Top(Rank(Catalog.Skills, s => s.Name, n), s => s.Name);
            if (top.Count == 1) return SkillRule(top[0]);
            if (top.Count > 1) return Ask($"منظور از «{Words}» کدام مهارت است؟", top.Take(MaxOptions).Select(SkillOption).ToList(), allowText: true);
            return Ask($"مهارتی به نام «{Words}» پیدا نشد؛ کدام مهارت؟",
                Nearest(Catalog.Skills, s => s.Name, n).Select(SkillOption).ToList(), allowText: true);
        }

        private static QuestionOption SkillOption(CatalogSkill s) => new("skill:" + s.Id, s.Name);

        private ActorResolution SkillRule(CatalogSkill s)
        {
            var level = Math.Clamp(actor.Kind == ActorKinds.Skill ? actor.Levels ?? 1 : 1, 1, 5);
            var rule = new JsonObject
            {
                ["rule"] = "skill",
                ["skills"] = new JsonArray(new JsonObject { ["skillId"] = s.Id.ToString(), ["name"] = s.Name, ["minLevel"] = level }),
            };
            if ((actor.Pick ?? "").Trim() == "claim") rule["pick"] = "queue";
            return Fixed(rule, level > 1 ? $"دارندهٔ مهارت {s.Name} (سطح {Fa(level)} به بالا)" : $"دارندهٔ مهارت {s.Name}");
        }

        // ---------------------------------------------------------------- the other kinds

        /// <summary>A name that is not what the plan said it was, found exactly as another kind (a role written as a person …),
        /// with a note: only exact names, never a guess.</summary>
        private async Task<ActorResolution?> Other(string n, string? unit, string? skip = null)
        {
            if (n.Length == 0) return null;
            if (skip != ActorKinds.Role)
            {
                var (roles, rest) = FindRole(n);
                if (roles.Count == 1 && (Same(roles[0].Name, n) || rest is not null))
                    return Noted(await RoleRule(roles[0], unit ?? rest), "سمت");
            }
            if (!Directory) return null;
            if (skip != ActorKinds.Group)
            {
                var (groups, bare) = (await Groups(), Strip(n, Leading));
                if (groups.Where(g => Same(Strip(ComposerText.Norm(g.Name), Leading), bare)).ToList() is [var group]) return Noted(GroupRule(group), "گروه");
                // «کارپرداز خرید می‌کند» where the group is «کارپردازان»: one of them
                if (groups.Where(g => ComposerText.OneOfMany(bare, Strip(ComposerText.Norm(g.Name), Leading))).ToList() is [var many]) return Noted(GroupRule(many), "گروه");
            }
            if (skip != ActorKinds.Unit && (await Units()).Where(u => Same(Strip(ComposerText.Norm(u.Name), Leading), Strip(n, Leading))).ToList() is [var unitRow])
                return Noted(UnitRule(unitRow), "واحد");
            return null;
        }

        private ActorResolution Noted(ActorResolution r, string kind)
        {
            if (r.Resolved)
                _issues.Add(new ComposerIssue(ComposerIssue.Info, $"«{Words}» به‌عنوان {kind} «{r.Display}» شناخته شد.", context.StepId));
            return r;
        }

        // ---------------------------------------------------------------- questions

        private ActorResolution NoDirectory(string what) => Ask(
            $"«{Words}» ({what}) را نمی‌توان پیدا کرد: جستجوی کاربران، گروه‌ها و واحدها برای شما باز نیست. انجام‌دهنده را از گزینه‌ها برگزینید یا بعداً در طراح فرایند تعیین کنید.",
            [.. Catalog.Roles.Select(r => (r, s: ComposerText.Similarity(r.Name, LookupName))).OrderByDescending(x => x.s)
                .Take(MaxOptions - 2).Select(x => RoleOption(x.r)),
             new QuestionOption("initiatorManager", "مدیر مستقیم آغازکننده"), new QuestionOption("initiator", InitiatorText)],
            allowText: false);

        private ActorResolution Ask(string text, List<QuestionOption> options, bool allowText) => new()
        {
            Display = Words,
            Question = new ComposerQuestion
            {
                Id = "actor:" + context.StepId, Kind = "actor", Text = text, Options = options, AllowText = allowText, Required = true,
            },
        };

        // ---------------------------------------------------------------- matching

        private static bool Same(string? a, string? b) => ComposerText.Norm(a) is { Length: > 0 } x && x == ComposerText.Norm(b);

        /// <summary>Candidates in tiers: exact names; else names containing the phrase or contained in it (whole words, the
        /// leading «گروه/واحد» ignored); else names above <see cref="Near"/>. Each with its tier and score.</summary>
        private static List<(T Item, int Tier, double Score)> Rank<T>(IEnumerable<T> items, Func<T, string> name, string n)
        {
            var list = new List<(T, int, double)>();
            if (n.Length == 0) return list;
            var bare = Strip(n, Leading);
            foreach (var item in items)
            {
                var full = ComposerText.Norm(name(item));
                if (full.Length == 0) continue;
                var stripped = Strip(full, Leading);
                if (full == n || (bare.Length > 0 && stripped == bare)) list.Add((item, 0, 1));
                else if (ComposerText.ContainsWords(full, n) || ComposerText.ContainsWords(n, full)
                         || (bare.Length > 0 && (ComposerText.ContainsWords(stripped, bare) || ComposerText.ContainsWords(bare, stripped))))
                    list.Add((item, 1, ComposerText.Similarity(full, n)));
                else if (Math.Max(ComposerText.Similarity(full, n), ComposerText.Similarity(stripped, bare)) is var s && s >= Near)
                    // («معاون شعب» — of all the branches — is not «معاون شعبه»: a letter apart, and somebody else: asked)
                    list.Add((item, 2, ComposerText.OneBranch(full) != ComposerText.OneBranch(n) ? Math.Min(s, Sure - 0.01) : s));
            }
            return list;
        }

        /// <summary>The best tier's items. A near name (trigram, tier 2) is taken only when it is very near
        /// (<see cref="Sure"/>) and clearly ahead of the next, with a note; otherwise nothing, so the person is asked.</summary>
        private List<T> Top<T>(List<(T Item, int Tier, double Score)> ranked, Func<T, string>? name = null)
        {
            if (ranked.Count == 0) return [];
            var tier = ranked.Min(r => r.Tier);
            var best = ranked.Where(r => r.Tier == tier).OrderByDescending(r => r.Score).ToList();
            if (tier < 2) return best.Select(b => b.Item).ToList();
            if (best[0].Score >= Sure && (best.Count == 1 || best[0].Score - best[1].Score >= 0.1))
            {
                if (name is not null)
                    _issues.Add(new ComposerIssue(ComposerIssue.Info, $"«{Words}» همان «{name(best[0].Item)}» دانسته شد.", context.StepId));
                return [best[0].Item];
            }
            return [];
        }

        private static List<T> Nearest<T>(IEnumerable<T> items, Func<T, string> name, string n) =>
            [.. items.Select(i => (i, s: ComposerText.Similarity(name(i), n))).Where(x => x.s >= 0.25).OrderByDescending(x => x.s).Take(MaxOptions).Select(x => x.i)];
    }

    // ================================================================== hints

    public async Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default)
    {
        if (max <= 0 || string.IsNullOrWhiteSpace(text)) return [];
        var directory = await ViewsDirectory(who, ct);
        var found = new List<(DirectoryHint Hint, double Score)>();
        var said = new Mentions(text);
        var roles = await db.Query<CatalogRole>("""
            select r.id, r.code, r.name,
                   count(distinct u.id)::int as holders,
                   count(distinct coalesce(ur.org_unit_id, '00000000-0000-0000-0000-000000000000'::uuid)) filter (where u.id is not null)::int as units
            from iam.roles r
            left join iam.user_roles ur on ur.role_id = r.id and (ur.valid_to is null or ur.valid_to > now())
            left join iam.users u on u.id = ur.user_id and u.status = 'active' and u.deleted_at is null
            group by r.id, r.code, r.name
            """, ct: ct);
        foreach (var r in roles)
            if (said.Of(r.Name) is var s and > 0)
                found.Add((new DirectoryHint("role", r.Name, !directory ? null : r.Holders == 0 ? "کسی ندارد" : r.Units > 1 ? "در چند واحد" : "در یک واحد"), s + 0.02));
        foreach (var s in await db.Query<NamedRow>("select id, name, category as detail from iam.skills where deleted_at is null", ct: ct))
            if (said.Of(s.Name) is var sc and > 0) found.Add((new DirectoryHint("skill", s.Name), sc));
        foreach (var k in await db.Query<string>("select distinct kind from iam.org_units where deleted_at is null and kind is not null", ct: ct))
        {
            var label = KindLabel(k);
            if (said.Of(label) is var sc and > 0) found.Add((new DirectoryHint("unitKind", label, k), sc));
        }
        if (directory)
        {
            foreach (var g in await db.Query<NamedRow>("select id, name, description as detail from iam.groups where deleted_at is null limit 2000", ct: ct))
                if (said.Of(g.Name) is var sc and > 0) found.Add((new DirectoryHint("group", g.Name), sc));
            foreach (var u in await db.Query<UnitRow>("select id, name, kind, manager_id from iam.org_units where deleted_at is null limit 5000", ct: ct))
                if (said.Of(u.Name) is var sc and > 0) found.Add((new DirectoryHint("unit", u.Name, KindLabel(u.Kind)), sc));
        }
        return [.. found.OrderByDescending(f => f.Score).ThenBy(f => f.Hint.Name, StringComparer.Ordinal)
            .DistinctBy(f => (f.Hint.Kind, f.Hint.Name)).Take(max).Select(f => f.Hint)];
    }

    /// <summary>Whether the person may find people, groups and units by name: the snapshot's rule (<see cref="ComposerCatalog.ViewsDirectory"/>),
    /// so an API token learns nothing of the directory from what a draft reads or a prompt holds.</summary>
    private async Task<bool> ViewsDirectory(UserContext who, CancellationToken ct) =>
        ComposerCatalog.ViewsDirectory(who, who.User is null && !who.IsSystem ? Perm.None : await access.Global(who, ct));

    /// <summary>Most people named in full in one description.</summary>
    private const int MaxNamed = 50;

    public async Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var directory = await ViewsDirectory(who, ct);
        var found = new List<DirectoryHint>();
        foreach (var name in await db.Query<string>("select name from iam.roles order by name, id limit 2000", ct: ct)) found.Add(new DirectoryHint("role", name));
        foreach (var name in await db.Query<string>("select name from iam.skills where deleted_at is null order by name, id limit 2000", ct: ct)) found.Add(new DirectoryHint("skill", name));
        if (!directory) return found;
        // a group or a unit is worth reading by when the text holds a word that tells it from the others («ونک», not «شعبه»)
        var words = ComposerText.Words(text).ToHashSet(StringComparer.Ordinal);
        // («کارشناس حقوقی ستاد»: «ستاد مرکزی», whose words tell it from none, is called by its first)
        bool Said(string name) => ComposerText.Words(name) is { Length: > 0 } parts
            && (parts.All(p => Common.Contains(p)) ? parts.All(words.Contains) || parts[0] == "ستاد" && words.Contains(parts[0]) : parts.Any(p => p.Length > 1 && !Common.Contains(p) && (words.Contains(p) || words.Any(w => w.Length > 3 && p.Length > 3 && (w.StartsWith(p, StringComparison.Ordinal) || Near1(w, p))))));
        foreach (var name in await db.Query<string>("select name from iam.groups where deleted_at is null order by name, id limit 2000", ct: ct))
            if (Said(name)) found.Add(new DirectoryHint("group", name));
        foreach (var name in await db.Query<string>("select name from iam.org_units where deleted_at is null order by name, id limit 5000", ct: ct))
            if (Said(name)) found.Add(new DirectoryHint("unit", name));
        // (a shared name is one name: the directory asks which of them is meant; each run of the text's words through the index on names)
        var t = ComposerText.Norm(text);
        found.AddRange((await db.Query<string>("""
            select distinct u.name from unnest(@runs) r(said)
            cross join lateral (
              select btrim(x.display_name) as name from iam.users x
              where core.fa_normalize(btrim(x.display_name)) = r.said and x.deleted_at is null and x.status = 'active'
                and position(' ' in btrim(x.display_name)) > 0
              limit @max) u
            order by 1 limit @max
            """, new { runs = Runs(t, 2, NameWords), max = MaxNamed }, ct)).Where(n => ComposerText.ContainsWords(t, n)).Select(n => new DirectoryHint("person", n)));
        return found;
    }

    /// <summary>Most words of a name the directory finds said in a text (a person's whole name; a family name has one fewer).</summary>
    private const int NameWords = 8;

    /// <summary>
    /// The runs of <paramref name="from"/> to <paramref name="to"/> words of a text in the search form, each once: what a name said in it can
    /// be. A name is found by being one of them (a lookup per run, <c>cross join lateral</c> with <c>= r.said</c>, through the indexes of
    /// migration 0261 — a plain <c>= any</c> of thousands of runs is planned as a read of every person), so a step or a text costs what its
    /// words do, however many people the organisation has.
    /// </summary>
    private static string[] Runs(string norm, int from, int to)
    {
        var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var runs = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < words.Length; i++)
            for (var n = from; n <= to && i + n <= words.Length; n++)
                runs.Add(string.Join(' ', words, i, n));
        return [.. runs];
    }

    /// <summary>Words units and groups have in common.</summary>
    private static readonly HashSet<string> Common = [.. new[] { "اداره", "واحد", "بخش", "دایره", "گروه", "تیم", "شعبه", "شعب", "مدیریت", "امور", "معاونت", "دفتر", "کمیته", "کمیسیون",
        "ستاد", "مرکز", "مرکزی", "بانک", "و", "کارشناسان", "منطقه", "استان", "سرپرستی", "کل", "میز" }.Select(ComposerText.Norm)];

    /// <summary>One letter more, less or other: a word misspelt.</summary>
    private static bool Near1(string a, string b) =>
        a.Length > 4 && b.Length > 4 && a[0] == b[0] && Math.Abs(a.Length - b.Length) <= 1 && ComposerText.Similarity(a, b) >= 0.6;

    /// <summary>How strongly a text mentions a name: 1 when it holds the name's words (also without a leading «گروه/واحد»),
    /// else the best similarity of the name to a run of as many words of the text, when near; 0 when not mentioned.</summary>
    public static double Mention(string text, string name) => new Mentions(text).Of(name);

    /// <summary>
    /// A text read once for the names <see cref="Hints"/> looks for in it, thousands of units and groups: its search form, and the trigrams
    /// of it (<see cref="ComposerText.Similarity"/>'s) by number. Each name read the whole text again, and the trigrams of every run of its
    /// words were made again for each name, so three thousand units took eighteen seconds on a long description; a name now costs one pass
    /// over the text's trigrams at most, and none when the text lacks too many of the name's own. The same scores as before.
    /// </summary>
    private sealed class Mentions
    {
        private readonly string _padded;
        private readonly int[] _starts, _ends;
        private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
        /// <summary>The number of the trigram at each place of <see cref="_padded"/>.</summary>
        private readonly int[] _at;
        /// <summary>By trigram number: how often the name holds it, and how often the run of words it is compared with.</summary>
        private readonly int[] _want, _have;

        public Mentions(string text)
        {
            _padded = " " + ComposerText.Norm(text) + " ";
            var (starts, ends) = (new List<int>(), new List<int>());
            for (var i = 1; i < _padded.Length - 1; i++)
            {
                if (_padded[i] == ' ') continue;
                if (_padded[i - 1] == ' ') starts.Add(i);
                if (_padded[i + 1] == ' ') ends.Add(i + 1);
            }
            (_starts, _ends) = ([.. starts], [.. ends]);
            _at = new int[Math.Max(0, _padded.Length - 2)];
            for (var p = 0; p < _at.Length; p++)
            {
                var t = _padded.Substring(p, 3);
                if (!_numbers.TryGetValue(t, out var number)) _numbers[t] = number = _numbers.Count;
                _at[p] = number;
            }
            (_want, _have) = (new int[_numbers.Count], new int[_numbers.Count]);
        }

        private bool Holds(string words) => _padded.Contains(" " + words + " ", StringComparison.Ordinal);

        public double Of(string name)
        {
            var n = ComposerText.Norm(name);
            if (n.Length < 2) return 0;
            var whole = ComposerText.Norm(n);
            if (whole.Length > 0 && Holds(whole)) return 1;
            var bare = Strip(n, Leading);
            if (bare.Length >= 3 && bare != n && ComposerText.Norm(bare) is { Length: > 0 } b && Holds(b)) return 0.95;
            var size = n.Split(' ').Length;
            // the name's trigrams, as Similarity makes them, and how many of them the text has
            var p = " " + whole + " ";
            var m = p.Length - 2;
            var mine = new List<int>(m);
            var present = 0;
            for (var i = 0; i < m; i++)
                if (_numbers.TryGetValue(p.Substring(i, 3), out var number)) { if (_want[number]++ == 0) mine.Add(number); present++; }
            var best = 0.0;
            // a run as near as 0.7 holds c of them with 2c ≥ 0.7·(its trigrams + m) and c ≤ its trigrams, so 13c ≥ 7m; and c ≤ present
            if (13 * present >= 7 * m)
            {
                // each run of as many words as the name has, its trigrams [lo, hi) of the text's, the common ones counted as they come and go
                var (lo, hi, common) = (0, 0, 0);
                for (var i = 0; i + size <= _starts.Length; i++)
                {
                    var (from, to) = (_starts[i] - 1, _ends[i + size - 1] - 1);
                    for (; lo < Math.Min(from, hi); lo++)
                        if (_want[_at[lo]] > 0 && _have[_at[lo]]-- <= _want[_at[lo]]) common--;
                    if (lo < from) lo = hi = from;
                    for (hi = Math.Max(hi, from); hi < to; hi++)
                        if (_want[_at[hi]] > 0 && ++_have[_at[hi]] <= _want[_at[hi]]) common++;
                    best = Math.Max(best, 2.0 * common / (to - from + m));
                }
            }
            foreach (var number in mine) (_want[number], _have[number]) = (0, 0);
            return best >= 0.7 ? best * 0.9 : 0;
        }
    }

    // ================================================================== shared

    /// <summary>The Persian name of a unit kind (a stored Latin code's label, else the kind as written).</summary>
    public static string KindLabel(string? kind) =>
        kind is null ? "" : KindLabels.TryGetValue(kind, out var labels) ? labels[0] : kind;

    /// <summary>The phrase without the given leading words.</summary>
    private static string Strip(string n, IEnumerable<string> leading)
    {
        var s = ComposerText.Norm(n);
        var changed = true;
        while (changed && s.Length > 0)
        {
            changed = false;
            foreach (var l in leading)
            {
                var w = ComposerText.Norm(l);
                if (w.Length > 0 && s.StartsWith(w + " ", StringComparison.Ordinal)) { s = s[(w.Length + 1)..]; changed = true; }
                else if (w.Length > 0 && s == w) { s = ""; changed = true; }
            }
        }
        return s;
    }

    private static string Like(string s) => s.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private sealed class UserRow
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = "";
        public string? Title { get; set; }
        public string? UnitName { get; set; }
    }

    private sealed class NamedRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Detail { get; set; }
    }

    private sealed class HeadlessRow
    {
        public bool Without { get; set; }
        public int Count { get; set; }
        public string[] Names { get; set; } = [];
    }

    private sealed class UnitRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public Guid? ManagerId { get; set; }
    }
}
