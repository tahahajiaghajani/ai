using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;

namespace Raval.Modules.Identity;

public sealed record SodRuleInput(string? Name, string? LeftType, Guid LeftId, string? RightType, Guid RightId, string? Enforcement = "block",
    string? Description = null, Guid? SecurableId = null);

public sealed record SodExceptionInput(Guid RuleId, Guid UserId, string? Reason, DateTime? ExpiresAt);

/// <summary>A rule as the pages show it: its sides by name, the securable a rule on levels is about, the exceptions in force.</summary>
public sealed class SodRuleView
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Enforcement { get; set; } = "block";
    public string? Description { get; set; }
    public string LeftType { get; set; } = "";
    public Guid LeftId { get; set; }
    public string? LeftName { get; set; }
    public string RightType { get; set; } = "";
    public Guid RightId { get; set; }
    public string? RightName { get; set; }
    public Guid? SecurableId { get; set; }
    public string? SecurableTitle { get; set; }
    public string? SecurableType { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Exceptions { get; set; }
}

/// <summary>A change refused because it would give someone both sides of a blocking rule (409 «sod_conflict»).</summary>
public sealed class SodConflict : ApiException
{
    public SodConflict(SodRule rule, Guid userId, string person)
        : base(409, "sod_conflict", $"تفکیک وظایف: با این کار «{person}» هر دو سوی قاعدهٔ «{rule.Name}» را خواهد داشت.{(rule.Description is { Length: > 0 } d ? " " + d : "")}")
    {
        RuleId = rule.Id;
        RuleName = rule.Name;
        UserId = userId;
        Person = person;
        Extra = new { rule = rule.Id, user = userId };
    }

    public Guid RuleId { get; }
    public string RuleName { get; }
    public Guid UserId { get; }
    public string Person { get; }
}

/// <summary>
/// One change held to the separation-of-duties rules (<see cref="SodService.Guard"/>): what the people it may concern
/// hold, read before it writes, compared with what they hold once it has written, in the same transaction.
/// </summary>
public sealed class SodCheck
{
    private readonly SodService _sod;
    private readonly Db _db;
    private readonly Dictionary<Guid, HashSet<SodSide>> _held = [];
    private readonly HashSet<Guid> _people = [];
    private List<SodRule>? _rules;
    private bool _everyone, _shared, _exclusive;
    private int _personLocks;

    // pg_advisory_xact_lock keys: one person's holdings (key: hash of the id) and everyone's (key 0). A change about some
    // people takes everyone's lock shared and theirs exclusive (sorted), a change about everyone takes everyone's lock
    // exclusive: two changes cannot each give a person one side unseen by the other.
    private const int PersonLocks = 1309, EveryoneLock = 1310;

    /// <summary>
    /// Past this many people a change takes everyone's lock exclusive instead of one lock per person: a transaction's
    /// locks take room in the server's shared lock table (max_locks_per_transaction for each connection, 128 as the
    /// installer sets it), which the people of a large directory group would fill.
    /// </summary>
    internal const int MostPersonLocks = 500;

    internal SodCheck(SodService sod, Db db) => (_sod, _db) = (sod, db);

    /// <summary>
    /// Reads what <paramref name="users"/> (null: everyone) hold before the change writes — without
    /// <paramref name="without"/>, which the change renews or extends — under the rules <paramref name="keep"/> selects (all
    /// by default; the first call decides). Call it before the change takes row locks.
    /// </summary>
    public async Task Before(IReadOnlyCollection<Guid>? users, CancellationToken ct, SodWithout? without = null, Func<SodRule, bool>? keep = null)
    {
        _rules ??= await _sod.Rules(ct, keep);
        if (_rules.Count == 0 || users is { Count: 0 }) return;
        if (users is null)
        {
            await LockEveryone(ct);
            _everyone = true;
        }
        else
        {
            var ids = users.Where(u => !_people.Contains(u)).Distinct().ToArray();
            if (_personLocks + ids.Length > MostPersonLocks) await LockEveryone(ct);
            if (!_exclusive)
            {
                if (!_shared) await _db.Exec("select pg_advisory_xact_lock_shared(@space, 0)", new { space = EveryoneLock }, ct);
                _shared = true;
                if (ids.Length > 0)
                    await _db.Exec("select pg_advisory_xact_lock(@space, k) from (select distinct hashtext(u::text) as k from unnest(@ids) u order by 1) s",
                        new { space = PersonLocks, ids }, ct);
                _personLocks += ids.Length;
            }
            _people.UnionWith(users);
        }
        foreach (var (user, held) in await SodHoldings.Load(_db, _rules, users, without, ct)) _held.TryAdd(user, held);
    }

    private async Task LockEveryone(CancellationToken ct)
    {
        if (_exclusive) return;
        await _db.Exec("select pg_advisory_xact_lock(@space, 0)", new { space = EveryoneLock }, ct);
        _exclusive = true;
    }

