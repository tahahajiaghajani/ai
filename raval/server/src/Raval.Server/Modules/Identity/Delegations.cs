using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

public sealed record DelegationInput(Guid? FromUserId, Guid ToUserId, DateTime? ValidFrom, DateTime? ValidTo, JsonNode? Scope, string? Reason);

/// <summary>
/// Out-of-office delegation (iam.delegations): from a date to a date the tasks and approvals of a person also go to
/// a delegate, for every process ({"all":true}) or only some ({"processes":[…]}). The process engine honours them in
/// candidate resolution and records "done by X on behalf of Y". People manage their own; administrators (manage
/// users) manage anyone's, but like every other administrative change (<see cref="AdminGuard"/>) none that brings
/// someone else's work to themselves: a delegation whose delegate is the acting administrator, or passes the work on
/// to them, is made by the delegator — unless the administrator could already do all of that work. That holds
/// whichever link of the chain comes last (<see cref="ChainToRecorder"/>). Overlapping delegations of the
/// same scope are refused so the delegate is unambiguous. The kartable's «جانشین من» records through here too. A person's
/// own delegations are written in their session only, never with an API token (<see cref="Acting"/>).
/// </summary>
public sealed class DelegationService(Db db, AuditService audit, Notifier notifier, AccessService access, SettingsService settings)
{
    public const int MaxDays = 366;
    /// <summary>Delegations the engine follows from the delegator (<c>Assignment.Delegate</c>): the delegate and two more.</summary>
    private const int Hops = 3;
    /// <summary>The one lock every write of a delegation takes in its transaction before it reads others.</summary>
    private const string LockSql = "select pg_advisory_xact_lock(hashtext('raval.delegations.chain'))";

    /// <summary>Test hook: awaited by <see cref="Create"/> at the end of its transaction, before the commit.</summary>
    internal static readonly AsyncLocal<Func<Task>?> BeforeCommit = new();

    public Task<List<JsonObject>> List(Guid? userId, bool activeOnly, CancellationToken ct) => db.Rows("""
        select d.id, d.from_user, f.display_name as from_name, f.username::text as from_username, d.to_user, t.display_name as to_name,
               t.username::text as to_username, d.scope, d.valid_from, d.valid_to, d.reason, d.created_at, d.revoked_at,
               c.display_name as created_by_name,
               case when d.revoked_at is not null then 'revoked' when d.valid_to <= now() then 'expired'
                    when d.valid_from > now() then 'scheduled' else 'active' end as state
        from iam.delegations d
        join iam.users f on f.id = d.from_user
        join iam.users t on t.id = d.to_user
        left join iam.users c on c.id = d.created_by
        where (@userId::uuid is null or d.from_user = @userId or d.to_user = @userId)
          and (not @activeOnly or (d.revoked_at is null and d.valid_to > now()))
        order by d.valid_from desc
        limit 500
        """, new { userId, activeOnly }, ct);

