using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;

namespace Raval.Modules.Demo;

/// <summary>A sample case's number as the engine gave it and as <see cref="DemoTimes"/> gives it after the case's time.</summary>
internal sealed record DemoRenumbered(Guid Id, string From, string To);

internal static partial class DemoTimes
{
    /// <summary>
    /// The sample cases' numbers follow the year each case began in (docs/spec/DEMO.md §4.7): the engine numbers a case with
    /// the Jalali year of the moment it runs (ProcessEngine.NextNumber: «LV-1405-0001»), the build's, while the sample
    /// history reaches into the year before when the package is built in its first weeks — a case begun in Esfand. The cases
    /// of each process that has a case in <paramref name="moved"/>, in the order they began, are numbered again from one in
    /// each Jalali year they began in (Tehran), with that year in the number and as many digits as the engine gave; the
    /// process's counters (core.counters <c>bpm:{process}:{year}</c>) are left at the last number of each of those years and
    /// no other, so the next case — the presenter's — takes the next number of its own year; and the notifications about a
    /// case (their link is the case or one of its steps) name it by its new number. A process with a number of another shape
    /// keeps its numbers. The sealed audit trail keeps the numbers the cases had when they were seeded.
    /// </summary>
    private static async Task<List<DemoRenumbered>> Renumber(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyCollection<Guid> moved, CancellationToken ct)
    {
        var renumbered = new List<DemoRenumbered>();
        var processes = (await c.QueryAsync<Guid>(tx.Cmd("select distinct process_id from bpm.instances where id = any(@moved)",
            new { moved = moved.ToArray() }, ct))).ToList();
        foreach (var process in processes)
        {
            var cases = (await c.QueryAsync<(Guid Id, string? Number, DateTime Started)>(tx.Cmd("""
                select id, number, started_at from bpm.instances where process_id = @process order by started_at, id
                """, new { process }, ct))).ToList();
            var numbers = cases.Select(x => x.Number is null ? null : CaseNumber().Match(x.Number)).ToList();
            if (numbers.Any(m => m is not { Success: true })) continue;

            var years = new Dictionary<int, int>();
            var changed = new List<DemoRenumbered>();
            for (var i = 0; i < cases.Count; i++)
            {
                var m = numbers[i]!;
                var (year, _, _) = Jalali.Parts(cases[i].Started);
                var seq = years[year] = years.GetValueOrDefault(year) + 1;
                var prefix = m.Groups["prefix"].Success ? m.Groups["prefix"].Value + "-" : "";
                var to = prefix + year.ToString(CultureInfo.InvariantCulture) + "-"
                    + seq.ToString(CultureInfo.InvariantCulture).PadLeft(m.Groups["seq"].Length, '0');
                if (to != cases[i].Number) changed.Add(new DemoRenumbered(cases[i].Id, cases[i].Number!, to));
            }
            if (changed.Count == 0) continue;

            // through numbers no case has, as instances_number_uq is checked row by row: a case may take the number another
            // case of its process gives up in the same statement
            var ids = changed.Select(x => x.Id).ToArray();
            await c.ExecuteAsync(tx.Cmd("update bpm.instances set number = '~' || id::text where id = any(@ids)", new { ids }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.instances i set number = v.number from unnest(@ids, @numbers) as v(id, number) where i.id = v.id
                """, new { ids, numbers = changed.Select(x => x.To).ToArray() }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                delete from core.counters where scope like @scopes;
                insert into core.counters (scope, value) select * from unnest(@keys, @values);
                """, new
            {
                scopes = $"bpm:{process}:%",
                keys = years.Keys.Select(y => $"bpm:{process}:{y.ToString(CultureInfo.InvariantCulture)}").ToArray(),
                values = years.Values.Select(n => (long)n).ToArray(),
            }, ct));
            foreach (var x in changed)
                await c.ExecuteAsync(tx.Cmd("""
                    update core.notifications set title = replace(title, @from, @to), body = replace(body, @from, @to)
                    where (link = '/instances/' || @id::text or link in (select '/tasks/' || t.id::text from bpm.tasks t where t.instance_id = @id))
                      and (strpos(title, @from) > 0 or strpos(coalesce(body, ''), @from) > 0)
                    """, new { x.Id, from = x.From, to = x.To }, ct));
            renumbered.AddRange(changed);
        }
        return renumbered;
    }

    /// <summary>A case number as ProcessEngine.NextNumber writes it: an optional prefix, the Jalali year and the sequence.</summary>
    [GeneratedRegex(@"^(?:(?<prefix>.+)-)?(?<year>\d{4})-(?<seq>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CaseNumber();
}