    /// <summary>
    /// <see cref="Before"/> for a change of whom <paramref name="groups"/> take in by rule (a dynamic group's rule):
    /// everyone, under the rules about these groups or the groups they are nested in — as a side, or through what a level
    /// rule's securable gives them.
    /// </summary>
    public async Task BeforeGroups(Guid[] groups, CancellationToken ct)
    {
        // a level rule's securable reads an ACL that grants to these groups, or is above one (SodHoldings: a level is
        // held on the securable and under it)
        var about = (await _db.Query<Guid>("""
            with recursive up(id) as (select unnest(@groups::uuid[]) union select gg.parent_id from iam.group_groups gg join up on gg.child_id = up.id),
            given(acl) as (select distinct ra.securable_id from iam.role_assignments ra where ra.principal_type = 'group' and ra.principal_id in (select id from up)),
            above(id) as (select acl from given union select s.parent_id from above join iam.securables s on s.id = above.id where s.parent_id is not null)
            select r.id from iam.sod_rules r
            where (r.left_type = 'group' and r.left_id in (select id from up)) or (r.right_type = 'group' and r.right_id in (select id from up))
               or r.securable_id in (select s.id from iam.securables s where s.acl_id in (select acl from given))
               or (r.securable_id in (select id from above) and {UnderRoot})
            """.Replace("{UnderRoot}", HeldUnderTheRoot), new { groups, root = WellKnown.SystemSecurable, objectMask = Perms.ObjectMask }, ct)).ToHashSet();
        if (about.Count > 0) await Before(null, ct, keep: r => about.Contains(r.Id));
    }

    /// <summary>
    /// <see cref="Before"/> for a change of the ACLs <paramref name="securableIds"/> read (a grant, a deny taken back,
    /// inheritance broken or restored): everyone, under the rules on levels held where those ACLs are read — a rule
    /// whose securable reads one of them, or is above one of these securables (a level is held on a rule's securable and
    /// under it: <see cref="SodHoldings"/>); without such a rule there is nothing to read.
    /// </summary>
    public async Task BeforeAcls(IReadOnlyCollection<Guid> securableIds, CancellationToken ct)
    {
        if (securableIds.Count == 0) return;
        var about = (await _db.Query<Guid>("""
            with recursive above(id) as (
              select unnest(@ids::uuid[])
              union
              select s.parent_id from above join iam.securables s on s.id = above.id where s.parent_id is not null)
            select r.id from iam.sod_rules r join iam.securables s on s.id = r.securable_id
            where s.acl_id in (select acl_id from iam.securables where id = any(@ids)) or (s.id in (select id from above) and {UnderRoot})
            """.Replace("{UnderRoot}", HeldUnderTheRoot), new { ids = securableIds.ToArray(), root = WellKnown.SystemSecurable, objectMask = Perms.ObjectMask }, ct)).ToHashSet();
        if (about.Count > 0) await Before(null, ct, keep: r => about.Contains(r.Id));
    }

    /// <summary>SQL over a level rule <c>r</c>: one of its levels can be held below the root's ACL — always on a
    /// securable other than the root, on the root only a level without system rights (those only the root's ACL gives).</summary>
    private const string HeldUnderTheRoot = """
        exists(select 1 from iam.permission_levels pl where pl.id in (r.left_id, r.right_id)
               and (r.securable_id <> @root or (pl.permissions & ~(@objectMask::bigint)) = 0))
        """;

    /// <summary>People the change creates: they held nothing before it.</summary>
    public void Include(IEnumerable<Guid> users) => _people.UnionWith(users);

    /// <summary>After the change: each rule it breaks for someone who did not break it before.</summary>
    internal async Task<List<(SodRule Rule, Guid User)>> Gained(CancellationToken ct)
    {
        if (!_everyone && _people.Count == 0) return [];
        _rules ??= await _sod.Rules(ct);
        if (_rules.Count == 0) return [];
        var gained = new List<(SodRule, Guid)>();
        foreach (var (user, held) in await SodHoldings.Load(_db, _rules, _everyone ? null : _people, null, ct))
        {
            var before = _held.GetValueOrDefault(user);
            foreach (var rule in SodHoldings.Broken(_rules, held))
                if (before is null || !(before.Contains(rule.Left) && before.Contains(rule.Right))) gained.Add((rule, user));
        }
        return gained;
    }
}

