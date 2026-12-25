using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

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
    /// keeps its numbers. The record a case made carries the case's number (RecordStore.NumberFor) and takes its new one
    /// (<see cref="RenumberRecords"/>). The sealed audit trail keeps the numbers the cases had when they were seeded.
    /// </summary>
    private static async Task<List<DemoRenumbered>> Renumber(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyCollection<Guid> moved, FormStore forms, CancellationToken ct)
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
        await RenumberRecords(c, tx, renumbered, forms, ct);
        return renumbered;
    }

    /// <summary>
    /// The records the renumbered cases made, which carry the numbers their cases gave up (RecordStore.NumberFor: the start
    /// form's record, or the case form's first save at a step), take the cases' new numbers, so the list, the record page, the
    /// header search and a print name a case and its record alike: the record's number and its autonumber fields, the title
    /// and search text made from them (ValueText, as RetitleJob makes them), the history row and the case's variables that
    /// hold the autonumber fields, and the notifications about the record. A record that took its form's own number keeps it.
    /// </summary>
    private static async Task RenumberRecords(NpgsqlConnection c, NpgsqlTransaction tx, List<DemoRenumbered> renumbered, FormStore forms, CancellationToken ct)
    {
        if (renumbered.Count == 0) return;
        var records = (await c.QueryAsync<(Guid Id, Guid Case, Guid FormId, int FormVersion, string Data, string From, string To)>(tx.Cmd("""
            select r.id, i.id, r.form_id, r.form_version, r.data::text, v.from_number, v.to_number
            from unnest(@ids, @froms, @tos) as v(id, from_number, to_number)
            join bpm.instances i on i.id = v.id
            join forms.records r on r.id = i.record_id and r.number = v.from_number
            order by r.id
            """, new
        {
            ids = renumbered.Select(x => x.Id).ToArray(),
            froms = renumbered.Select(x => x.From).ToArray(),
            tos = renumbered.Select(x => x.To).ToArray(),
        }, ct))).ToList();
        if (records.Count == 0) return;

        // through numbers no record has, as records_form_number_uq is checked row by row: a record may take the number another
        // record of its form gives up
        await c.ExecuteAsync(tx.Cmd("update forms.records set number = '~' || id::text where id = any(@ids)",
            new { ids = records.Select(r => r.Id).ToArray() }, ct));
        foreach (var r in records)
        {
            var own = await forms.Version(r.FormId, r.FormVersion, ct, tx)
                      ?? throw new InvalidOperationException($"demo: the record of {r.To} has a form version that is not there");
            var current = (await forms.Get(r.FormId, ct, tx))?.CurrentVersion is { } v ? (await forms.Version(r.FormId, v, ct, tx))?.Parsed : null;
            var data = JsonNode.Parse(r.Data)!.AsObject();
            var autonumbers = own.Parsed.Fields.Where(f => f.Type == "autonumber" && J.Text(data[f.Key]) == r.From).Select(f => f.Key).ToList();
            foreach (var key in autonumbers) data[key] = r.To;
            var title = ValueText.Title(own.Parsed.Settings.TitleTemplate, own.Parsed, data, r.To, current);
            var search = ValueText.Search(own.Parsed, data, r.To, title, current);
            await c.ExecuteAsync(tx.Cmd("""
                update forms.records set number = @To, data = @data, title = @title, search = core.fa_tsv(@search) where id = @Id
                """, new { r.Id, r.To, data = new Jsonb(data), title, search }, ct));
            foreach (var key in autonumbers)
                await c.ExecuteAsync(tx.Cmd("""
                    update forms.record_history set changes = jsonb_set(changes, array[@key, 'to'], to_jsonb(@To::text))
                    where record_id = @Id and changes -> @key ->> 'to' = @From;
                    update bpm.instances set variables = jsonb_set(variables, array[@key], to_jsonb(@To::text))
                    where id = @Case and variables ->> @key = @From;
                    """, new { r.Id, r.Case, key, r.From, r.To }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update core.notifications set title = replace(title, @From, @To), body = replace(body, @From, @To)
                where link like '/forms/%/records/' || @Id::text || '%' and (strpos(title, @From) > 0 or strpos(coalesce(body, ''), @From) > 0)
                """, new { r.Id, r.From, r.To }, ct));
        }
    }

    /// <summary>A case number as ProcessEngine.NextNumber writes it: an optional prefix, the Jalali year and the sequence.</summary>
    [GeneratedRegex(@"^(?:(?<prefix>.+)-)?(?<year>\d{4})-(?<seq>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CaseNumber();
}