    /// <summary>The processes a scope names, by id or by key: the engine follows both (the kartable recorded keys before,
    /// the account page ids).</summary>
    private static List<string>? ScopeEntries(JsonNode? scope) =>
        scope?["processes"] is JsonArray a
            ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).Distinct().ToList()
            : null;

    /// <summary>Whether a scope entry names the process, as the engine matches them (<c>Assignment.Delegate</c>).</summary>
    private static bool Names(string entry, (Guid Id, string Key, Guid SecurableId) process) =>
        entry == process.Key || Guid.TryParse(entry, out var g) && g == process.Id;

    /// <summary>
    /// Of <paramref name="processes"/>, those the person recording the delegation may see or start — the processes the
    /// pickers offer (the account page's, trimmed by BrowseStructure; the kartable's, by StartProcess). Any other process
    /// counts as not found, so that naming a key does not tell whether a process the person may not see has it.
    /// </summary>
    private async Task<List<(Guid Id, string Key, Guid SecurableId)>> Visible(UserContext who, List<(Guid Id, string Key, Guid SecurableId)> processes,
        CancellationToken ct)
    {
        var visible = new List<(Guid Id, string Key, Guid SecurableId)>();
        foreach (var p in processes)
            if ((await access.Effective(who, p.SecurableId, ct) & (Perm.BrowseStructure | Perm.StartProcess)) != Perm.None)
                visible.Add(p);
        return visible;
    }

    /// <summary>
    /// Whether work delegated to <paramref name="to"/> from <paramref name="validFrom"/> to <paramref name="validTo"/>
    /// reaches <paramref name="me"/>: they are the delegate, or the delegate's own delegations (and theirs) in that time
    /// lead to them, as far as the engine follows them. Scopes are not narrowed down (the measure errs on the large side).
    /// </summary>
    private async Task<bool> Reaches(Guid to, Guid me, DateTime validFrom, DateTime validTo, CancellationToken ct) =>
        to == me || await db.Scalar<bool>("""
            with recursive chain(u, depth) as (
              select @to::uuid, 1
              union
              select d.to_user, chain.depth + 1 from iam.delegations d join chain on d.from_user = chain.u
              where chain.depth < @hops and d.revoked_at is null and d.valid_to > now() and d.valid_from < @validTo and d.valid_to > @validFrom)
            select exists(select 1 from chain where u = @me)
            """, new { to, me, validFrom, validTo, hops = Hops }, ct);

    /// <summary>
    /// Whether the person could already do all the work a delegation hands over, for its whole period: the engine gives
    /// a delegate the delegator's tasks, approvals and cases without asking the ACLs, including in cases given
    /// permissions of their own later. Only a system administrator holds every right on every securable unconditionally
    /// (and not with separation of duties, which keeps business data from them). Whoever manages a process's cases
    /// (ManageInstances) takes over its tasks one by one instead, each reassignment checked and audited.
    /// </summary>
    private async Task<bool> CouldAlreadyDo(Guid userId, CancellationToken ct)
    {
        var p = await access.Principals(userId, ct);
        return p.Active && p.IsSystemAdmin && !(await settings.Get<SecuritySettings>(ct)).SeparationOfDuties;
    }

    /// <summary>
    /// Chains through the link <c>@linkId</c> that bring the work of a delegation recorded on someone else's behalf
    /// (created_by ≠ from_user) to the person who recorded it: from that delegation on, the delegate's own delegations
    /// as far as the engine follows them (<see cref="Hops"/> links in all, never back to the delegator), all of them
    /// unrevoked, unexpired and live at one moment together. Scopes are not narrowed down (errs on the large side).
    /// </summary>
    private const string ChainsToRecorderSql = """
        with recursive chain(recorder, delegator, u, lo, hi, depth, via) as (
          select d.created_by, d.from_user, d.to_user, d.valid_from, d.valid_to, 1, d.id = @linkId
          from iam.delegations d
          where d.created_by is not null and d.created_by <> d.from_user and d.revoked_at is null and d.valid_to > now()
          union all
          select chain.recorder, chain.delegator, d.to_user, greatest(chain.lo, d.valid_from), least(chain.hi, d.valid_to), chain.depth + 1,
                 chain.via or d.id = @linkId
          from chain join iam.delegations d on d.from_user = chain.u
          where chain.depth < @hops and chain.u <> chain.recorder and d.to_user <> chain.delegator
            and d.revoked_at is null and d.valid_to > now() and greatest(chain.lo, d.valid_from) < least(chain.hi, d.valid_to))
        select distinct chain.recorder, chain.delegator, r.display_name as recorder_name, f.display_name as delegator_name
        from chain join iam.users r on r.id = chain.recorder join iam.users f on f.id = chain.delegator
        where chain.u = chain.recorder and chain.via
        """;

    /// <summary>
    /// A chain the link <paramref name="linkId"/> (inserted in <paramref name="tx"/>, not yet committed) closes that brings
    /// the work of a delegation an administrator recorded on someone else's behalf to that administrator
    /// (<see cref="ChainsToRecorderSql"/>), or null: whoever adds the last link — the delegate naming the administrator
    /// later, or another administrator — the delegator's work would reach the recorder as if they had named themselves,
    /// which only the delegator decides; a recorder who could already do it all is exempt (<see cref="CouldAlreadyDo"/>).
    /// <see cref="Create"/>, the one writer of iam.delegations, refuses such a link; it checks under the delegations'
    /// lock, so two halves of a chain written at once cannot pass each other.
    /// </summary>
    private async Task<(Guid Recorder, Guid Delegator, string RecorderName, string DelegatorName)?> ChainToRecorder(
        Npgsql.NpgsqlTransaction tx, Guid linkId, CancellationToken ct)
    {
        var chains = await tx.Connection!.QueryAsync<(Guid Recorder, Guid Delegator, string RecorderName, string DelegatorName)>(
            tx.Cmd(ChainsToRecorderSql, new { linkId, hops = Hops }, ct));
        foreach (var x in chains)
            if (!await CouldAlreadyDo(x.Recorder, ct)) return x;
        return null;
    }

    /// <summary>A person names or recalls their own delegate only in their own session: an API token — made for an
    /// integration and scoped to processes or the kartable — neither hands its owner's work to someone else nor takes it
    /// back. The administrators' path (<paramref name="admin"/>) is an administrative change, which a token whose scopes
    /// and owner's permissions allow it may make.</summary>
    private static SessionUser Acting(UserContext who, bool admin)
    {
        var me = who.Require();
        if (!admin && me.IsApiToken)
            throw new ApiException(403, "session_required", "جانشین را فقط خود شخص، در نشست خودش، تعیین یا لغو می‌کند؛ توکن API این کار را نمی‌کند.");
        return me;
    }

    public async Task<Guid> Create(UserContext who, DelegationInput input, bool admin, CancellationToken ct)
    {
        var me = Acting(who, admin);
        var from = admin ? input.FromUserId ?? me.Id : me.Id;
        var validFrom = Dates.Utc(input.ValidFrom) ?? DateTime.UtcNow;
        var validTo = Dates.Utc(input.ValidTo, endOfDay: true);
        var errors = new Dictionary<string, string[]>();
        if (input.ToUserId == from) errors["toUserId"] = ["جانشین نمی‌تواند خود شخص باشد."];
        if (validTo is null) errors["validTo"] = ["تاریخ پایان را مشخص کنید."];
        else if (validTo <= validFrom) errors["validTo"] = ["تاریخ پایان باید بعد از آغاز باشد."];
        else if (validTo <= DateTime.UtcNow) errors["validTo"] = ["تاریخ پایان گذشته است."];
        else if ((validTo.Value - validFrom).TotalDays > MaxDays) errors["validTo"] = ["جانشینی بیش از یک سال مجاز نیست."];
        var scope = input.Scope ?? new JsonObject { ["all"] = true };
        var all = scope["all"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        var named = all ? [] : ScopeEntries(scope) ?? [];
        if (!all && named.Count == 0) errors["scope"] = ["دامنهٔ جانشینی را مشخص کنید: همهٔ کارها یا چند فرایند."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (all) scope = new JsonObject { ["all"] = true };
        else scope = new JsonObject { ["processes"] = new JsonArray([.. named.Select(p => (JsonNode)p)]) };

        // someone else's work is not routed to the administrator who records the delegation (directly or through the
        // delegate's own delegations): that is the delegator's decision, unless the administrator could already do it all
        var toActor = from != me.Id && await Reaches(input.ToUserId, me.Id, validFrom, validTo!.Value, ct);
        if (toActor && !await CouldAlreadyDo(me.Id, ct))
        {
            var direct = input.ToUserId == me.Id;
            await audit.Log(who, "delegation.refused", "delegation", null, new
            {
                from, to = input.ToUserId, scope, validFrom, validTo, reason = direct ? "delegate_is_actor" : "chain_reaches_actor",
            }, ct: ct);
            throw ApiException.Forbidden(direct
                ? "جانشینی را که کارها و تأییدهای کس دیگری را به خودتان می‌سپارد باید خود آن شخص ثبت کند."
                : "جانشین انتخاب‌شده کارهایش را مستقیم یا با واسطه به شما سپرده است؛ این جانشینی کارهای اصیل را به شما می‌رساند و باید خود اصیل آن را ثبت کند.");
        }

        var id = Guid.CreateVersion7();
        (Guid Recorder, Guid Delegator, string RecorderName, string DelegatorName)? chain = null;
        try
        {
            await Write();
        }
        catch (ApiException) when (chain is { } x)
        {
            // recorded once the transaction rolled the link back (written in it, the record would go too)
            await audit.Log(who, "delegation.refused", "delegation", null, new
            {
                from, to = input.ToUserId, reason = "chain_reaches_recorder", recorder = x.Recorder, delegator = x.Delegator,
            }, ct: ct);
            throw;
        }
        return id;

        Task Write() => db.Tx(async (c, tx) =>
        {
            // before the delegations below are read: of two written at once, the second sees the first
            await c.ExecuteAsync(tx.Cmd(LockSql, null, ct));
            var people = (await c.QueryAsync<(Guid Id, string Name, string Status)>(tx.Cmd(
                "select id, display_name, status from iam.users where id = any(@ids) and deleted_at is null", new { ids = new[] { from, input.ToUserId } }, ct))).ToDictionary(x => x.Id);
            if (!people.ContainsKey(from)) throw ApiException.BadRequest("کاربر اصلی پیدا نشد.");
            if (!people.TryGetValue(input.ToUserId, out var to)) throw ApiException.BadRequest("جانشین پیدا نشد.");
            if (to.Status != "active") throw ApiException.BadRequest("حساب جانشین غیرفعال است.");
            List<(Guid Id, string Key, Guid SecurableId)> processes = [];
            if (!all)
            {
                // a process the person may not see is not found, as one that does not exist (the same answer for both)
                processes = await Visible(who, (await c.QueryAsync<(Guid Id, string Key, Guid SecurableId)>(tx.Cmd(
                    "select id, key, securable_id from bpm.processes where deleted_at is null and (id = any(@ids) or key = any(@named))",
                    new { ids = named.Select(n => Guid.TryParse(n, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray(), named = named.ToArray() }, ct))).ToList(), ct);
                if (named.Any(n => !processes.Any(p => Names(n, p)))) throw ApiException.BadRequest("بعضی از فرایندهای انتخاب‌شده پیدا نشدند.");
                // kept by id: a key names whichever process holds it, also one created after this one is deleted
                scope = new JsonObject { ["processes"] = new JsonArray([.. processes.Select(p => p.Id).Distinct().Select(pid => (JsonNode)pid.ToString())]) };
            }
            // one delegate per scope and time: overlapping windows clash when either covers everything or they share a
            // process, named by id or by key (a scope without a process list counts as everything, as the kartable shows it)
            var overlapping = await c.QueryAsync<JsonNode>(tx.Cmd("""
                select scope from iam.delegations
                where from_user = @from and revoked_at is null and valid_from < @validTo and valid_to > @validFrom
                """, new { from, validFrom, validTo }, ct));
            foreach (var other in overlapping)
            {
                var otherAll = other["all"]?.GetValueKind() == System.Text.Json.JsonValueKind.True || other["processes"] is not JsonArray;
                if (all || otherAll || (ScopeEntries(other) ?? []).Any(n => processes.Any(p => Names(n, p))))
                    throw ApiException.Conflict("در این بازه جانشینی دیگری با همین دامنه ثبت شده است؛ ابتدا آن را لغو کنید.", "overlap");
            }
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.delegations (id, from_user, to_user, scope, valid_from, valid_to, reason, created_by)
                values (@id, @from, @to, @scope, @validFrom, @validTo, @reason, @by)
                """, new { id, from, to = input.ToUserId, scope = new Jsonb(scope), validFrom, validTo, reason = IdentityText.Trim(input.Reason), by = me.Id }, ct));
            // nor does a link added later pass someone's work on to the administrator who recorded their delegation
            if ((chain = await ChainToRecorder(tx, id, ct)) is { } closed)
                throw ApiException.Forbidden(
                    $"با این جانشینی کارها و تأییدهای «{closed.DelegatorName}» به «{closed.RecorderName}» می‌رسد که جانشینی «{closed.DelegatorName}» را از طرف او ثبت کرده است؛ " +
                    $"سپردن کار کسی به ثبت‌کنندهٔ جانشینی‌اش تصمیم خود اوست. جانشین دیگری انتخاب کنید یا از «{closed.DelegatorName}» بخواهید جانشینی‌اش را خودش ثبت کند.");
            await audit.Log(who, "delegation.created", "delegation", id.ToString(), new
            {
                from, to = input.ToUserId, scope, validFrom, validTo, input.Reason, onBehalf = from != me.Id, toActor,
            }, tx: tx, ct: ct);
            await notifier.Add(tx, Notice.Of(input.ToUserId, "delegation.created", "جانشینی به شما سپرده شد",
                $"{people[from].Name} از {Jalali.Format(validFrom, true, true)} تا {Jalali.Format(validTo!.Value, true, true)} شما را جانشین خود کرد{(all ? "" : " (برای فرایندهای مشخص)")}.",
                "/my-access?tab=delegations"), ct);
            if (from != me.Id)
                await notifier.Add(tx, Notice.Of(from, "delegation.created", "برای شما جانشین تعیین شد",
                    $"{who.DisplayName} از {Jalali.Format(validFrom, true, true)} تا {Jalali.Format(validTo!.Value, true, true)} «{to.Name}» را جانشین شما کرد.",
                    "/my-access?tab=delegations"), ct);
            if (BeforeCommit.Value is { } hold) await hold();
        }, ct);
    }

    public async Task Revoke(UserContext who, Guid id, bool admin, CancellationToken ct)
    {
        var me = Acting(who, admin);
        await db.Tx(async (c, tx) =>
        {
            var d = await c.QueryFirstOrDefaultAsync<(Guid FromUser, Guid ToUser, DateTime? RevokedAt)>(tx.Cmd(
                "select from_user, to_user, revoked_at from iam.delegations where id = @id for update", new { id }, ct));
            if (d.FromUser == Guid.Empty) throw ApiException.NotFound();
            if (!admin && d.FromUser != me.Id) throw ApiException.Forbidden();
            if (d.RevokedAt is not null) return;
            await c.ExecuteAsync(tx.Cmd("update iam.delegations set revoked_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "delegation.revoked", "delegation", id.ToString(), new { d.FromUser, d.ToUser }, tx: tx, ct: ct);
            await notifier.Add(tx, Notice.Of(d.ToUser, "delegation.revoked", "جانشینی لغو شد",
                $"جانشینی‌ای که به شما سپرده شده بود را {who.DisplayName} لغو کرد.", "/my-access?tab=delegations"), ct);
        }, ct);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var me = api.Group("/me/delegations", "identity");
        me.MapGet("/", async (UserContext who, DelegationService svc, CancellationToken ct) => Results.Ok(await svc.List(who.Require().Id, false, ct)));
        me.MapPost("/", async (DelegationInput input, UserContext who, DelegationService svc, CancellationToken ct) =>
            Results.Ok(new { id = await svc.Create(who, input with { FromUserId = null }, admin: false, ct) }));
        me.MapDelete("/{id:guid}", async (Guid id, UserContext who, DelegationService svc, CancellationToken ct) =>
        {
            await svc.Revoke(who, id, admin: false, ct);
            return Results.Ok(new { ok = true });
        });
        // processes the person may pick for a scoped delegation (security trimmed)
        me.MapGet("/processes", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            var rows = (await db.Query<(Guid Id, Guid SecurableId, string Name)>(
                "select id, securable_id, name from bpm.processes where deleted_at is null and status <> 'archived' order by name limit 1000", ct: ct)).ToList();
            var visible = await access.Filter(who, rows.Select(r => r.SecurableId), Perm.BrowseStructure, ct);
            return Results.Ok(rows.Where(r => visible.Contains(r.SecurableId)).Select(r => new { r.Id, r.Name }));
        });

        var adm = api.Group("/admin/delegations", "identity");
        adm.MapGet("/", async (Guid? userId, bool? active, UserContext who, AccessService access, DelegationService svc, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ViewAuditLog);
            return Results.Ok(await svc.List(userId, active == true, ct));
        });
        adm.MapPost("/", async (DelegationInput input, UserContext who, AccessService access, DelegationService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            if (input.FromUserId is { } f && f != who.Id) await access.DemandContains(who, f, ct);
            return Results.Ok(new { id = await svc.Create(who, input, admin: true, ct) });
        });
        adm.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, DelegationService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await svc.Revoke(who, id, admin: true, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