/// <summary>
/// Static separation of duties (banking "four eyes" on people): pairs nobody may hold together — two business roles or
/// groups («ثبت پرداخت» and «تأیید پرداخت»), or two permission levels on one securable («مشارکت» and «تأیید» on the
/// payments list; <see cref="SodHoldings"/> says what holding a side is). Every change that can give someone a side runs
/// through <see cref="Guard"/> — memberships and their renewal, group nesting, business roles, profile changes and rule
/// changes that move people into dynamic groups, moves in the org chart, imports, ACL changes
/// (<see cref="IAclChangeGuard"/>), and what takes something away, since a deny it carried may have withheld a level and
/// a dynamic group may read it (a membership or a holding removed or ended, a nested group taken out, a group or a role
/// deleted, an access review's removals): a blocking rule refuses it, a warning rule lets it through audited, a documented
/// exception in force (with an expiry) lets it through. A change that must not be refused runs through
/// <see cref="Reporting"/> (warn and report): the directory's sync (<c>DirectoryService</c>: accounts, profiles and units,
/// managers, memberships of directory and mapped groups, nesting, groups gone from the directory), at sign-in and in the
/// scheduled run. The watch (<see cref="SodWatchJob"/>, every 15 minutes) tells the security officers what it reported
/// and finds what is made where nobody checks.
/// </summary>
public sealed class SodService(Db db, AuditService audit) : IAclChangeGuard
{
    /// <summary>How long an exception may be accepted for: Tehran calendar days after today (a year, leap day included;
    /// the exception form offers the same last day).</summary>
    public const int MaxExceptionDays = 366;

    /// <summary>The latest end an exception accepted at <paramref name="nowUtc"/> may have: the end of the Tehran
    /// calendar day <see cref="MaxExceptionDays"/> days after today. A date is chosen by the day and runs to the end of
    /// it, so the limit is a day too, not that many 24 hours from this instant (which refused the last day offered).</summary>
    public static DateTime LatestExceptionEnd(DateTime nowUtc) =>
        Dates.Utc(DateTime.SpecifyKind(Jalali.ToTehran(nowUtc).Date.AddDays(MaxExceptionDays), DateTimeKind.Unspecified), endOfDay: true)!.Value;

    internal async Task<List<SodRule>> Rules(CancellationToken ct, Func<SodRule, bool>? keep = null)
    {
        var rules = await db.Query<SodRule>($"select {SodRule.Columns} from iam.sod_rules order by name, id", ct: ct);
        return [.. keep is null ? rules : rules.Where(keep)];
    }

    // ------------------------------------------------------------------------------------------ enforcement
    /// <summary>
    /// Runs a change that may give people what the rules name in one transaction, held to the rules: <paramref name="body"/>
    /// reads with <see cref="SodCheck.Before"/> what the people it concerns hold, then writes; what they hold afterwards is
    /// compared. A rule the change breaks for someone who did not break it before is let through when an exception in force
    /// covers them (audited «sod.excepted»); otherwise a blocking rule refuses the change (<see cref="SodConflict"/>: the
    /// transaction rolled back and the refusal audited «sod.blocked» after it) and a warning rule lets it through audited
    /// «sod.warning» (in <paramref name="change"/>'s transaction). <paramref name="change"/> names the change for the audit.
    /// </summary>
    public Task Guard(UserContext who, string change, Func<NpgsqlConnection, NpgsqlTransaction, SodCheck, Task> body, CancellationToken ct) =>
        Run(who, change, report: false, body, ct);

    /// <summary>
    /// <see cref="Guard"/> for changes that must not be refused (a sync from a system of record, as the directory's): each
    /// rule they break is audited «sod.violation_found» in their transaction, naming the change, and recorded as the
    /// watch's finding, so that its next run tells the security officers (warn and report).
    /// </summary>
    public Task Reporting(UserContext who, string change, Func<NpgsqlConnection, NpgsqlTransaction, SodCheck, Task> body, CancellationToken ct) =>
        Run(who, change, report: true, body, ct);

    private async Task Run(UserContext who, string change, bool report, Func<NpgsqlConnection, NpgsqlTransaction, SodCheck, Task> body, CancellationToken ct)
    {
        try
        {
            await db.Tx(async (c, tx) =>
            {
                var check = new SodCheck(this, db);
                await body(c, tx, check);
                var gained = await check.Gained(ct);
                if (gained.Count > 0) await Judge(who, change, report, gained, tx, ct);
            }, ct);
        }
        catch (SodConflict e)
        {
            // after the rollback, outside the transaction that took the change back
            await audit.Log(who, "sod.blocked", "user", e.UserId.ToString(), new { rule = e.RuleId, name = e.RuleName, change }, ct: ct);
            throw;
        }
    }

