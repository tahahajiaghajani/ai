using System.Text.Json;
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

namespace Raval.Modules.Identity;

public sealed record AccessReviewInput(string? Name, string? Kind, Guid? SecurableId, Guid? GroupId, Guid ReviewerId, DateTime? DueAt,
    string? Description, string? DefaultDecision, bool? AutoApply);
public sealed record ReviewDecisionInput(string? Decision, string? Note);

/// <summary>
/// Periodic access reviews (certification): a snapshot of who may do what on a securable (its effective ACL) or of a
/// local group's members is handed to a reviewer, who marks each line keep or remove; completing the review applies
/// the removals (audited). Undecided lines take the review's default decision when it is completed or, with
/// auto-apply, when it is overdue. Nobody certifies their own access.
/// </summary>
public sealed class AccessReviewService(Db db, AccessService access, Securables securables, AuditService audit, Notifier notifier, PrincipalDirectory directory,
    SodService sod)
{
    private sealed class ReviewRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "securable";
        public Guid? SecurableId { get; set; }
        public Guid? GroupId { get; set; }
        public Guid ReviewerId { get; set; }
        public DateTime? DueAt { get; set; }
        public string Status { get; set; } = "";
        public string? DefaultDecision { get; set; }
        public bool AutoApply { get; set; }
        public Guid? CreatedBy { get; set; }
    }

    private sealed class ItemRow
    {
        public Guid Id { get; set; }
        public Guid? AssignmentId { get; set; }
        public string? PrincipalType { get; set; }
        public Guid? PrincipalId { get; set; }
        public string? Decision { get; set; }
        public Guid? DecidedBy { get; set; }
        public JsonNode? Snapshot { get; set; }
    }

    private const string ItemColumns = "id, assignment_id, principal_type, principal_id, decision, decided_by, snapshot";

    /// <summary>Whether the line's principal includes the person: their own grant, or one to a group, unit or business
    /// role they are in («everyone» is left to <see cref="RemovalRefused"/>).</summary>
    private async Task<bool> Covers(UserContext who, ItemRow line, CancellationToken ct)
    {
        if (who.User is not { } me || line.PrincipalId is not { } pid) return false;
        if (line.PrincipalType == "user") return pid == me.Id;
        if (line.PrincipalType is not ("group" or "org_unit" or "role")) return false;
        var a = new AssignmentRow
        {
            PrincipalType = line.PrincipalType,
            PrincipalId = pid,
            ScopeUnitId = Guid.TryParse(line.Snapshot?["scopeUnitId"]?.GetValue<string>(), out var scope) ? scope : null,
            IncludeDescendants = line.Snapshot?["includeDescendants"]?.GetValue<bool>() == true,
        };
        return AccessService.PrincipalMatches(a, await access.Principals(me.Id, ct));
    }

    /// <summary>
    /// Why <paramref name="who"/> may not remove what the line names (null when they may), by the rules of removing it
    /// directly: on the system root only someone who manages it and holds every right of the level (deny or allow, as
    /// <see cref="Securables.RemoveAssignment"/>); elsewhere lifting a deny gives rights, so only the securable's
    /// permission managers; a group member leaves only within what the group carries (as on the group page). Taking an
    /// allow away from a workspace, list or process is what reviewers certify and stays theirs.
    /// </summary>
    private async Task<string?> RemovalRefused(UserContext who, ReviewRow r, ItemRow line, CancellationToken ct)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return null;
        if (r.Kind == "group")
        {
            if (r.GroupId is not { } gid || line.PrincipalId is not { } uid) return null;
            try { await access.DemandGrantable(who, "group", gid, ct, self: uid == who.User?.Id); }
            catch (ApiException e) { return e.Message; }
            return null;
        }
        if (line.AssignmentId is not { } aid) return null;
        var a = await db.One<(Guid SecurableId, string Effect, long Permissions)>("""
            select ra.securable_id, ra.effect, pl.permissions
            from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id where ra.id = @aid
            """, new { aid }, ct);
        if (a.SecurableId == Guid.Empty) return null; // removed meanwhile
        var mine = await access.Effective(who, a.SecurableId, ct);
        if (a.SecurableId == WellKnown.SystemSecurable)
        {
            if (!Securables.CanManageAcl(mine, a.SecurableId)) return "دسترسی‌های ریشهٔ سامانه را فقط مدیر امنیت یا مدیر سامانه برمی‌دارد.";
            if (((Perm)a.Permissions & ~mine) != Perm.None) return "سطحی با دسترسی‌هایی بیش از دسترسی خودتان را نمی‌توانید بدهید یا بگیرید.";
        }
        else if (a.Effect == "deny" && !Securables.CanManageAcl(mine, a.SecurableId))
            return "برداشتن «منع» دسترسی می‌دهد؛ آن را مدیر دسترسی‌های همین مورد انجام دهد.";
        return null;
    }

    /// <summary>The person behind a user id, as the access checks see them (null when gone or disabled).</summary>
    private async Task<UserContext?> ContextOf(Guid userId, CancellationToken ct)
    {
        var u = await db.One<(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin)>("""
            select id, username::text, display_name, org_unit_id, is_system_admin from iam.users where id = @userId and deleted_at is null and status = 'active'
            """, new { userId }, ct);
        return u.Id == Guid.Empty ? null : UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, ""));
    }

    private async Task<ReviewRow> Load(Guid id, CancellationToken ct) =>
        await db.One<ReviewRow>("select id, name, kind, securable_id, group_id, reviewer_id, due_at, status, default_decision, auto_apply, created_by from iam.access_reviews where id = @id",
            new { id }, ct) ?? throw ApiException.NotFound("بازبینی پیدا نشد.");

    public async Task<Guid> Create(UserContext who, AccessReviewInput input, CancellationToken ct)
    {
        var kind = input.Kind ?? (input.GroupId is not null ? "group" : "securable");
        var errors = new Dictionary<string, string[]>();
        if (kind is not ("securable" or "group")) errors["kind"] = ["نوع بازبینی شناخته نیست."];
        if (kind == "securable" && input.SecurableId is null) errors["securableId"] = ["موردی را برای بازبینی انتخاب کنید."];
        if (kind == "group" && input.GroupId is null) errors["groupId"] = ["گروه را انتخاب کنید."];
        if (input.DefaultDecision is not (null or "keep" or "remove")) errors["defaultDecision"] = ["تصمیم پیش‌فرض باید «نگه‌داشتن» یا «حذف» باشد."];
        var due = Dates.Utc(input.DueAt, endOfDay: true) ?? DateTime.UtcNow.AddDays(14);
        if (due <= DateTime.UtcNow) errors["dueAt"] = ["مهلت گذشته است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var reviewer = await db.One<(Guid Id, string Name)>("select id, display_name from iam.users where id = @id and deleted_at is null and status = 'active'", new { id = input.ReviewerId }, ct);
        if (reviewer.Id == Guid.Empty) throw ApiException.BadRequest("بازبین پیدا نشد یا غیرفعال است.");

        string name;
        Guid? securableId = null, groupId = null;
        var items = new List<(Guid? AssignmentId, string PrincipalType, Guid? PrincipalId, JsonNode Snapshot)>();
        if (kind == "securable")
        {
            var s = await access.Securable(input.SecurableId!.Value, ct) ?? throw ApiException.NotFound("مورد پیدا نشد.");
            securableId = s.AclId; // the review covers the ACL that actually applies
            var aclTitle = (await access.Securable(s.AclId, ct))?.Title ?? s.Title;
            name = IdentityText.Trim(input.Name) ?? $"بازبینی دسترسی‌های «{aclTitle}»";
            foreach (var a in await securables.List(s.AclId, ct))
            {
                var snap = JsonSerializer.SerializeToNode(a, Json.Options)!.AsObject();
                if (a.Principal.Type is "group" or "org_unit" or "role")
                    snap["people"] = (await directory.UsersOf(a.Principal.Type, a.Principal.Id, a.ScopeUnitId, a.IncludeDescendants, ct)).Count;
                items.Add((a.Id, a.Principal.Type, a.Principal.Id, snap));
            }
        }
        else
        {
            var g = await db.One<(Guid Id, string Name, string Kind)>("select id, name, kind from iam.groups where id = @id and deleted_at is null", new { id = input.GroupId }, ct);
            if (g.Id == Guid.Empty) throw ApiException.NotFound("گروه پیدا نشد.");
            if (g.Kind != "local") throw ApiException.BadRequest("فقط اعضای گروه‌های محلی بازبینی می‌شوند (اعضای گروه پویا با قاعده و گروه دامنه از Active Directory می‌آیند).");
            groupId = g.Id;
            name = IdentityText.Trim(input.Name) ?? $"بازبینی اعضای گروه «{g.Name}»";
            foreach (var m in await db.Rows("""
                    select gm.user_id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name, gm.added_at, gm.expires_at, gm.source
                    from iam.group_members gm join iam.users u on u.id = gm.user_id and u.deleted_at is null
                    left join iam.org_units ou on ou.id = u.org_unit_id
                    where gm.group_id = @gid and gm.source = 'manual' and (gm.expires_at is null or gm.expires_at > now())
                    order by u.display_name
                    """, new { gid = g.Id }, ct))
                items.Add((null, "user", Guid.Parse(m["userId"]!.GetValue<string>()), m));
        }
        if (items.Count == 0) throw ApiException.BadRequest("چیزی برای بازبینی نیست.");

        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.access_reviews (id, name, kind, securable_id, group_id, reviewer_id, due_at, status, created_by, description, default_decision, auto_apply)
                values (@id, @name, @kind, @securableId, @groupId, @reviewer, @due, 'open', @by, @d, @dd, @auto)
                """, new
            {
                id, name, kind, securableId, groupId, reviewer = reviewer.Id, due, by = who.User?.Id, d = IdentityText.Trim(input.Description),
                dd = input.DefaultDecision, auto = input.AutoApply == true,
            }, ct));
            foreach (var i in items)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.access_review_items (id, review_id, assignment_id, snapshot, principal_type, principal_id)
                    values (@iid, @id, @a, @snap, @pt, @pid)
                    """, new { iid = Guid.CreateVersion7(), id, a = i.AssignmentId, snap = new Jsonb(i.Snapshot), pt = i.PrincipalType, pid = i.PrincipalId }, ct));
            await audit.Log(who, "access_review.created", "access_review", id.ToString(), new { name, kind, securableId, groupId, reviewer = reviewer.Id, due, items = items.Count }, tx: tx, ct: ct);
            await notifier.Add(tx, Notice.Of(reviewer.Id, "access.review", "بازبینی دسترسی به شما سپرده شد",
                $"«{name}» با {PersianText.ToPersianDigits(items.Count.ToString())} مورد، مهلت {Jalali.Format(due, false, true)}.", $"/my-access?tab=reviews&review={id}", new { review = id }), ct);
        }, ct);
        return id;
    }

    public Task<List<JsonObject>> List(Guid? reviewerId, string? status, CancellationToken ct, Guid? id = null) => db.Rows("""
        select r.id, r.name, r.kind, r.securable_id, s.title as securable_title, s.type as securable_type, r.group_id, g.name as group_name,
               r.reviewer_id, u.display_name as reviewer_name, r.due_at, r.status, r.created_at, r.completed_at, r.default_decision, r.auto_apply,
               cb.display_name as created_by_name, (r.status = 'open' and r.due_at < now()) as overdue,
               (select count(*) from iam.access_review_items i where i.review_id = r.id)::int as items,
               (select count(*) from iam.access_review_items i where i.review_id = r.id and i.decision is not null)::int as decided,
               (select count(*) from iam.access_review_items i where i.review_id = r.id and i.decision = 'remove')::int as removals
        from iam.access_reviews r
        join iam.users u on u.id = r.reviewer_id
        left join iam.securables s on s.id = r.securable_id
        left join iam.groups g on g.id = r.group_id
        left join iam.users cb on cb.id = r.created_by
        where (@reviewerId::uuid is null or r.reviewer_id = @reviewerId) and (@status::text is null or r.status = @status) and (@id::uuid is null or r.id = @id)
        order by (r.status = 'open') desc, r.due_at nulls last, r.created_at desc
        limit 500
        """, new { reviewerId, status, id }, ct);

    public async Task<JsonObject> Get(UserContext who, Guid id, CancellationToken ct)
    {
        var r = await Load(id, ct);
        await DemandReviewerOrAdmin(who, r, ct);
        var head = (await List(null, null, ct, id)).FirstOrDefault() ?? throw ApiException.NotFound("بازبینی پیدا نشد.");
        head["description"] = await db.Scalar<string?>("select description from iam.access_reviews where id = @id", new { id }, ct);
        head["lines"] = new JsonArray([.. (await db.Rows("""
            select i.id, i.assignment_id, i.principal_type, i.principal_id, i.snapshot, i.decision, i.note, i.decided_at, d.display_name as decided_by_name, i.applied_at,
                   (i.assignment_id is null or exists(select 1 from iam.role_assignments ra where ra.id = i.assignment_id)) as still_present
            from iam.access_review_items i left join iam.users d on d.id = i.decided_by
            where i.review_id = @id
            order by i.principal_type, i.snapshot->>'levelName', coalesce(i.snapshot->'principal'->>'name', i.snapshot->>'displayName')
            """, new { id }, ct)).Cast<JsonNode>()]);
        head["canDecide"] = r.Status == "open" && (r.ReviewerId == who.Id || (await access.Global(who, ct)).Has(Perm.ManageSecurity));
        return head;
    }

    private async Task DemandReviewerOrAdmin(UserContext who, ReviewRow r, CancellationToken ct)
    {
        var me = who.Require();
        if (r.ReviewerId == me.Id) return;
        var g = await access.Global(who, ct);
        if (!g.Has(Perm.ManageSecurity) && !g.Has(Perm.ViewAuditLog)) throw ApiException.Forbidden();
    }

    private async Task DemandDecider(UserContext who, ReviewRow r, CancellationToken ct)
    {
        var me = who.Require();
        if (r.Status != "open") throw ApiException.Conflict("این بازبینی بسته شده است.", "closed");
        if (r.ReviewerId != me.Id && !(await access.Global(who, ct)).Has(Perm.ManageSecurity)) throw ApiException.Forbidden("فقط بازبینِ تعیین‌شده تصمیم می‌گیرد.");
    }

    public async Task Decide(UserContext who, Guid id, Guid itemId, string? decision, string? note, CancellationToken ct)
    {
        var r = await Load(id, ct);
        await DemandDecider(who, r, ct);
        if (decision is not ("keep" or "remove" or null)) throw ApiException.BadRequest("تصمیم باید «نگه‌داشتن» یا «حذف» باشد.");
        var item = await db.One<ItemRow>($"select {ItemColumns} from iam.access_review_items where id = @itemId and review_id = @id",
            new { id, itemId }, ct) ?? throw ApiException.NotFound();
        if (decision is not null && await Covers(who, item, ct))
            throw ApiException.Forbidden("دربارهٔ دسترسی خودتان (یا گروه، واحد و سمتی که در آن هستید) نمی‌توانید تصمیم بگیرید؛ مدیر امنیت دیگری این مورد را بررسی کند.");
        if (decision == "remove" && await RemovalRefused(who, r, item, ct) is { } why) throw ApiException.Forbidden(why);
        await db.Exec("update iam.access_review_items set decision = @decision, note = @note, decided_at = case when @decision is null then null else now() end, decided_by = @by where id = @itemId",
            new { itemId, decision, note = IdentityText.Trim(note), by = who.Id }, ct);
    }

    public async Task<int> DecideAll(UserContext who, Guid id, string decision, CancellationToken ct)
    {
        var r = await Load(id, ct);
        await DemandDecider(who, r, ct);
        if (decision is not ("keep" or "remove")) throw ApiException.BadRequest("تصمیم باید «نگه‌داشتن» یا «حذف» باشد.");
        // lines covering the decider, and removals they could not make directly, stay undecided
        var ids = new List<Guid>();
        foreach (var line in await db.Query<ItemRow>($"select {ItemColumns} from iam.access_review_items where review_id = @id and decision is null", new { id }, ct))
            if (!await Covers(who, line, ct) && (decision != "remove" || await RemovalRefused(who, r, line, ct) is null)) ids.Add(line.Id);
        return await db.Exec("""
            update iam.access_review_items set decision = @decision, decided_at = now(), decided_by = @by
            where review_id = @id and decision is null and id = any(@ids)
            """, new { id, decision, by = who.Id, ids = ids.ToArray() }, ct);
    }

    /// <summary>
    /// Applies the decisions (undecided lines take the default decision) and closes the review. The removals are held to
    /// separation of duties as the same removals on the permissions panel and the group page are (taking back a deny, or
    /// a membership that carried one, gives what it withheld): a completion that would give someone both sides of a
    /// blocking rule is refused (<see cref="SodConflict"/>); a review that applies itself leaves the lines behind it
    /// unapplied, noted, and applies the rest.
    /// </summary>
    public async Task<object> Complete(UserContext who, Guid id, bool auto, CancellationToken ct)
    {
        var r = await Load(id, ct);
        if (!auto) await DemandDecider(who, r, ct);
        else if (r.Status != "open") return new { removed = 0 };
        var undecided = await db.Scalar<int>("select count(*) from iam.access_review_items where review_id = @id and decision is null", new { id }, ct);
        var fallback = r.DefaultDecision ?? (auto ? "keep" : null);
        if (undecided > 0 && fallback is null)
            throw ApiException.Conflict($"{PersianText.ToPersianDigits(undecided.ToString())} مورد هنوز تصمیم ندارد.", "undecided");

        // a removal is made only when someone who answers for it could make it directly: the person completing the
        // review, or whoever decided the line (for the default decision of a review that applies itself, its creator,
        // who chose the default); a review is never a way around the rules of the permissions panel and group pages
        var contexts = new Dictionary<Guid, UserContext?>();
        async Task<bool> MayRemove(ItemRow line)
        {
            if (!auto && await RemovalRefused(who, r, line, ct) is null) return true;
            var answers = line.Decision is null ? (auto ? r.CreatedBy : null) : line.DecidedBy;
            if (answers is not { } uid) return false;
            if (!contexts.TryGetValue(uid, out var ctx)) contexts[uid] = ctx = await ContextOf(uid, ct);
            return ctx is not null && await RemovalRefused(ctx, r, line, ct) is null;
        }
        var refused = new HashSet<Guid>();
        foreach (var line in await db.Query<ItemRow>($"""
                     select {ItemColumns} from iam.access_review_items where review_id = @id and (decision = 'remove' or (decision is null and @fallback = 'remove'))
                     """, new { id, fallback }, ct))
            if (!await MayRemove(line)) refused.Add(line.Id);
        if (refused.Count > 0 && !auto)
            throw ApiException.Forbidden($"{PersianText.ToPersianDigits(refused.Count.ToString())} مورد را نه شما و نه تصمیم‌گیرنده‌اش نمی‌توانید مستقیم حذف کنید؛ " +
                                         "آن‌ها را «نگه‌داشتن» کنید یا مدیری با همان دسترسی بازبینی را کامل کند.");

        // lines a review that applies itself leaves because of separation of duties, with why
        var held = new Dictionary<Guid, string>();
        while (true)
        {
            try { return await Apply(who, r, auto, fallback, undecided, refused, held, ct); }
            catch (SodConflict e) when (auto)
            {
                var pending = (await db.Query<ItemRow>($"""
                    select {ItemColumns} from iam.access_review_items where review_id = @id and (decision = 'remove' or (decision is null and @fallback = 'remove'))
                    """, new { id, fallback }, ct)).Where(l => !refused.Contains(l.Id) && !held.ContainsKey(l.Id)).ToList();
                var behind = await LinesBehind(r, pending, e.UserId, ct);
                // whatever the culprit, every attempt leaves at least one more line: the loop ends
                foreach (var line in behind.Count > 0 ? behind : pending)
                    held[line.Id] = $"اعمال نشد: با این حذف «{e.Person}» هر دو سوی قاعدهٔ تفکیک وظایف «{e.RuleName}» را می‌داشت";
            }
        }
    }

    /// <summary>
    /// The removals behind a separation-of-duties conflict of <paramref name="userId"/>: their membership (a group's
    /// review), or a deny that includes them (a securable's review: only a deny taken back gives rights).
    /// </summary>
    private async Task<List<ItemRow>> LinesBehind(ReviewRow r, List<ItemRow> lines, Guid userId, CancellationToken ct)
    {
        if (r.Kind == "group") return [.. lines.Where(l => l.PrincipalId == userId)];
        var aids = lines.Where(l => l.AssignmentId is not null).Select(l => l.AssignmentId!.Value).ToArray();
        var denies = (await db.Query<AssignmentRow>("""
            select id, securable_id, principal_type, principal_id, scope_unit_id, include_descendants, effect from iam.role_assignments
            where id = any(@aids) and effect = 'deny'
            """, new { aids }, ct)).ToDictionary(a => a.Id);
        if (denies.Count == 0) return [];
        var person = await access.Principals(userId, ct);
        return [.. lines.Where(l => l.AssignmentId is { } aid && denies.TryGetValue(aid, out var a) && AccessService.PrincipalMatches(a, person))];
    }

    private async Task<object> Apply(UserContext who, ReviewRow r, bool auto, string? fallback, int undecided, HashSet<Guid> refused, Dictionary<Guid, string> held,
        CancellationToken ct)
    {
        var id = r.Id;
        var removed = 0;
        var affectedUsers = new HashSet<Guid>();
        await sod.Guard(who, "access_review.completed", async (c, tx, check) =>
        {
            var lines = (await c.QueryAsync<ItemRow>(tx.Cmd($"""
                select {ItemColumns} from iam.access_review_items where review_id = @id and (decision = 'remove' or (decision is null and @fallback = 'remove'))
                """, new { id, fallback }, ct))).Where(l => !refused.Contains(l.Id) && !held.ContainsKey(l.Id)).ToList();
            // separation of duties: what the removals may give, read before they are made (the people of a group's
            // review; everyone, under the rules on levels held where the reviewed ACL is read)
            if (r.Kind == "group")
                await check.Before([.. lines.Where(l => l.PrincipalId is not null).Select(l => l.PrincipalId!.Value).Distinct()], ct);
            else if (lines.Where(l => l.AssignmentId is not null).Select(l => l.AssignmentId!.Value).ToArray() is { Length: > 0 } aids)
                await check.BeforeAcls([.. await c.QueryAsync<Guid>(tx.Cmd("select distinct securable_id from iam.role_assignments where id = any(@aids)", new { aids }, ct))], ct);
            if (undecided > 0)
                await c.ExecuteAsync(tx.Cmd("update iam.access_review_items set decision = @fallback, decided_at = now(), note = coalesce(note, 'تصمیم پیش‌فرض') where review_id = @id and decision is null",
                    new { id, fallback }, ct));
            if (refused.Count > 0)
                await c.ExecuteAsync(tx.Cmd("update iam.access_review_items set note = 'اعمال نشد: تصمیم‌گیرنده دسترسی حذف مستقیم آن را نداشت' where id = any(@refused)",
                    new { refused = refused.ToArray() }, ct));
            foreach (var (lid, note) in held)
                await c.ExecuteAsync(tx.Cmd("update iam.access_review_items set note = @note where id = @lid", new { lid, note }, ct));
            foreach (var line in lines)
            {
                if (r.Kind == "securable" && line.AssignmentId is { } aid)
                {
                    var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select s.* from iam.role_assignments ra join iam.securables s on s.id = ra.securable_id where ra.id = @aid",
                        new { aid }, ct));
                    if (s is null) continue;
                    await c.ExecuteAsync(tx.Cmd("delete from iam.role_assignments where id = @aid", new { aid }, ct));
                    await audit.Log(who, "permissions.revoked", s.Type, s.Id.ToString(), new { assignment = aid, title = s.Title, review = id, snapshot = line.Snapshot }, s.WorkspaceId, tx, ct);
                    removed++;
                }
                else if (r.Kind == "group" && r.GroupId is { } gid && line.PrincipalId is { } uid)
                {
                    var n = await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where group_id = @gid and user_id = @uid and source = 'manual'", new { gid, uid }, ct));
                    if (n == 0) continue;
                    await audit.Log(who, "group.member_removed", "group", gid.ToString(), new { user = uid, review = id }, tx: tx, ct: ct);
                    affectedUsers.Add(uid);
                    removed++;
                }
                await c.ExecuteAsync(tx.Cmd("update iam.access_review_items set applied_at = now() where id = @lid", new { lid = line.Id }, ct));
            }
            await c.ExecuteAsync(tx.Cmd("update iam.access_reviews set status = 'completed', completed_at = now(), applied_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "access_review.completed", "access_review", id.ToString(),
                new { r.Name, removed, defaulted = undecided, auto, notApplied = refused.Count + held.Count, separationOfDuties = held.Count }, tx: tx, ct: ct);
            if (r.CreatedBy is { } creator && creator != who.User?.Id)
                await notifier.Add(tx, Notice.Of(creator, "access.review", "بازبینی دسترسی کامل شد",
                    $"«{r.Name}» بسته شد؛ {PersianText.ToPersianDigits(removed.ToString())} دسترسی حذف شد.", "/admin/access?tab=reviews"), ct);
        }, ct);
        access.InvalidateSecurables();
        foreach (var u in affectedUsers) access.InvalidatePrincipals(u);
        return new { removed, defaulted = undecided };
    }

    public async Task Cancel(UserContext who, Guid id, CancellationToken ct)
    {
        var r = await Load(id, ct);
        if (r.Status != "open") throw ApiException.Conflict("این بازبینی بسته شده است.", "closed");
        await db.Exec("update iam.access_reviews set status = 'cancelled', completed_at = now() where id = @id", new { id }, ct);
        await audit.Log(who, "access_review.cancelled", "access_review", id.ToString(), new { r.Name }, ct: ct);
    }

    /// <summary>Daily: remind reviewers of reviews due within three days or overdue; apply overdue auto-apply reviews.</summary>
    public async Task<object> Housekeeping(CancellationToken ct)
    {
        var system = UserContext.System();
        var applied = 0;
        foreach (var id in await db.Query<Guid>("select id from iam.access_reviews where status = 'open' and auto_apply and due_at < now()", ct: ct))
        {
            await Complete(system, id, auto: true, ct);
            applied++;
        }
        var due = (await db.Query<(Guid Id, string Name, Guid ReviewerId, DateTime DueAt)>("""
            select id, name, reviewer_id, due_at from iam.access_reviews
            where status = 'open' and due_at < now() + interval '3 days' and (reminded_at is null or reminded_at < now() - interval '20 hours')
            """, ct: ct)).ToList();
        foreach (var r in due)
            await db.Tx(async (c, tx) =>
            {
                var overdue = r.DueAt < DateTime.UtcNow;
                await notifier.Add(tx, Notice.Of(r.ReviewerId, "access.review", overdue ? "مهلت بازبینی دسترسی گذشته است" : "مهلت بازبینی دسترسی نزدیک است",
                    $"«{r.Name}»، مهلت {Jalali.Format(r.DueAt, false, true)}.", $"/my-access?tab=reviews&review={r.Id}"), ct);
                await c.ExecuteAsync(tx.Cmd("update iam.access_reviews set reminded_at = now() where id = @id", new { id = r.Id }, ct));
            }, ct);
        await notifier.Flush();
        return new { applied, reminded = due.Count };
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var adm = api.Group("/admin/access-reviews", "identity");
        adm.MapGet("/", async (string? status, UserContext who, AccessService access, AccessReviewService svc, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await svc.List(null, status, ct));
        });
        adm.MapPost("/", async (AccessReviewInput input, UserContext who, AccessService access, AccessReviewService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            return Results.Ok(new { id = await svc.Create(who, input, ct) });
        });
        adm.MapPost("/{id:guid}/cancel", async (Guid id, UserContext who, AccessService access, AccessReviewService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            await svc.Cancel(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        var g = api.Group("/access-reviews", "identity");
        g.MapGet("/", async (UserContext who, AccessReviewService svc, CancellationToken ct) => Results.Ok(await svc.List(who.Require().Id, null, ct)));
        g.MapGet("/{id:guid}", async (Guid id, UserContext who, AccessReviewService svc, CancellationToken ct) => Results.Ok(await svc.Get(who, id, ct)));
        g.MapPut("/{id:guid}/items/{itemId:guid}", async (Guid id, Guid itemId, ReviewDecisionInput input, UserContext who, AccessReviewService svc, CancellationToken ct) =>
        {
            await svc.Decide(who, id, itemId, input.Decision, input.Note, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/decide-all", async (Guid id, ReviewDecisionInput input, UserContext who, AccessReviewService svc, CancellationToken ct) =>
            Results.Ok(new { changed = await svc.DecideAll(who, id, input.Decision ?? "", ct) }));
        g.MapPost("/{id:guid}/complete", async (Guid id, UserContext who, AccessReviewService svc, CancellationToken ct) =>
            Results.Ok(await svc.Complete(who, id, auto: false, ct)));
    }
}
