using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using Change = Raval.Modules.Demo.DemoPmo.Change;
using Charter = Raval.Modules.Demo.DemoPmo.Charter;
using Clearance = Raval.Modules.Demo.DemoHr.Clearance;
using DocApproval = Raval.Modules.Demo.DemoEdms.DocApproval;
using Invoice = Raval.Modules.Demo.DemoPmo.Invoice;
using Leave = Raval.Modules.Demo.DemoHr.Leave;
using Letter = Raval.Modules.Demo.DemoEdms.Letter;
using Loan = Raval.Modules.Demo.DemoEdms.Loan;
using Recruitment = Raval.Modules.Demo.DemoHr.Recruitment;
using Risk = Raval.Modules.Demo.DemoPmo.Risk;

namespace Raval.Tests.Demo;

/// <summary>
/// No demo process gets stuck (docs/DEMO_FA.md): every published process of the demo, started by every demo person who may
/// start it — as GET /api/processes/startable answers that person —, with data taking each branch (both sides of every
/// condition's boundary, every outcome of its decisions, its loops) is driven to its end, each step completed by whoever it
/// lands with (its assignee, or someone of its queue). No step may be left without an assignee or candidates, with someone
/// the four-eyes rule keeps from doing it, or with an incident; every case ends where its branches say; nobody approves
/// a case twice — no person completes two of its approval steps —; and no step goes to the person the case is about (the
/// employee a clearance clears) but those that are theirs by design. The new routes of the CEO and his deputies (a gateway
/// on who started the case, a deputy's long leave to the CEO alone …), of those who would otherwise approve a case twice and
/// of a clearance of a unit's head are checked step by step as well.
/// </summary>
public sealed class DemoPathsTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    /// <summary>Cases driven at once (each runs its steps in order; the engine keeps cases apart).</summary>
    private static readonly int Parallel = Math.Clamp(Environment.ProcessorCount - 1, 1, 3);

    // ============================================================================================ every path
    [DbFact]
    public async Task EveryProcessEndsForEveryoneWhoMayStartItOnEveryBranch()
    {
        var ct = CancellationToken.None;
        var ctx = await Context(ct);
        var published = (await Db.Query<string>("""
            select p.key from bpm.processes p join core.workspaces w on w.id = p.workspace_id and w.archived_at is null
            where p.deleted_at is null and p.status = 'published' order by p.key
            """, ct: ct)).ToList();
        Assert.True(published.Count >= 10, $"published processes: {string.Join(", ", published)}");
        var missing = published.Except(Processes.Keys).ToList();
        Assert.True(missing.Count == 0, $"published demo processes without paths here (add their variants): {string.Join(", ", missing)}");

        // who may start what, as the process list answers each person
        var starters = published.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var account in DemoScenario.Accounts)
            foreach (var key in await demo.Scenario.Startable(account))
                if (starters.TryGetValue(key, out var list)) list.Add(account);
        foreach (var (key, list) in starters)
            Assert.True(list.Count > 0, $"nobody may start «{key}»");
        Assert.Equal(DemoScenario.Accounts.Count, starters[DemoHr.LeaveKey].Count);

        var runs = new List<(string Process, Starter Starter, Variant Variant)>();
        foreach (var key in published)
        {
            var who = starters[key];
            for (var i = 0; i < who.Count; i++)
                foreach (var v in Processes[key].Variants(new Starter(who[i], i, who.Count)))
                    runs.Add((key, new Starter(who[i], i, who.Count), v));
        }

        var watch = Stopwatch.StartNew();
        var failures = new ConcurrentBag<string>();
        var done = new ConcurrentBag<(string Process, int Steps, string End)>();
        var numbers = await FreshNumbers(ct);
        using var gate = new SemaphoreSlim(Parallel);
        await Task.WhenAll(runs.Select(async r =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var run = new Run(ctx, r.Process, r.Starter, r.Variant, numbers);
                var result = await Drive(run, QueuePick.Rotate, ct);
                var problems = Expected(run, result);
                if (problems.Count > 0) failures.Add($"«{r.Process}» by {r.Starter.Username} ({r.Variant.Name}): {string.Join("; ", problems)} — {Route(result.Trail)}");
                done.Add((r.Process, result.Trail.Count, result.End));
            }
            catch (Exception e)
            {
                failures.Add($"«{r.Process}» by {r.Starter.Username} ({r.Variant.Name}): {e.GetType().Name}: {e.Message}");
            }
            finally { gate.Release(); }
        }));

        foreach (var g in done.GroupBy(d => d.Process).OrderBy(g => g.Key))
            output.WriteLine($"{g.Key}: {g.Count()} cases by {starters[g.Key].Count} people, {g.Sum(d => d.Steps)} steps; ends: "
                + string.Join(", ", g.GroupBy(d => d.End).OrderBy(e => e.Key).Select(e => $"{e.Key} ×{e.Count()}")));
        output.WriteLine($"{runs.Count} cases, {done.Sum(d => d.Steps)} steps in {watch.Elapsed.TotalSeconds:0.0} s ({Parallel} at once)");
        Assert.True(failures.IsEmpty, $"{failures.Count} of {runs.Count} cases did not end as they should:\n" + string.Join("\n", failures.Order()));
        Assert.Equal(runs.Count, done.Count);
    }

    // ============================================================================================ the new routes
    /// <summary>The routes of the people at the top, step by step: the CEO's leave is arranged by the HR deputy, a deputy's
    /// long leave is the CEO's alone, nobody approves his own request twice or at all — and the routes below them stay as
    /// they were (an expert's long leave still goes up two levels, a head's charter over ten billion to the CEO).</summary>
    [DbFact]
    public async Task TheCeoAndHisDeputiesHaveRoutesOfTheirOwn()
    {
        var ct = CancellationToken.None;
        var ctx = await Context(ct);
        var numbers = await FreshNumbers(ct);
        var failures = new List<string>();
        Task Expect(string process, string starter, Variant v, string end, params (string Task, string Actor)[] route) =>
            ExpectRoute(ctx, numbers, failures, process, starter, v, end, route);

        // leave: the CEO has no manager — the HR deputy arranges it; a deputy's (or a unit directly under the CEO) long
        // leave is the CEO's to approve and nobody's above him; below them two levels, as before
        var longLeave = new Variant("4 days", r => LeaveStart(r, "annual", 10, 13), _ => Leave.Done);
        var shortLeave = new Variant("3 days", r => LeaveStart(r, "annual", 10, 12), _ => Leave.Done);
        await Expect(DemoHr.LeaveKey, "ceo", longLeave, Leave.Done, (Leave.CeoLeave, "hr.deputy"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, "hr.deputy", longLeave, Leave.Done, (Leave.ManagerApproval, "ceo"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, "legal.head", longLeave, Leave.Done, (Leave.ManagerApproval, "ceo"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, DemoSeeder.AdminUsername, longLeave, Leave.Done, (Leave.ManagerApproval, "ceo"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, "hr.head", longLeave, Leave.Done,
            (Leave.ManagerApproval, "hr.deputy"), (Leave.DeputyApproval, "ceo"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, "dev.ghasemi", longLeave, Leave.Done,
            (Leave.ManagerApproval, "dev.head"), (Leave.DeputyApproval, "it.deputy"), (Leave.Registration, "hr.expert"));
        await Expect(DemoHr.LeaveKey, "dev.ghasemi", shortLeave, Leave.Done, (Leave.ManagerApproval, "dev.head"), (Leave.Registration, "hr.expert"));

        // recruitment of three: the CEO does not approve his own request, nor twice when the HR deputy's comes to him
        var three = new Variant("3 people", r => RecruitStart(r, 3, Recruitment.CeoSalary), _ => Recruitment.Hired);
        await Expect(DemoHr.RecruitmentKey, "ceo", three, Recruitment.Hired, (Recruitment.HrReview, "hr.expert"),
            (Recruitment.DeputyApproval, "hr.deputy"), (Recruitment.Screening, "hr.expert"), (Recruitment.Interview, "ceo"), (Recruitment.Contract, "hr.expert"));
        await Expect(DemoHr.RecruitmentKey, "hr.deputy", three, Recruitment.Hired, (Recruitment.HrReview, "hr.expert"),
            (Recruitment.DeputyApproval, "ceo"), (Recruitment.Screening, "hr.expert"), (Recruitment.Interview, "hr.deputy"), (Recruitment.Contract, "hr.expert"));
        await Expect(DemoHr.RecruitmentKey, "dev.head", three, Recruitment.Hired, (Recruitment.HrReview, "hr.expert"),
            (Recruitment.DeputyApproval, "hr.deputy"), (Recruitment.CeoApproval, "ceo"), (Recruitment.Screening, "hr.expert"),
            (Recruitment.Interview, "dev.head"), (Recruitment.Contract, "hr.expert"));

        // a charter over ten billion rials: the CEO's own needs no approval of his, the IT deputy's is approved by the CEO once
        var big = new Variant("10 billion and 1 rials", r => CharterStart(r, Charter.CeoBudget + 1), _ => Charter.Started);
        await Expect(DemoPmo.CharterKey, "ceo", big, Charter.Started,
            (Charter.PmoReview, "pmo.head"), (Charter.DeputyApproval, "it.deputy"), (Charter.AssignManager, "pmo.head"));
        await Expect(DemoPmo.CharterKey, "it.deputy", big, Charter.Started,
            (Charter.PmoReview, "pmo.head"), (Charter.DeputyApproval, "ceo"), (Charter.AssignManager, "pmo.head"));
        await Expect(DemoPmo.CharterKey, "dev.head", big, Charter.Started,
            (Charter.PmoReview, "pmo.head"), (Charter.DeputyApproval, "it.deputy"), (Charter.CeoApproval, "ceo"), (Charter.AssignManager, "pmo.head"));

        // a document of the CEO's office he sends himself needs no approval of his; another unit's, its manager's
        var ownOffice = new Variant("the CEO's office", r => DocStart(r, DemoDirectory.RootKey, "internal"), _ => DocApproval.Published);
        var hrDoc = new Variant("of HR", r => DocStart(r, "hr", "internal"), _ => DocApproval.Published);
        await Expect(DemoEdms.ApprovalKey, "ceo", ownOffice, DocApproval.Published, (DocApproval.Review, "hr.head"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "ceo", hrDoc, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "hr.deputy"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, DemoSeeder.AdminUsername, ownOffice, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "ceo"), (DocApproval.Publish, "sec.head"));

        // a loan: the CEO's request goes straight to the archive; everyone else's to their manager first
        var loan = new Variant("internal", LoanStart, _ => Loan.Returned);
        await Expect(DemoEdms.LoanKey, "ceo", loan, Loan.Returned, (Loan.ArchiveReview, "sec.archive"), (Loan.Handover, "sec.archive"), (Loan.Return, "sec.archive"));
        await Expect(DemoEdms.LoanKey, "hr.deputy", loan, Loan.Returned,
            (Loan.ManagerApproval, "ceo"), (Loan.ArchiveReview, "sec.archive"), (Loan.Handover, "sec.archive"), (Loan.Return, "sec.archive"));

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>Nobody approves one case twice, step by step: the PMO's head's invoice and charter are checked by the IT deputy
    /// (the four-eyes rule) and approved above him by the CEO; a reviewer who manages the document's unit leaves its approval
    /// to the manager above; legal does not approve again what legal's head has approved, nor what the CEO has when legal's
    /// step would go to him — and the routes of everyone else stay as they were.</summary>
    [DbFact]
    public async Task NobodyApprovesACaseTwice()
    {
        var ct = CancellationToken.None;
        var ctx = await Context(ct);
        var numbers = await FreshNumbers(ct);
        var failures = new List<string>();
        Task Expect(string process, string starter, Variant v, string end, params (string Task, string Actor)[] route) =>
            ExpectRoute(ctx, numbers, failures, process, starter, v, end, route);

        // an invoice above two billion rials: the IT deputy approves after the PMO's control, the CEO when the IT deputy did it
        var bigInvoice = new Variant("2 billion and 1 rials", r => InvoiceStart(r, 1_818_181_819), _ => Invoice.Paid);
        await Expect(DemoPmo.InvoiceKey, "pm.hosseini", bigInvoice, Invoice.Paid,
            (Invoice.PmoControl, "pmo.head"), (Invoice.DeputyApproval, "it.deputy"), (Invoice.Accounting, "fin.acc"), (Invoice.Payment, "fin.treasury"));
        await Expect(DemoPmo.InvoiceKey, "pmo.head", bigInvoice, Invoice.Paid,
            (Invoice.PmoControl, "it.deputy"), (Invoice.CeoApproval, "ceo"), (Invoice.Accounting, "fin.acc"), (Invoice.Payment, "fin.treasury"));
        // a charter: the PMO's head's own, of any budget, goes from the IT deputy's review to the CEO
        var charter = new Variant("5 billion rials", r => CharterStart(r, 5_000_000_000), _ => Charter.Started);
        await Expect(DemoPmo.CharterKey, "pmo.head", charter, Charter.Started,
            (Charter.PmoReview, "it.deputy"), (Charter.CeoApproval, "ceo"), (Charter.AssignManager, "pmo.head"));
        await Expect(DemoPmo.CharterKey, "dev.head", charter, Charter.Started,
            (Charter.PmoReview, "pmo.head"), (Charter.DeputyApproval, "it.deputy"), (Charter.AssignManager, "pmo.head"));

        // a document reviewed by the manager of its unit: the unit's approval is the next manager's
        var ownUnit = new Variant("internal, of the sender's own unit", r => DocStart(r, UnitOf(r), "internal"), _ => DocApproval.Published);
        await Expect(DemoEdms.ApprovalKey, "hr.expert", ownUnit with { Takes = Takes((DocApproval.Review, ["hr.head"])) }, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "hr.deputy"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "dev.ghasemi", ownUnit with { Takes = Takes((DocApproval.Review, ["dev.head"])) }, DocApproval.Published,
            (DocApproval.Review, "dev.head"), (DocApproval.OwnerApproval, "it.deputy"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "dev.ghasemi", ownUnit with { Takes = Takes((DocApproval.Review, [DemoEdms.LegalHead])) }, DocApproval.Published,
            (DocApproval.Review, "legal.head"), (DocApproval.OwnerApproval, "dev.head"), (DocApproval.Publish, "sec.head"));
        // a confidential one: legal's head who reviewed it has approved it for legal; one he sends himself goes to the CEO for
        // legal by the four-eyes rule — unless the CEO has approved it already as its unit's manager
        var ceoOffice = new Variant("confidential, of the CEO's office", r => DocStart(r, DemoDirectory.RootKey, "confidential"), _ => DocApproval.Published);
        var hr = new Variant("confidential, of HR", r => DocStart(r, "hr", "confidential"), _ => DocApproval.Published);
        await Expect(DemoEdms.ApprovalKey, "dev.ghasemi", ceoOffice, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "ceo"), (DocApproval.LegalApproval, "legal.head"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "dev.ghasemi", ceoOffice with { Takes = Takes((DocApproval.Review, [DemoEdms.LegalHead])) }, DocApproval.Published,
            (DocApproval.Review, "legal.head"), (DocApproval.OwnerApproval, "ceo"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "legal.head", ceoOffice, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "ceo"), (DocApproval.Publish, "sec.head"));
        await Expect(DemoEdms.ApprovalKey, "legal.head", hr, DocApproval.Published,
            (DocApproval.Review, "hr.head"), (DocApproval.OwnerApproval, "hr.deputy"), (DocApproval.LegalApproval, "ceo"), (DocApproval.Publish, "sec.head"));
        // a loan of a confidential document: legal's head's own has the CEO's approval as his manager
        var confidentialLoan = new Variant("confidential", LoanStart, _ => Loan.Returned, Set: Archive("yes", "confidential"));
        await Expect(DemoEdms.LoanKey, "legal.head", confidentialLoan, Loan.Returned,
            (Loan.ManagerApproval, "ceo"), (Loan.ArchiveReview, "sec.archive"), (Loan.Handover, "sec.archive"), (Loan.Return, "sec.archive"));
        await Expect(DemoEdms.LoanKey, "hr.expert", confidentialLoan, Loan.Returned, (Loan.ManagerApproval, "hr.head"), (Loan.ArchiveReview, "sec.archive"),
            (Loan.LegalApproval, "legal.head"), (Loan.Handover, "sec.archive"), (Loan.Return, "sec.archive"));

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>The handover of a clearance goes to the head of the employee's unit, and its final approval to the head of
    /// personnel — but never to the employee the clearance is about: the clearance of a unit's head goes to the head of the
    /// unit above (the training head's handover to the HR deputy, personnel's head's handover and final approval too), and the
    /// clearance of anyone else stays with their unit's head.</summary>
    [DbFact]
    public async Task AClearanceNeverGoesToTheEmployeeItClears()
    {
        var ct = CancellationToken.None;
        var ctx = await Context(ct);
        var numbers = await FreshNumbers(ct);
        var failures = new List<string>();
        Task Expect(string employee, string unit, string end, params (string Task, string Actor)[] route) =>
            ExpectRoute(ctx, numbers, failures, DemoHr.ClearanceKey, "hr.expert",
                new Variant($"{employee} of «{unit}»", r => ClearanceStart(r, unit, employee), _ => Clearance.Done), end, route);
        (string, string)[] Branches(string handover) =>
            [(Clearance.Handover, handover), (Clearance.Equipment, "infra.head"), (Clearance.Finance, "fin.acc"), (Clearance.Documents, "sec.archive")];

        // the head of training (the reproduction): not her own handover, the HR deputy's
        await Expect("hr.training", "hr-training", Clearance.Done, [.. Branches("hr.deputy"), (Clearance.FinalApproval, "hr.head")]);
        // the head of personnel: the handover and the final approval go to the head above him
        await Expect("hr.head", "hr-personnel", Clearance.Done, [.. Branches("hr.deputy"), (Clearance.FinalApproval, "hr.deputy")]);
        // the head of software development: the IT deputy
        await Expect("dev.head", "it-dev", Clearance.Done, [.. Branches("it.deputy"), (Clearance.FinalApproval, "hr.head")]);
        // an expert of the unit, or a former one: the unit's head, as before
        await Expect("dev.ghasemi", "it-dev", Clearance.Done, [.. Branches("dev.head"), (Clearance.FinalApproval, "hr.head")]);
        await Expect("ali.rezaei", "hr-training", Clearance.Done, [.. Branches("hr.training"), (Clearance.FinalApproval, "hr.head")]);

        // the step tells why it is not the unit's own head's
        var c = await ctx.StartCase("hr.expert", DemoHr.ClearanceKey, await ClearanceStart(new Run(ctx, DemoHr.ClearanceKey, new Starter("hr.expert", 0, 1),
            new Variant("note", _ => Task.FromResult(new JsonObject()), _ => Clearance.Done), numbers), "hr-training", "hr.training"), ct);
        var handover = await Db.One<(Guid? Assignee, string? Note)>(
            "select assignee_id, config->>'note' from bpm.tasks where instance_id = @id and name = @name", new { id = c.Id, name = Clearance.Handover }, ct);
        Assert.Equal(ctx.User("hr.deputy"), handover.Assignee);
        Assert.Equal(AssignmentResolver.AboveSubjectNote, handover.Note);

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>Drives one case of <paramref name="process"/> by <paramref name="starter"/> (each queue's step to its first
    /// member, or the variant's taker) and adds a failure unless it went <paramref name="route"/> step by step and ended at
    /// <paramref name="end"/>.</summary>
    private async Task ExpectRoute(DemoContext ctx, Numbers numbers, List<string> failures, string process, string starter, Variant v, string end,
        params (string Task, string Actor)[] route)
    {
        try
        {
            var result = await Drive(new Run(ctx, process, new Starter(starter, 0, 1), v, numbers), QueuePick.First, CancellationToken.None);
            var expected = string.Join(" → ", route.Select(s => $"{s.Task} ({s.Actor})"));
            var actual = string.Join(" → ", result.Trail.Select(s => $"{s.Task} ({s.Actor})"));
            if (expected != actual || result.End != end)
                failures.Add($"«{process}» by {starter} ({v.Name}):\n  expected {expected} ⇒ {end}\n  got      {actual} ⇒ {result.End}");
            else if (Expected(new Run(ctx, process, new Starter(starter, 0, 1), v, numbers), result) is { Count: > 0 } problems)
                failures.Add($"«{process}» by {starter} ({v.Name}): {string.Join("; ", problems)}");
        }
        catch (Exception e) { failures.Add($"«{process}» by {starter} ({v.Name}): {e.GetType().Name}: {e.Message}"); }
    }

    // ============================================================================================ the processes' paths
    /// <summary>Who starts a case: one of <paramref name="Count"/> people who may (variants spread work over them by
    /// <paramref name="Index"/>).</summary>
    private sealed record Starter(string Username, int Index, int Count);

    /// <summary>A step done: its name, who did it, the outcome chosen and whether it is an approval.</summary>
    private sealed record Step(string Task, string Actor, string? Outcome, bool Approval = false);

    /// <summary>
    /// A way through a process: its start data, the outcome of each decision by visit (default: approve), values of its
    /// own for a step, the end it reaches (from the steps it took: some starters skip a step), steps it must take or skip
    /// whoever starts it, and who takes a queue's step (by its name: the first of those people its queue holds, else whoever
    /// the queue's turn gives it to).
    /// </summary>
    private sealed record Variant(string Name, Func<Run, Task<JsonObject>> Start, Func<IReadOnlyList<Step>, string> End,
        IReadOnlyDictionary<string, string[]>? Decide = null, Func<Run, string, JsonObject?>? Set = null,
        string[]? Through = null, string[]? Skips = null, IReadOnlyDictionary<string, string[]>? Takes = null);

    /// <summary>A process's variants for a starter, and each step's data (task name, actor) on every path.</summary>
    private sealed record Paths(Func<Starter, IEnumerable<Variant>> Variants, Func<Run, string, string, JsonObject?> Data);

    private static IReadOnlyDictionary<string, string[]> Decide(params (string Task, string[] Outcomes)[] d) =>
        d.ToDictionary(x => x.Task, x => x.Outcomes, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, string[]> Takes(params (string Task, string[] People)[] t) =>
        t.ToDictionary(x => x.Task, x => x.People, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="username"/> holds the PMO's control (the role «مدیر دفتر پروژه‌ها»): their own
    /// invoice and charter go to the IT deputy by the four-eyes rule, and the approval above it to the CEO.</summary>
    private static bool ControlsPmo(string username) => DemoDirectory.Roles.Single(r => r.Code == "pmo-manager").Holders.Contains(username);

    /// <summary>The document reviewers but legal's head: a review legal's head did is legal's approval as well.</summary>
    private static readonly string[] OtherReviewers =
        [.. DemoDirectory.Groups.Single(g => g.Key == DemoEdms.ReviewersGroup).Members.Where(m => m != DemoEdms.LegalHead)];

    /// <summary>The manager of a person's unit.</summary>
    private static string ManagerOfUnit(string username) => DemoDirectory.Person(username).Unit is var unit && unit == DemoDirectory.RootKey
        ? DemoDirectory.RootManager : DemoDirectory.Units.Single(u => u.Key == unit).Manager;

    private static Func<IReadOnlyList<Step>, string> RejectedIf(string task, string rejected, string otherwise) =>
        t => t.Any(s => s.Task == task) ? rejected : otherwise;

    private static string[] UnitKeys { get; } = [DemoDirectory.RootKey, .. DemoDirectory.Units.Select(u => u.Key)];

    private static readonly IReadOnlyDictionary<string, Paths> Processes = new Dictionary<string, Paths>(StringComparer.Ordinal)
    {
        // ---------------------------------------------------------------------------------------------- HR
        [DemoHr.LeaveKey] = new(_ =>
        [
            new("3 days of annual leave, approved", r => LeaveStart(r, "annual", 10, 12), _ => Leave.Done, Skips: [Leave.DeputyApproval]),
            new("4 days of sick leave, approved", r => LeaveStart(r, "sick", -6, -3), _ => Leave.Done),
            new("4 days of unpaid leave, the second approver rejects", r => LeaveStart(r, "unpaid", 20, 23),
                RejectedIf(Leave.DeputyApproval, DemoHr.Rejected, Leave.Done), Decide((Leave.DeputyApproval, ["reject"]))),
            new("hourly leave, the manager rejects", r => LeaveStart(r, "hourly", 2, 2),
                RejectedIf(Leave.ManagerApproval, DemoHr.Rejected, Leave.Done), Decide((Leave.ManagerApproval, ["reject"])), Skips: [Leave.DeputyApproval]),
        ], (r, task, actor) => task switch
        {
            Leave.Registration => new JsonObject { ["attendanceRegistered"] = true, ["remainingBalance"] = 12, ["hrNote"] = "ثبت شد." },
            _ => null,
        }),

        [DemoHr.RecruitmentKey] = new(_ =>
        [
            new("2 people at the salary limit: no CEO, hired", r => RecruitStart(r, Recruitment.CeoHeadcount, Recruitment.CeoSalary),
                _ => Recruitment.Hired, Skips: [Recruitment.CeoApproval]),
            new("3 people: the CEO as well, hired", r => RecruitStart(r, Recruitment.CeoHeadcount + 1, Recruitment.CeoSalary), _ => Recruitment.Hired),
            new("1 person above the salary limit: the CEO rejects", r => RecruitStart(r, 1, Recruitment.CeoSalary + 1),
                RejectedIf(Recruitment.CeoApproval, DemoHr.Rejected, Recruitment.Hired), Decide((Recruitment.CeoApproval, ["reject"]))),
            new("the HR deputy rejects", r => RecruitStart(r, 1, 500_000_000), _ => DemoHr.Rejected, Decide((Recruitment.DeputyApproval, ["reject"]))),
            new("nobody suitable at the interview", r => RecruitStart(r, 1, 500_000_000), _ => Recruitment.NotHired,
                Set: (r, task) => task == Recruitment.Interview ? new JsonObject { ["recommendation"] = "reserve" } : null),
        ], (r, task, actor) => task switch
        {
            Recruitment.HrReview => new JsonObject { ["budgetLine"] = "yes", ["hrOpinion"] = "نیاز با چارت سازمانی واحد هم‌خوان است." },
            Recruitment.Screening => new JsonObject
            {
                ["candidates"] = new JsonArray(
                    new JsonObject { ["fullName"] = "نامزد نخست", ["degree"] = "master", ["years"] = 5, ["score"] = 86 },
                    new JsonObject { ["fullName"] = "نامزد دوم", ["degree"] = "bachelor", ["years"] = 3, ["score"] = 74 }),
            },
            Recruitment.Interview => new JsonObject { ["selectedCandidate"] = "نامزد نخست", ["interviewScore"] = 84, ["recommendation"] = "hire" },
            Recruitment.Contract => new JsonObject { ["startDate"] = r.Ctx.Day(30), ["contractNumber"] = $"ق-آزمون-{r.Number}" },
            _ => null,
        }),

        // the units are shared among the starters, so that the manager of every unit takes a handover — and every head of a
        // unit is cleared once, whose handover is the head above's
        [DemoHr.ClearanceKey] = new(s =>
        [
            .. UnitKeys.Where((_, i) => i % s.Count == s.Index)
                .Select(u => new Variant($"an employee of «{u}», cleared", r => ClearanceStart(r, u), _ => Clearance.Done)),
            .. DemoDirectory.Units.Where((_, i) => i % s.Count == s.Index)
                .Select(u => new Variant($"the head of «{u.Key}», cleared", r => ClearanceStart(r, u.Key, u.Manager), _ => Clearance.Done)),
            new("rejected at the final approval", r => ClearanceStart(r, UnitKeys[(s.Index * 5 + 3) % UnitKeys.Length]), _ => DemoHr.Rejected,
                Decide((Clearance.FinalApproval, ["reject"]))),
        ], (r, task, actor) => task switch
        {
            Clearance.Handover => new JsonObject { ["workHandedOver"] = true, ["handoverTo"] = r.Ctx.UserValue(actor) },
            Clearance.Equipment => new JsonObject { ["laptopReturned"] = true, ["accountsDisabled"] = true },
            Clearance.Finance => new JsonObject { ["loanBalance"] = 0, ["advanceBalance"] = 0, ["financeSettled"] = true },
            Clearance.Documents => new JsonObject { ["documentsReturned"] = true },
            Clearance.FinalApproval => new JsonObject { ["certificateNumber"] = $"ت-آزمون-{r.Number}" },
            _ => null,
        }),

        // ---------------------------------------------------------------------------------------------- PMO
        [DemoPmo.RiskKey] = new(_ =>
        [
            new("score 12: the risk committee decides", r => RiskStart(r, "PRJ-101"), _ => Risk.Closed,
                Set: (r, task) => task == Risk.Assessment ? new JsonObject { ["probability"] = 3, ["impact"] = 4, ["riskOwner"] = r.Ctx.UserValue("dev.head") } : null,
                Through: [Risk.Committee]),
            new("score 10: no committee, sent back once and closed", r => RiskStart(r, "PRJ-102"), _ => Risk.Closed, Decide((Risk.Close, ["reject", "approve"])),
                Set: (r, task) => task == Risk.Assessment
                    ? new JsonObject { ["probability"] = 2, ["impact"] = 5, ["riskOwner"] = r.Ctx.UserValue(r.Starter.Username) } : null,
                Skips: [Risk.Committee]),
        ], (r, task, actor) => task switch
        {
            Risk.Assessment => new JsonObject
            {
                ["probability"] = 3, ["impact"] = 3, ["riskOwner"] = r.Ctx.UserValue(actor), ["strategy"] = "mitigate",
                ["responseActions"] = "پایش هفتگی و برنامهٔ جایگزین", ["deadline"] = r.Ctx.Day(14),
            },
            Risk.Committee => new JsonObject { ["committeeDecision"] = "approved", ["committeeNote"] = "اقدامات پاسخ تصویب شد." },
            Risk.Actions => new JsonObject { ["actionsTaken"] = "اقدامات پاسخ انجام شد." },
            Risk.Close => new JsonObject { ["monitoringNotes"] = "ریسک دو هفته پایش شد.", ["closedOn"] = r.Ctx.Day(0) },
            _ => null,
        }),

        // a total of exactly 2 billion rials (1,818,181,818 + 10% VAT) needs no deputy; one rial more does — the CEO in the IT
        // deputy's place when the IT deputy did the PMO's control (an invoice of the PMO's head)
        [DemoPmo.InvoiceKey] = new(s =>
        {
            var (above, other) = ControlsPmo(s.Username) ? (Invoice.CeoApproval, Invoice.DeputyApproval) : (Invoice.DeputyApproval, Invoice.CeoApproval);
            return
            [
                new("a total of exactly 2 billion rials: no deputy, paid", r => InvoiceStart(r, 1_818_181_818), _ => Invoice.Paid,
                    Skips: [Invoice.DeputyApproval, Invoice.CeoApproval]),
                new($"a total of 2 billion and 1 rials: «{above}», paid", r => InvoiceStart(r, 1_818_181_819), _ => Invoice.Paid,
                    Through: [above], Skips: [other]),
                new($"corrected once, then «{above}» rejects", r => InvoiceStart(r, 1_818_181_819), _ => DemoPmo.Rejected,
                    Decide((Invoice.PmoControl, ["revise", "approve"]), (above, ["reject"])), Through: [Invoice.Fix]),
            ];
        }, (r, task, actor) => task switch
        {
            Invoice.Fix => new JsonObject { ["acceptedProgress"] = 35 },
            Invoice.Accounting => new JsonObject { ["accountCode"] = "520301", ["voucherNumber"] = $"آزمون-{r.Number}" },
            Invoice.Payment => new JsonObject { ["paymentDate"] = r.Ctx.Day(0), ["trackingNumber"] = $"TRK{r.Number:00000}" },
            _ => null,
        }),

        [DemoPmo.ChangeKey] = new(_ =>
        [
            new("approved and put into the plan", r => ChangeStart(r, "PRJ-101"), _ => Change.Applied),
            new("deferred", r => ChangeStart(r, "PRJ-102"), _ => Change.Deferred, Decide((Change.Ccb, ["defer"])), Skips: [Change.Apply]),
            new("rejected", r => ChangeStart(r, "PRJ-104"), _ => DemoPmo.Rejected, Decide((Change.Ccb, ["reject"])), Skips: [Change.Apply]),
        ], (r, task, actor) => task switch
        {
            Change.Analysis => new JsonObject
            {
                ["timeImpactDays"] = 10, ["costImpact"] = 150_000_000, ["scopeImpact"] = "یک گزارش تازه افزوده می‌شود.", ["recommendation"] = "approve",
            },
            Change.Ccb => new JsonObject { ["ccbResolution"] = "مصوبهٔ کمیته" },
            Change.Apply => new JsonObject { ["baselineUpdated"] = true, ["newEndDate"] = r.Ctx.Day(200) },
            _ => null,
        }),

        // a charter of the PMO's head: the IT deputy reviews it in the PMO's place and the CEO approves it in his, whatever its
        // budget
        [DemoPmo.CharterKey] = new(s =>
        {
            var own = ControlsPmo(s.Username);
            var above = own ? Charter.CeoApproval : Charter.DeputyApproval;
            return
            [
                own
                    ? new("exactly 10 billion rials: the CEO in the IT deputy's place, started", r => CharterStart(r, Charter.CeoBudget), _ => Charter.Started,
                        Through: [Charter.CeoApproval], Skips: [Charter.DeputyApproval])
                    : new("exactly 10 billion rials: no CEO, started", r => CharterStart(r, Charter.CeoBudget), _ => Charter.Started, Skips: [Charter.CeoApproval]),
                new("10 billion and 1 rials, revised once: started", r => CharterStart(r, Charter.CeoBudget + 1), _ => Charter.Started,
                    Decide((Charter.PmoReview, ["revise", "approve"])), Through: [Charter.Fix]),
                new("10 billion and 1 rials: the CEO rejects", r => CharterStart(r, Charter.CeoBudget + 1),
                    RejectedIf(Charter.CeoApproval, DemoPmo.Rejected, Charter.Started), Decide((Charter.CeoApproval, ["reject"]))),
                new($"«{above}» rejects", r => CharterStart(r, 5_000_000_000), _ => DemoPmo.Rejected, Decide((above, ["reject"]))),
            ];
        }, (r, task, actor) => task switch
        {
            Charter.PmoReview => new JsonObject { ["priority"] = "medium", ["pmoAssessment"] = "با راهبرد بانک هم‌راستاست." },
            Charter.Fix => new JsonObject { ["scope"] = "دامنهٔ روشن‌شده پس از بازبینی" },
            Charter.AssignManager => new JsonObject { ["projectManager"] = r.Ctx.UserValue("pm.hosseini") },
            _ => null,
        }),

        // ---------------------------------------------------------------------------------------------- EDMS
        // reviewed by a reviewer other than legal's head (whose review is legal's approval as well), but where a variant says
        // otherwise; a document legal's head sends of the CEO's office has the CEO's approval, to whom legal's would go
        [DemoEdms.ApprovalKey] = new(s =>
        {
            var byLegal = s.Username == DemoEdms.LegalHead;
            var manager = ManagerOfUnit(s.Username);
            return
            [
                new("internal, of the sender's own unit: published", r => DocStart(r, UnitOf(r), "internal"), _ => DocApproval.Published,
                    Skips: [DocApproval.LegalApproval]),
                new("confidential, of the CEO's office, revised once: legal approves too", r => DocStart(r, DemoDirectory.RootKey, "confidential"),
                    _ => DocApproval.Published, Decide((DocApproval.Review, [DocApproval.Revise, "approve"])), Takes: Takes((DocApproval.Review, OtherReviewers)),
                    Through: byLegal ? [DocApproval.Fix] : [DocApproval.Fix, DocApproval.LegalApproval], Skips: byLegal ? [DocApproval.LegalApproval] : null),
                new("confidential, of HR: legal rejects", r => DocStart(r, "hr", "confidential"), _ => DemoEdms.Rejected,
                    Decide((DocApproval.LegalApproval, ["reject"])), Takes: Takes((DocApproval.Review, OtherReviewers)), Through: [DocApproval.OwnerApproval]),
                new("normal, of the sender's own unit: its manager rejects", r => DocStart(r, UnitOf(r), "normal"),
                    RejectedIf(DocApproval.OwnerApproval, DemoEdms.Rejected, DocApproval.Published), Decide((DocApproval.OwnerApproval, ["reject"]))),
                .. byLegal ? Array.Empty<Variant>() :
                [
                    new("confidential, of the CEO's office, reviewed by legal's head: no legal step after it", r => DocStart(r, DemoDirectory.RootKey, "confidential"),
                        _ => DocApproval.Published, Takes: Takes((DocApproval.Review, [DemoEdms.LegalHead])), Skips: [DocApproval.LegalApproval]),
                ],
                // a reviewer who manages the sender's unit reviews it: the unit's approval is the next manager's
                .. manager == s.Username || !OtherReviewers.Append(DemoEdms.LegalHead).Contains(manager) ? Array.Empty<Variant>() :
                [
                    new($"internal, of the sender's own unit, reviewed by {manager}: the manager above approves", r => DocStart(r, UnitOf(r), "internal"),
                        _ => DocApproval.Published, Takes: Takes((DocApproval.Review, [manager])), Through: [DocApproval.OwnerApproval]),
                ],
            ];
        }, (r, task, actor) => task switch
        {
            DocApproval.Fix => new JsonObject { ["summary"] = "خلاصهٔ اصلاح‌شده پس از بازبینی" },
            DocApproval.Publish => new JsonObject { ["docNumber"] = $"س-آزمون-{r.Number}", ["publishedOn"] = r.Ctx.Day(0) },
            _ => null,
        }),

        [DemoEdms.LetterKey] = new(_ =>
        [
            new("to finance: a written reply", r => LetterStart(r, "fin"), _ => Letter.Replied, Set: Refer("fin.acc", "yes"), Through: [Letter.Outgoing]),
            new("to the secretariat, sent back once: no written reply", r => LetterStart(r, "sec"), _ => Letter.Archived,
                Decide((Letter.Confirm, [Letter.Revise, "approve"])), Set: Refer("sec.archive", "no"), Skips: [Letter.Outgoing]),
            new("to the CEO's office: a written reply", r => LetterStart(r, DemoDirectory.RootKey), _ => Letter.Replied, Set: Refer("legal.head", "yes")),
        ], (r, task, actor) => task switch
        {
            Letter.Referral => new JsonObject { ["referTo"] = r.Ctx.UserValue(actor), ["managerNote"] = "پیگیری و پاسخ شود.", ["replyDeadline"] = r.Ctx.Day(3) },
            Letter.Action => new JsonObject { ["draftReply"] = "پیش‌نویس پاسخ آماده است.", ["writtenReply"] = "yes" },
            Letter.Outgoing => new JsonObject { ["outgoingNo"] = $"ص-آزمون-{r.Number}", ["sentOn"] = r.Ctx.Day(0), ["sendMethod"] = "post" },
            _ => null,
        }),

        // legal's head's own request has the CEO's approval as his manager, to whom legal's would go: no legal step
        [DemoEdms.LoanKey] = new(s => s.Username == DemoEdms.LegalHead
            ?
            [
                new("an internal document, handed over and returned", LoanStart, _ => Loan.Returned, Skips: [Loan.LegalApproval]),
                new("a confidential document of legal's head: no legal step after the CEO's approval", LoanStart, _ => Loan.Returned,
                    Set: Archive("yes", "confidential"), Through: [Loan.ManagerApproval], Skips: [Loan.LegalApproval]),
                new("not in the archive", LoanStart, _ => Loan.Unavailable, Set: Archive("no", "normal"), Skips: [Loan.Handover]),
                new("the manager rejects", LoanStart, _ => DemoEdms.Rejected, Decide((Loan.ManagerApproval, ["reject"]))),
            ]
            :
            [
                new("an internal document, handed over and returned", LoanStart, _ => Loan.Returned, Skips: [Loan.LegalApproval]),
                new("a confidential document: legal approves", LoanStart, _ => Loan.Returned, Set: Archive("yes", "confidential"), Through: [Loan.LegalApproval]),
                new("not in the archive", LoanStart, _ => Loan.Unavailable, Set: Archive("no", "normal"), Skips: [Loan.Handover]),
                new("the manager rejects", LoanStart, RejectedIf(Loan.ManagerApproval, DemoEdms.Rejected, Loan.Returned), Decide((Loan.ManagerApproval, ["reject"]))),
                new("a confidential document: legal rejects", LoanStart, _ => DemoEdms.Rejected, Decide((Loan.LegalApproval, ["reject"])),
                    Set: Archive("yes", "confidential")),
            ], (r, task, actor) => task switch
        {
            Loan.ArchiveReview => new JsonObject
            {
                ["available"] = "yes", ["docClassification"] = "internal", ["shelf"] = "قفسهٔ ۴، ردیف ۲", ["archiveNote"] = "پرونده کامل است.",
            },
            Loan.Handover => new JsonObject { ["handedOverOn"] = r.Ctx.Day(0) },
            Loan.Return => new JsonObject { ["returnedOn"] = r.Ctx.Day(5), ["returnCondition"] = "intact" },
            _ => null,
        }),
    };

    private static Func<Run, string, JsonObject?> Refer(string referTo, string writtenReply) => (r, task) => task switch
    {
        Letter.Referral => new JsonObject { ["referTo"] = r.Ctx.UserValue(referTo) },
        Letter.Action => new JsonObject { ["writtenReply"] = writtenReply },
        _ => null,
    };

    private static Func<Run, string, JsonObject?> Archive(string available, string classification) => (_, task) =>
        task == Loan.ArchiveReview ? new JsonObject { ["available"] = available, ["docClassification"] = classification } : null;

    private static string UnitOf(Run r) => DemoDirectory.Person(r.Starter.Username).Unit;

    // ------------------------------------------------------------------------------------------ start forms
    private static async Task<JsonObject> LeaveStart(Run r, string type, int from, int to)
    {
        var data = new JsonObject { ["leaveType"] = type, ["contactMobile"] = "09121000199", ["reason"] = "آزمون مسیر مرخصی" };
        if (type == "hourly")
        {
            data["leaveDate"] = r.Ctx.Day(from);
            data["fromTime"] = "14:00";
            data["toTime"] = "16:00";
            return data;
        }
        data["fromDate"] = r.Ctx.Day(from);
        data["toDate"] = r.Ctx.Day(to);
        if (type == "sick") data["medicalCertificate"] = await r.Upload("گواهی پزشک");
        return data;
    }

    private static Task<JsonObject> RecruitStart(Run r, int headcount, long salary) => Task.FromResult(new JsonObject
    {
        ["jobTitle"] = $"کارشناس آزمون {r.Number}", ["headcount"] = headcount, ["contractType"] = "contract", ["reason"] = "expansion",
        ["minDegree"] = "bachelor", ["fieldsOfStudy"] = "مهندسی کامپیوتر", ["yearsExperience"] = 2,
        ["duties"] = "پشتیبانی و توسعهٔ سامانه‌های واحد", ["skills"] = "تحلیل و برنامه‌نویسی", ["proposedSalary"] = salary, ["neededBy"] = r.Ctx.Day(45),
    });

    /// <summary>A clearance of <paramref name="employee"/> (default: one of the two former employees) of <paramref name="unit"/>.</summary>
    private static Task<JsonObject> ClearanceStart(Run r, string unit, string? employee = null) => Task.FromResult(new JsonObject
    {
        ["employee"] = r.Ctx.UserValue(employee ?? (r.Number % 2 == 0 ? "ali.rezaei" : "mina.sadri")), ["personnelNumber"] = $"{2000 + r.Number}",
        ["unit"] = r.Ctx.UnitValue(unit), ["lastWorkingDay"] = r.Ctx.Day(-3), ["reason"] = "resignation", ["notes"] = "آزمون مسیر تسویه",
    });

    private static Task<JsonObject> RiskStart(Run r, string project) => Task.FromResult(new JsonObject
    {
        ["project"] = project, ["title"] = $"ریسک آزمون {r.Number}", ["category"] = "technical",
        ["description"] = "شرح ریسک آزمون مسیر", ["causes"] = "علت‌های نمونه", ["consequences"] = "پیامدهای نمونه",
    });

    private static async Task<JsonObject> InvoiceStart(Run r, long amount) => new()
    {
        ["project"] = "PRJ-101", ["contractor"] = DemoPmo.Contractors.ByName("آرمان").NationalId, ["invoiceNumber"] = $"TST-{r.Number}",
        ["invoiceDate"] = r.Ctx.Day(-5), ["period"] = "دورهٔ آزمون", ["services"] = "خدمات آزمون مسیر", ["amount"] = amount,
        ["acceptedProgress"] = 40, ["invoiceFile"] = await r.Upload("صورتحساب"),
    };

    private static Task<JsonObject> ChangeStart(Run r, string project) => Task.FromResult(new JsonObject
    {
        ["project"] = project, ["title"] = $"تغییر آزمون {r.Number}", ["changeType"] = "scope", ["description"] = "شرح تغییر آزمون",
        ["justification"] = "توجیه تغییر آزمون", ["urgency"] = "normal",
    });

    /// <summary>A charter with a code of its own: the project it starts joins «پروژه‌ها», whose codes are unique.</summary>
    private static Task<JsonObject> CharterStart(Run r, long budget) => Task.FromResult(new JsonObject
    {
        ["name"] = $"پروژهٔ آزمون {r.Number}", ["code"] = $"PRJ-{r.Next(Charters, 200):000}", ["sponsor"] = r.Ctx.UserValue("it.deputy"),
        ["goals"] = "اهداف پروژهٔ آزمون", ["scope"] = "دامنهٔ پروژهٔ آزمون", ["deliverables"] = "تحویل‌دادنی‌های آزمون", ["budget"] = budget,
        ["startDate"] = r.Ctx.Day(30), ["endDate"] = r.Ctx.Day(300),
    });

    private static async Task<JsonObject> DocStart(Run r, string ownerUnit, string confidentiality) => new()
    {
        ["docTitle"] = $"دستورالعمل آزمون {r.Number}", ["docType"] = "instruction", ["revision"] = 1, ["ownerUnit"] = r.Ctx.UnitValue(ownerUnit),
        ["confidentiality"] = confidentiality, ["summary"] = "خلاصهٔ سند آزمون", ["docFile"] = await r.Upload("سند"),
    };

    private static async Task<JsonObject> LetterStart(Run r, string unit) => new()
    {
        ["senderOrg"] = "سازمان نمونهٔ آزمون", ["senderLetterNo"] = $"ن-{r.Number}", ["senderLetterDate"] = r.Ctx.Day(-2), ["urgency"] = "normal",
        ["subject"] = $"نامهٔ آزمون {r.Number}", ["summary"] = "خلاصهٔ نامهٔ آزمون", ["classification"] = "normal",
        ["receivingUnit"] = r.Ctx.UnitValue(unit), ["letterScan"] = await r.Upload("نامه"),
    };

    private static Task<JsonObject> LoanStart(Run r) => Task.FromResult(new JsonObject
    {
        ["documentTitle"] = $"پروندهٔ آزمون {r.Number}", ["copyType"] = "physical", ["neededOn"] = r.Ctx.Day(2), ["days"] = 5,
        ["reason"] = "بررسی سوابق برای آزمون مسیر",
    });

    // ============================================================================================ the driver
    /// <summary>One case to drive: the process, who starts it, its variant and its unique number (for numbers the forms
    /// must not repeat).</summary>
    private sealed class Run(DemoContext ctx, string process, Starter starter, Variant variant, Numbers numbers)
    {
        private static readonly Lazy<byte[]> PdfFile = new(() => DemoFiles.Pdf("سند آزمون مسیرها", "این فایل را آزمون مسیرهای نمونه ساخته است."));

        public DemoContext Ctx => ctx;
        public string Process => process;
        public Starter Starter => starter;
        public Variant Variant => variant;
        public int Number { get; } = numbers.Next("case", 1);

        public int Next(string series, int first) => numbers.Next(series, first);

        /// <summary>A PDF the starter uploads for a file field of the start form.</summary>
        public Task<JsonObject> Upload(string name) => ctx.UploadFile(starter.Username, $"{name}-{Number}.pdf", PdfFile.Value, DemoFiles.PdfType);
    }

    private sealed class Numbers
    {
        private readonly ConcurrentDictionary<string, int> _next = new(StringComparer.Ordinal);
        public int Next(string series, int first) => _next.AddOrUpdate(series, first, (_, n) => n + 1);
        /// <summary>The series' next number is at least <paramref name="first"/>.</summary>
        public void After(string series, int first) => _next[series] = first - 1;
    }

    /// <summary>Unique numbers for this test's cases; charter codes after every project code a record holds already (the
    /// sample projects of «پروژه‌ها», and the charters another test of this class started, ended or not).</summary>
    private async Task<Numbers> FreshNumbers(CancellationToken ct)
    {
        var used = await Db.Scalar<int?>("""
            select max(substring(data->>'code' from 5)::int) from forms.records where data->>'code' ~ '^PRJ-[0-9]{3}$'
            """, ct: ct);
        var numbers = new Numbers();
        numbers.After(Charters, Math.Max(200, (used ?? 0) + 1));
        return numbers;
    }

    private const string Charters = "charter";

    private sealed record Result(DemoCase Case, IReadOnlyList<Step> Trail, string End, JsonObject Start);

    /// <summary>Whom a queue's step goes to: its first member (in the directory's order) or, case by case, each in turn.</summary>
    private enum QueuePick { First, Rotate }

    private sealed class PathFailure(string message) : Exception(message);

    private const int MaxSteps = 30;

    /// <summary>
    /// Starts the case and completes its open steps one at a time, each as the person it lands with, until it ends; fails
    /// (<see cref="PathFailure"/>) on an incident, a step without an assignee or candidates, a step left with someone the
    /// four-eyes rule excludes, a queue nobody may take from, or a case that waits with no open step.
    /// </summary>
    private async Task<Result> Drive(Run run, QueuePick pick, CancellationToken ct)
    {
        var ctx = run.Ctx;
        var start = await run.Variant.Start(run);
        var c = await ctx.StartCase(run.Starter.Username, run.Process, (JsonObject)start.DeepClone(), ct);
        var trail = new List<Step>();
        var visits = new Dictionary<string, int>(StringComparer.Ordinal);
        while (true)
        {
            var incidents = (await Db.Query<(string? Kind, string? NodeId, string Error)>(
                "select kind, node_id, error from bpm.incidents where instance_id = @id and resolved_at is null order by created_at, id", new { id = c.Id }, ct)).ToList();
            if (incidents.Count > 0)
                throw new PathFailure($"case {c.Number}: incident {string.Join("; ", incidents.Select(i => $"[{i.Kind}] at {i.NodeId}: {i.Error}"))} after {Route(trail)}");
            var (status, end) = await Db.One<(string Status, string? End)>("select status, end_reason from bpm.instances where id = @id", new { id = c.Id }, ct);
            if (status == "completed") return new Result(c, trail, end ?? "", start);
            if (status != "active") throw new PathFailure($"case {c.Number} is {status} after {Route(trail)}");
            var open = (await Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @id and status in ('open', 'waiting') order by created_at, id",
                new { id = c.Id }, ct)).ToList();
            if (open.Count == 0)
            {
                var tokens = await Db.Query<(string NodeId, string Status, string? WaitKind)>(
                    "select node_id, status, wait_kind from bpm.tokens where instance_id = @id and status in ('active', 'waiting') order by created_at, id", new { id = c.Id }, ct);
                throw new PathFailure($"case {c.Number} waits with no open step after {Route(trail)}; tokens: "
                    + string.Join(", ", tokens.Select(t => $"{t.NodeId} ({t.Status}, {t.WaitKind ?? "-"})")));
            }
            if (trail.Count >= MaxSteps) throw new PathFailure($"case {c.Number} has not ended after {MaxSteps} steps: {Route(trail)}");
            var task = open.FirstOrDefault(t => t.Status == "open")
                       ?? throw new PathFailure($"case {c.Number}: only steps that wait ({string.Join(", ", open.Select(t => t.Name))}) after {Route(trail)}");
            var actor = await Actor(ctx, task, pick, run.Number, run.Variant.Takes?.GetValueOrDefault(task.Name), ct);
            var visit = visits[task.Name] = visits.GetValueOrDefault(task.Name) + 1;
            var outcome = run.Variant.Decide?.GetValueOrDefault(task.Name) is { Length: > 0 } d ? d[Math.Min(visit, d.Length) - 1]
                : task.Approval || task.Kind == "approval" ? "approve" : null;
            var data = Merge(Processes[run.Process].Data(run, task.Name, actor), run.Variant.Set?.Invoke(run, task.Name));
            await ctx.CompleteTask(actor, c.Id, task.Name, outcome, data, outcome is null or "approve" ? null : $"آزمون مسیر: {outcome}", ct);
            trail.Add(new Step(task.Name, actor, outcome, task.Approval || task.Kind == "approval"));
        }
    }

    /// <summary>Who completes an open step: its assignee — never one the four-eyes rule excludes, nor someone who cannot
    /// sign in —, or a member of its queue who may take it (the first of <paramref name="takers"/> it holds, else the first
    /// member, or each in turn).</summary>
    private async Task<string> Actor(DemoContext ctx, TaskRow task, QueuePick pick, int number, string[]? takers, CancellationToken ct)
    {
        if (task.AssigneeId is { } assignee)
        {
            var name = ctx.UsernameOf(assignee) ?? throw new PathFailure($"«{task.Name}» is assigned to {assignee}, who is no demo person");
            if (task.ExcludedUsers.Contains(assignee)) throw new PathFailure($"«{task.Name}» is left with {name}, whom the four-eyes rule excludes from it");
            if (!DemoScenario.Accounts.Contains(name)) throw new PathFailure($"«{task.Name}» is assigned to {name}, who cannot sign in");
            return name;
        }
        if (!task.HasCandidates) throw new PathFailure($"«{task.Name}» has neither an assignee nor candidates");
        var key = string.Join("|", task.ProcessId, task.NodeId, string.Join(",", task.CandidateUsers), string.Join(",", task.CandidateGroups),
            string.Join(",", task.CandidateUnits), string.Join(",", task.CandidateRoleKeys), string.Join(",", task.ExcludedUsers.Order()));
        var members = await _queues.GetOrAdd(key, _ => new Lazy<Task<List<string>>>(() => Members(ctx, task, ct))).Value;
        if (members.Count == 0) throw new PathFailure($"nobody may take «{task.Name}» from its queue");
        if (takers?.FirstOrDefault(members.Contains) is { } taker) return taker;
        return pick == QueuePick.First ? members[0] : members[number % members.Count];
    }

    /// <summary>The demo people who may take a queue's step (in the directory's order): the engine's own answer.</summary>
    private static async Task<List<string>> Members(DemoContext ctx, TaskRow task, CancellationToken ct)
    {
        var process = await ctx.With(DemoSeeder.AdminUsername, (sp, _) => sp.GetRequiredService<ProcessDefinitions>().Get(task.ProcessId, ct));
        var members = new List<string>();
        foreach (var account in DemoScenario.Accounts)
        {
            if (task.ExcludedUsers.Contains(ctx.User(account))) continue;
            var acting = await ctx.With(account, (sp, who) => sp.GetRequiredService<ProcessEngine>().ActingFor(who, task, process, ct));
            if (acting is { OnBehalfOf: null }) members.Add(account);
        }
        return members;
    }

    private readonly ConcurrentDictionary<string, Lazy<Task<List<string>>>> _queues = new(StringComparer.Ordinal);

    private static JsonObject? Merge(JsonObject? data, JsonObject? set)
    {
        if (set is null) return data;
        var merged = data ?? new JsonObject();
        foreach (var (k, v) in set) merged[k] = v?.DeepClone();
        return merged;
    }

    /// <summary>What the case should have done: end where its variant says, through the steps it must take and past the
    /// ones it must skip — nobody approves it twice: no person completes two of its approval steps (one step decided
    /// again after a correction is one approval) —, and none of its steps goes to the person it is about
    /// (<see cref="About"/>) but those that are theirs by design (<see cref="Theirs"/>).</summary>
    private static List<string> Expected(Run run, Result result)
    {
        var problems = new List<string>();
        if (About(run, result) is { } about)
            foreach (var own in result.Trail.Where(s => s.Actor == about && !Theirs(run.Process).Contains(s.Task)).Select(s => s.Task).Distinct())
                if (!OnlyHolderSteps.Contains((run.Process, own, about)))
                    problems.Add($"«{own}» went to {about}, whom the case is about");
        var end = run.Variant.End(result.Trail);
        if (result.End != end) problems.Add($"ended at «{result.End}», not «{end}»");
        foreach (var step in run.Variant.Through ?? [])
            if (!result.Trail.Any(s => s.Task == step)) problems.Add($"did not go through «{step}»");
        foreach (var step in run.Variant.Skips ?? [])
            if (result.Trail.Any(s => s.Task == step)) problems.Add($"went through «{step}»");
        foreach (var twice in result.Trail.Where(s => s.Approval).GroupBy(s => s.Actor))
            if (twice.Select(s => s.Task).Distinct().ToList() is { Count: > 1 } steps)
                problems.Add($"{twice.Key} approves it twice: {string.Join(" and ", steps.Select(s => $"«{s}»"))}");
        return problems;
    }

    /// <summary>The person a case is about: the employee a clearance clears; whoever asked, for a request of their own
    /// (leave, recruitment, an invoice, a charter, a document to publish, a loan); nobody for a project's risk or change and
    /// an outside sender's letter.</summary>
    private static string? About(Run run, Result result) => run.Process switch
    {
        DemoHr.ClearanceKey => result.Start["employee"]?["id"]?.GetValue<string>() is { } id ? run.Ctx.UsernameOf(Guid.Parse(id)) : null,
        DemoPmo.RiskKey or DemoPmo.ChangeKey or DemoEdms.LetterKey => null,
        _ => run.Starter.Username,
    };

    /// <summary>The steps of a process that are the person's it is about by design: filling or correcting their own request
    /// (the manager who asked for a recruit interviews the candidates; a request sent back for correction).</summary>
    private static string[] Theirs(string process) => process switch
    {
        DemoHr.RecruitmentKey => [Recruitment.Interview],
        DemoPmo.InvoiceKey => [Invoice.Fix],
        DemoPmo.CharterKey => [Charter.Fix],
        DemoEdms.ApprovalKey => [DocApproval.Fix],
        _ => [],
    };

    /// <summary>
    /// Steps that still go to the person the case is about, known and left open: the only holder of a business role does
    /// its step of their own case — HR's expert registers her own leave and reviews, screens and contracts for her own
    /// recruitment request, the secretariat's head publishes his own document, the archivist handles his own loan, the
    /// PMO's head names the manager of his own charter, and the clearance of the holder of IT support or of the accountant's
    /// role clears her own equipment or finances. The option that keeps a manager rule off the person a step is about does
    /// not reach a role's holders; any other step that goes to that person fails.
    /// </summary>
    private static readonly HashSet<(string Process, string Task, string Person)> OnlyHolderSteps =
    [
        (DemoHr.LeaveKey, Leave.Registration, "hr.expert"),
        (DemoHr.RecruitmentKey, Recruitment.HrReview, "hr.expert"),
        (DemoHr.RecruitmentKey, Recruitment.Screening, "hr.expert"),
        (DemoHr.RecruitmentKey, Recruitment.Contract, "hr.expert"),
        (DemoHr.ClearanceKey, Clearance.Equipment, "infra.head"),
        (DemoHr.ClearanceKey, Clearance.Finance, "fin.acc"),
        (DemoEdms.ApprovalKey, DocApproval.Publish, "sec.head"),
        (DemoEdms.LoanKey, Loan.ArchiveReview, "sec.archive"),
        (DemoEdms.LoanKey, Loan.Handover, "sec.archive"),
        (DemoEdms.LoanKey, Loan.Return, "sec.archive"),
        (DemoPmo.CharterKey, Charter.AssignManager, "pmo.head"),
    ];

    private static string Route(IReadOnlyList<Step> trail) =>
        trail.Count == 0 ? "the start" : string.Join(" → ", trail.Select(s => $"{s.Task} ({s.Actor}{(s.Outcome is null ? "" : ": " + s.Outcome)})"));

    private async Task<DemoContext> Context(CancellationToken ct)
    {
        var ctx = new DemoContext(demo.App.Services, new DemoSeedOptions());
        await ctx.Refresh(ct);
        return ctx;
    }
}