    private async Task Judge(UserContext who, string change, bool report, List<(SodRule Rule, Guid User)> gained, NpgsqlTransaction tx, CancellationToken ct)
    {
        var excepted = (await db.Query<(Guid Id, Guid RuleId, Guid UserId, DateTime ExpiresAt)>("""
            select id, rule_id, user_id, expires_at from iam.sod_exceptions
            where revoked_at is null and expires_at > now() and rule_id = any(@rules) and user_id = any(@users)
            """, new { rules = gained.Select(g => g.Rule.Id).Distinct().ToArray(), users = gained.Select(g => g.User).Distinct().ToArray() }, ct))
            .ToDictionary(e => (e.RuleId, e.UserId));
        var block = gained.FirstOrDefault(g => g.Rule.Enforcement == "block" && !excepted.ContainsKey((g.Rule.Id, g.User)));
        if (!report && block.Rule is not null)
        {
            var person = await db.One<(string? DisplayName, string? Username)>("select display_name, username::text from iam.users where id = @id", new { id = block.User }, ct);
            throw new SodConflict(block.Rule, block.User, person.DisplayName ?? person.Username ?? block.User.ToString());
        }
        foreach (var (rule, user) in gained)
            if (excepted.TryGetValue((rule.Id, user), out var e))
                await audit.Log(who, "sod.excepted", "user", user.ToString(), new { rule = rule.Id, name = rule.Name, change, exception = e.Id, expiresAt = e.ExpiresAt }, tx: tx, ct: ct);
            else
                await audit.Log(who, report ? "sod.violation_found" : "sod.warning", "user", user.ToString(), new { rule = rule.Id, name = rule.Name, rule.Enforcement, change }, tx: tx, ct: ct);
        // what a change that must not be refused brings is the watch's finding from now on: its next run tells the
        // security officers of those no exception covers, without finding (and auditing) them again
        if (report)
            await tx.Connection!.ExecuteAsync(tx.Cmd("""
                insert into iam.sod_findings (rule_id, user_id)
                select distinct rule_id, user_id from unnest(@rules, @users) as t(rule_id, user_id)
                on conflict (rule_id, user_id) do update set found_at = now(), resolved_at = null, notified_at = null
                where iam.sod_findings.resolved_at is not null
                """, new { rules = gained.Select(g => g.Rule.Id).ToArray(), users = gained.Select(g => g.User).ToArray() }, ct));
    }

    /// <summary>
    /// A change of ACLs (<see cref="Securables"/>: a grant, a deny taken back, inheritance, securables put under another
    /// parent): only the rules on levels held where those ACLs are read, or above those securables, can change, for anyone;
    /// without such a rule the change runs unchecked.
    /// </summary>
    Task IAclChangeGuard.Run(UserContext who, IReadOnlyCollection<Guid> securableIds, string change, Func<NpgsqlConnection, NpgsqlTransaction, Task> write,
        CancellationToken ct) =>
        Guard(who, change, async (c, tx, check) =>
        {
            await check.BeforeAcls(securableIds, ct);
            await write(c, tx);
        }, ct);

    // ------------------------------------------------------------------------------------------ violations
    private sealed class ExceptionRow
    {
        public Guid Id { get; set; }
        public Guid RuleId { get; set; }
        public Guid UserId { get; set; }
        public string Reason { get; set; } = "";
        public DateTime ExpiresAt { get; set; }
        public string? CreatedByName { get; set; }
    }

    /// <summary>
    /// People who hold both sides of a rule now, by rule, in one pass over everyone and every rule (a fixed number of
    /// statements): with the exception in force that accepts the violation and since when the watch has seen it.
    /// </summary>
    public async Task<List<object>> Violations(CancellationToken ct = default)
    {
        var rules = await Rules(ct);
        if (rules.Count == 0) return [];
        var broken = (await SodHoldings.Load(db, rules, null, null, ct))
            .SelectMany(h => SodHoldings.Broken(rules, h.Value).Select(r => (Rule: r.Id, User: h.Key))).ToList();
        if (broken.Count == 0) return [];
        var users = broken.Select(b => b.User).Distinct().ToArray();
        var people = (await db.Query<(Guid Id, string Username, string DisplayName, string Status)>(
            "select id, username::text, display_name, status from iam.users where id = any(@users)", new { users }, ct)).ToDictionary(p => p.Id);
        var exceptions = (await db.Query<ExceptionRow>("""
            select e.id, e.rule_id, e.user_id, e.reason, e.expires_at, cb.display_name as created_by_name
            from iam.sod_exceptions e left join iam.users cb on cb.id = e.created_by
            where e.revoked_at is null and e.expires_at > now() and e.user_id = any(@users)
            """, new { users }, ct)).ToDictionary(e => (e.RuleId, e.UserId));
        var found = (await db.Query<(Guid RuleId, Guid UserId, DateTime FoundAt)>(
            "select rule_id, user_id, found_at from iam.sod_findings where resolved_at is null and user_id = any(@users)", new { users }, ct))
            .ToDictionary(f => (f.RuleId, f.UserId), f => f.FoundAt);
        var views = (await RuleViews(ct)).ToDictionary(v => v.Id);
        return [.. broken.GroupBy(b => b.Rule).Where(g => views.ContainsKey(g.Key)).OrderBy(g => views[g.Key].Name).Select(g => (object)new
        {
            rule = views[g.Key],
            users = g.Select(b => people[b.User]).OrderBy(p => p.DisplayName).Select(p => new
            {
                p.Id, p.Username, p.DisplayName, p.Status,
                foundAt = found.TryGetValue((g.Key, p.Id), out var at) ? at : (DateTime?)null,
                exception = exceptions.TryGetValue((g.Key, p.Id), out var e) ? new { e.Id, e.Reason, e.ExpiresAt, e.CreatedByName } : null,
            }),
        })];
    }

    public async Task<List<SodRuleView>> RuleViews(CancellationToken ct = default) => [.. await db.Query<SodRuleView>("""
        select r.id, r.name, r.enforcement, r.description, r.created_at, r.updated_at, r.left_type, r.left_id, r.right_type, r.right_id, r.securable_id,
               coalesce(lr.name, lg.name, ll.name) as left_name, coalesce(rr.name, rg.name, rl.name) as right_name,
               s.title as securable_title, s.type as securable_type,
               (select count(*) from iam.sod_exceptions e where e.rule_id = r.id and e.revoked_at is null and e.expires_at > now())::int as exceptions
        from iam.sod_rules r
        left join iam.roles lr on r.left_type = 'role' and lr.id = r.left_id
        left join iam.groups lg on r.left_type = 'group' and lg.id = r.left_id
        left join iam.permission_levels ll on r.left_type = 'level' and ll.id = r.left_id
        left join iam.roles rr on r.right_type = 'role' and rr.id = r.right_id
        left join iam.groups rg on r.right_type = 'group' and rg.id = r.right_id
        left join iam.permission_levels rl on r.right_type = 'level' and rl.id = r.right_id
        left join iam.securables s on s.id = r.securable_id
        order by r.name, r.id
        """, ct: ct)];

    // ------------------------------------------------------------------------------------------ rules
    private async Task<SodRuleInput> Validated(SodRuleInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = PersianText.Clean(input.Name ?? "");
        if (name.Length == 0) errors["name"] = ["نام قاعده لازم است."];
        else if (name.Length > 200) errors["name"] = ["نام قاعده بیش از حد بلند است."];
        var enforcement = input.Enforcement ?? "block";
        if (enforcement is not ("block" or "warn")) errors["enforcement"] = ["اجرای قاعده باید «جلوگیری» یا «هشدار» باشد."];
        var levels = input.LeftType == "level" || input.RightType == "level";
        if (levels)
        {
            if (input.LeftType != "level" || input.RightType != "level") errors["type"] = ["قاعدهٔ سطح دسترسی دو سطح را روی یک مورد جدا می‌کند؛ هر دو سو باید سطح باشند."];
            else if (input.SecurableId is null) errors["securableId"] = ["موردی را که دو سطح روی آن جدا می‌شوند انتخاب کنید."];
        }
        else if (input.LeftType is not ("role" or "group") || input.RightType is not ("role" or "group")) errors["type"] = ["هر سوی قاعده باید سمت یا گروه باشد."];
        if (input.LeftType == input.RightType && input.LeftId == input.RightId) errors["right"] = ["دو سوی قاعده یکسان است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (levels)
        {
            if (!await db.Scalar<bool>("select exists(select 1 from iam.securables where id = @id)", new { id = input.SecurableId }, ct))
                throw ApiException.BadRequest("مورد پیدا نشد.");
            var found = (await db.Query<(Guid Id, string Name, string Scope)>("select id, name, scope from iam.permission_levels where id = any(@ids)",
                new { ids = new[] { input.LeftId, input.RightId } }, ct)).ToList();
            if (found.Count != 2) throw ApiException.BadRequest("سطح دسترسی پیدا نشد.");
            if (input.SecurableId != WellKnown.SystemSecurable && found.FirstOrDefault(l => l.Scope == "global") is { Name: { } global })
                throw ApiException.BadRequest($"«{global}» سطحی سامانه‌ای است و فقط روی ریشهٔ سامانه معنا دارد.");
        }
        else
            foreach (var (type, id) in new[] { (input.LeftType, input.LeftId), (input.RightType, input.RightId) })
            {
                var ok = type == "role"
                    ? await db.Scalar<bool>("select exists(select 1 from iam.roles where id = @id)", new { id }, ct)
                    : await db.Scalar<bool>("select exists(select 1 from iam.groups where id = @id and deleted_at is null)", new { id }, ct);
                if (!ok) throw ApiException.BadRequest(type == "role" ? "سمت پیدا نشد." : "گروه پیدا نشد.");
            }
        return input with { Name = name, Enforcement = enforcement, Description = IdentityText.Trim(input.Description), SecurableId = levels ? input.SecurableId : null };
    }

    /// <summary>A new rule: it holds every change from now on; people who already hold both sides show as violations.</summary>
    public async Task<Guid> Create(UserContext who, SodRuleInput input, CancellationToken ct = default)
    {
        var r = await Validated(input, ct);
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.sod_rules (id, name, left_type, left_id, right_type, right_id, securable_id, enforcement, description, created_by)
                values (@id, @Name, @LeftType, @LeftId, @RightType, @RightId, @SecurableId, @Enforcement, @Description, @by)
                """, new { id, r.Name, r.LeftType, r.LeftId, r.RightType, r.RightId, r.SecurableId, r.Enforcement, r.Description, by = who.User?.Id }, ct));
            await audit.Log(who, "sod.rule_created", "sod_rule", id.ToString(), r, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    /// <summary>
    /// Edits a rule in place, audited «sod.rule_changed» with its changes (<c>[{field, before, after}]</c>). A rule that
    /// pairs other sides (or another securable) is another rule for the people it concerns: the exceptions accepted
    /// under it are revoked and what the watch found under it is forgotten.
    /// </summary>
    public async Task Update(UserContext who, Guid id, SodRuleInput input, CancellationToken ct = default)
    {
        var r = await Validated(input, ct);
        var next = new SodRule
        {
            Id = id, Name = r.Name!, LeftType = r.LeftType!, LeftId = r.LeftId, RightType = r.RightType!, RightId = r.RightId,
            SecurableId = r.SecurableId, Enforcement = r.Enforcement!, Description = r.Description,
        };
        await db.Tx(async (c, tx) =>
        {
            var cur = await c.QueryFirstOrDefaultAsync<SodRule>(tx.Cmd($"select {SodRule.Columns} from iam.sod_rules where id = @id for update", new { id }, ct))
                ?? throw ApiException.NotFound("قاعده پیدا نشد.");
            var changes = new JsonArray();
            void Diff(string field, string? before, string? after)
            {
                if (before != after) changes.Add(new JsonObject { ["field"] = field, ["before"] = before, ["after"] = after });
            }
            Diff("name", cur.Name, next.Name);
            Diff("enforcement", cur.Enforcement, next.Enforcement);
            Diff("description", cur.Description, next.Description);
            Diff("left", $"{cur.LeftType}:{cur.LeftId}", $"{next.LeftType}:{next.LeftId}");
            Diff("right", $"{cur.RightType}:{cur.RightId}", $"{next.RightType}:{next.RightId}");
            Diff("securableId", cur.SecurableId?.ToString(), next.SecurableId?.ToString());
            if (changes.Count == 0) return;
            await c.ExecuteAsync(tx.Cmd("""
                update iam.sod_rules set name = @Name, left_type = @LeftType, left_id = @LeftId, right_type = @RightType, right_id = @RightId,
                  securable_id = @SecurableId, enforcement = @Enforcement, description = @Description, updated_at = now(), updated_by = @by
                where id = @id
                """, new { id, next.Name, next.LeftType, next.LeftId, next.RightType, next.RightId, next.SecurableId, next.Enforcement, next.Description, by = who.User?.Id }, ct));
            var revoked = 0;
            if (!new HashSet<SodSide> { cur.Left, cur.Right }.SetEquals([next.Left, next.Right]))
            {
                // only those in force: one that already ended stays on record as it ended
                revoked = await c.ExecuteAsync(tx.Cmd(
                    "update iam.sod_exceptions set revoked_at = now(), revoked_by = @by where rule_id = @id and revoked_at is null and expires_at > now()",
                    new { id, by = who.User?.Id }, ct));
                await c.ExecuteAsync(tx.Cmd("delete from iam.sod_findings where rule_id = @id", new { id }, ct));
            }
            await audit.Log(who, "sod.rule_changed", "sod_rule", id.ToString(), new { name = next.Name, changes, exceptionsRevoked = revoked }, tx: tx, ct: ct);
        }, ct);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct = default) =>
        await db.Tx(async (c, tx) =>
        {
            var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("delete from iam.sod_rules where id = @id returning name", new { id }, ct))
                ?? throw ApiException.NotFound("قاعده پیدا نشد.");
            await audit.Log(who, "sod.rule_deleted", "sod_rule", id.ToString(), new { name }, tx: tx, ct: ct);
        }, ct);

    // ------------------------------------------------------------------------------------------ exceptions
    /// <summary>
    /// Accepts that a person holds both sides of a rule, for a documented reason, until a date (at most
    /// <see cref="MaxExceptionDays"/> days): the violation shows as accepted, and a change that would make it is let
    /// through while the exception is in force. One in force per person and rule; nobody accepts their own.
    /// </summary>
    public async Task<Guid> CreateException(UserContext who, SodExceptionInput input, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        var reason = IdentityText.Trim(input.Reason);
        if (reason is null) errors["reason"] = ["دلیل پذیرش استثنا لازم است."];
        else if (reason.Length > 1000) errors["reason"] = ["دلیل بیش از حد بلند است."];
        var expires = Dates.Utc(input.ExpiresAt, endOfDay: true);
        if (expires is not { } until) errors["expiresAt"] = ["تاریخ پایان استثنا لازم است."];
        else if (until <= DateTime.UtcNow) errors["expiresAt"] = ["تاریخ پایان استثنا گذشته است."];
        else if (until > LatestExceptionEnd(DateTime.UtcNow)) errors["expiresAt"] = ["استثنا را حداکثر برای یک سال می‌توان پذیرفت."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (who.User?.Id == input.UserId) throw ApiException.Forbidden("استثنای تفکیک وظایف خودتان را باید کس دیگری بپذیرد.");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            var rule = await c.QueryFirstOrDefaultAsync<SodRule>(tx.Cmd($"select {SodRule.Columns} from iam.sod_rules where id = @RuleId for update", input, ct))
                ?? throw ApiException.NotFound("قاعده پیدا نشد.");
            if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where id = @UserId and deleted_at is null)", input, ct)))
                throw ApiException.BadRequest("کاربر پیدا نشد.");
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd(
                    "select exists(select 1 from iam.sod_exceptions where rule_id = @RuleId and user_id = @UserId and revoked_at is null and expires_at > now())", input, ct)))
                throw ApiException.Conflict("برای این شخص در این قاعده استثنای معتبری ثبت است؛ برای تغییر آن، لغوش کنید و دوباره ثبت کنید.", "exception_exists");
            await c.ExecuteAsync(tx.Cmd("insert into iam.sod_exceptions (id, rule_id, user_id, reason, expires_at, created_by) values (@id, @rule, @user, @reason, @expires, @by)",
                new { id, rule = rule.Id, user = input.UserId, reason, expires, by = who.User?.Id }, ct));
            // when it ends, the watch tells the security officers again
            await c.ExecuteAsync(tx.Cmd("update iam.sod_findings set notified_at = null where rule_id = @rule and user_id = @user", new { rule = rule.Id, user = input.UserId }, ct));
            await audit.Log(who, "sod.exception_created", "user", input.UserId.ToString(), new { exception = id, rule = rule.Id, name = rule.Name, reason, expiresAt = expires }, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    public async Task RevokeException(UserContext who, Guid id, CancellationToken ct = default) =>
        await db.Tx(async (c, tx) =>
        {
            var e = await c.QueryFirstOrDefaultAsync<(Guid RuleId, Guid UserId)?>(tx.Cmd(
                "update iam.sod_exceptions set revoked_at = now(), revoked_by = @by where id = @id and revoked_at is null returning rule_id, user_id",
                new { id, by = who.User?.Id }, ct)) ?? throw ApiException.NotFound("استثنا پیدا نشد یا پیش‌تر لغو شده است.");
            await audit.Log(who, "sod.exception_revoked", "user", e.UserId.ToString(), new { exception = id, rule = e.RuleId }, tx: tx, ct: ct);
        }, ct);

    public Task<List<JsonObject>> Exceptions(bool active, CancellationToken ct = default) => db.Rows("""
        select e.id, e.rule_id, r.name as rule_name, e.user_id, u.username::text as username, u.display_name, e.reason, e.expires_at, e.created_at,
               cb.display_name as created_by_name, e.revoked_at, rb.display_name as revoked_by_name,
               (e.revoked_at is null and e.expires_at > now()) as active
        from iam.sod_exceptions e
        join iam.sod_rules r on r.id = e.rule_id
        join iam.users u on u.id = e.user_id
        left join iam.users cb on cb.id = e.created_by
        left join iam.users rb on rb.id = e.revoked_by
        where not @active or (e.revoked_at is null and e.expires_at > now())
        order by e.created_at desc
        limit 500
        """, new { active }, ct);

    // ------------------------------------------------------------------------------------------ watch
    public sealed record WatchResult(int Violations, int Found, int Resolved, IReadOnlyList<(string Rule, string Person)> Notified);

    /// <summary>
    /// The watch (<see cref="SodWatchJob"/>): every violation now against what it found before (<c>iam.sod_findings</c>).
    /// A new one is recorded and audited «sod.violation_found», one that is gone «sod.violation_resolved»; each one no
    /// exception in force covers that the security officers have not heard of yet (new, or its exception ended) goes to
    /// <paramref name="notify"/> in the same transaction. One watch at a time.
    /// </summary>
    public async Task<WatchResult> Watch(Func<NpgsqlTransaction, IReadOnlyList<(string Rule, string Person)>, Task>? notify, CancellationToken ct = default) =>
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(1311, 0)", null, ct));
            var rules = await Rules(ct);
            var now = rules.Count == 0 ? [] : (await SodHoldings.Load(db, rules, null, null, ct))
                .SelectMany(h => SodHoldings.Broken(rules, h.Value).Select(r => (Rule: r, User: h.Key)))
                .ToDictionary(b => (b.Rule.Id, b.User));
            var open = (await c.QueryAsync<(Guid RuleId, Guid UserId, DateTime? NotifiedAt)>(tx.Cmd(
                "select rule_id, user_id, notified_at from iam.sod_findings where resolved_at is null for update", null, ct))).ToDictionary(f => (f.RuleId, f.UserId));
            var excepted = (await c.QueryAsync<(Guid, Guid)>(tx.Cmd(
                "select rule_id, user_id from iam.sod_exceptions where revoked_at is null and expires_at > now()", null, ct))).ToHashSet();
            var system = UserContext.System();
            int found = 0, resolved = 0;
            var tell = new List<(Guid Rule, Guid User)>();
            foreach (var (key, b) in now)
            {
                var accepted = excepted.Contains(key);
                if (open.TryGetValue(key, out var f))
                {
                    if (f.NotifiedAt is null && !accepted) tell.Add(key);
                    continue;
                }
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.sod_findings (rule_id, user_id) values (@rule, @user)
                    on conflict (rule_id, user_id) do update set found_at = now(), resolved_at = null, notified_at = null
                    """, new { rule = key.Item1, user = key.Item2 }, ct));
                await audit.Log(system, "sod.violation_found", "user", key.Item2.ToString(),
                    new { rule = key.Item1, name = b.Rule.Name, b.Rule.Enforcement, excepted = accepted, change = "watch" }, tx: tx, ct: ct);
                found++;
                if (!accepted) tell.Add(key);
            }
            foreach (var key in open.Keys.Where(k => !now.ContainsKey(k)))
            {
                await c.ExecuteAsync(tx.Cmd("update iam.sod_findings set resolved_at = now() where rule_id = @rule and user_id = @user", new { rule = key.Item1, user = key.Item2 }, ct));
                await audit.Log(system, "sod.violation_resolved", "user", key.Item2.ToString(), new { rule = key.Item1 }, tx: tx, ct: ct);
                resolved++;
            }
            var notified = new List<(string Rule, string Person)>();
            if (tell.Count > 0)
            {
                var ruleIds = tell.Select(t => t.Rule).ToArray();
                var userIds = tell.Select(t => t.User).ToArray();
                await c.ExecuteAsync(tx.Cmd("""
                    update iam.sod_findings f set notified_at = now() from unnest(@ruleIds, @userIds) as t(rule_id, user_id)
                    where f.rule_id = t.rule_id and f.user_id = t.user_id
                    """, new { ruleIds, userIds }, ct));
                var names = (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd("select id, display_name from iam.users where id = any(@userIds)", new { userIds }, ct)))
                    .ToDictionary(x => x.Id, x => x.Name);
                notified.AddRange(tell.Select(t => (now[t].Rule.Name, names.GetValueOrDefault(t.User) ?? t.User.ToString())));
                if (notify is not null) await notify(tx, notified);
            }
            return new WatchResult(now.Count, found, resolved, notified);
        }, ct);

    // ------------------------------------------------------------------------------------------ endpoints
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/admin/sod").WithTags("identity").RequireAuthorization();
        g.MapGet("/rules", async (UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await sod.RuleViews(ct));
        });
        g.MapPost("/rules", async (SodRuleInput input, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            return Results.Ok(new { id = await sod.Create(who, input, ct) });
        });
        g.MapPut("/rules/{id:guid}", async (Guid id, SodRuleInput input, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            await sod.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/rules/{id:guid}", async (Guid id, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            await sod.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/violations", async (UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await sod.Violations(ct));
        });
        g.MapGet("/exceptions", async (bool? active, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await sod.Exceptions(active ?? true, ct));
        });
        g.MapPost("/exceptions", async (SodExceptionInput input, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            return Results.Ok(new { id = await sod.CreateException(who, input, ct) });
        });
        g.MapDelete("/exceptions/{id:guid}", async (Guid id, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            await sod.RevokeException(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>
/// Every 15 minutes: the violations made where nobody checks (a permission level's rights edited, a date passing: a deny,
/// a membership or a holding that ended), those a change that must not be refused reported (the directory's sync,
/// <see cref="SodService.Reporting"/>) and the exceptions that ended, told once to the holders of «مدیریت امنیت»
/// (<see cref="SodService.Watch"/>; notification «sod.violation»).
/// </summary>
public sealed class SodWatchJob(SodService sod, PrincipalDirectory directory, Notifier notifier) : IJobHandler
{
    public const string KindName = "identity.sod_watch";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var r = await sod.Watch(async (tx, found) =>
        {
            var (rule, person) = found[0];
            var body = found.Count == 1
                ? $"«{person}» هر دو سوی قاعدهٔ «{rule}» را دارد."
                : $"{PersianText.ToPersianDigits(found.Count.ToString())} نقض تازه، از جمله «{person}» در قاعدهٔ «{rule}».";
            foreach (var officer in await directory.GlobalHolders(Perm.ManageSecurity, ct: ct))
                await notifier.Add(tx, Notice.Of(officer, "sod.violation", "نقض تازهٔ تفکیک وظایف", body, "/admin/access?tab=sod", new { violations = found.Count }), ct);
        }, ct);
        return JobOutcome.Done(new JsonObject { ["violations"] = r.Violations, ["found"] = r.Found, ["resolved"] = r.Resolved, ["notified"] = r.Notified.Count });
    }
}
