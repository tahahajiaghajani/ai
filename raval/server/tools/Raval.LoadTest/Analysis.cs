using System.Text;
using System.Text.Json.Nodes;
using Npgsql;

namespace Raval.LoadTest;

/// <summary>What the database says about a run window: AI usage by class and person (fairness), job dispatch lag,
/// automation lag, engine probe lag, numbering duplicates and stuck jobs.</summary>
public static class Analysis
{
    public static async Task<(string Text, JsonObject Json)> Run(Options o, SeedState s, DateTime from, DateTime to, IReadOnlyCollection<Guid>? timerProbes = null,
        IReadOnlyCollection<Guid>? aiProbes = null)
    {
        var sb = new StringBuilder();
        var json = new JsonObject();
        await using var c = new NpgsqlConnection(o.DbConnection);
        await c.OpenAsync();

        async Task<List<object?[]>> Rows(string sql, params (string, object?)[] args)
        {
            await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 60 };
            cmd.Parameters.AddWithValue("from", from);
            cmd.Parameters.AddWithValue("to", to);
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<object?[]>();
            while (await r.ReadAsync())
            {
                var row = new object?[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                list.Add(row);
            }
            return list;
        }

        // ---- AI usage by class/feature/status
        var usage = await Rows("""
            select priority, feature, status, count(*)::int, round(avg(queue_ms))::int, percentile_disc(0.95) within group (order by queue_ms)::int,
                   max(queue_ms)::int, round(avg(duration_ms))::int, sum(coalesce(tokens_in,0) + coalesce(tokens_out,0))::bigint
            from ai.usage where at between @from and @to group by 1, 2, 3 order by 1, 2, 3
            """);
        if (usage.Count > 0)
        {
            sb.AppendLine("  ai.usage in window: priority feature status n avgQueueMs p95QueueMs maxQueueMs avgRunMs tokens");
            var arr = new JsonArray();
            foreach (var r in usage)
            {
                sb.AppendLine($"    {r[0],-11} {r[1],-18} {r[2],-9} {r[3],5} {r[4],8} {r[5],8} {r[6],8} {r[7],8} {r[8],8}");
                arr.Add(new JsonObject { ["priority"] = r[0]?.ToString(), ["feature"] = r[1]?.ToString(), ["status"] = r[2]?.ToString(), ["n"] = Convert.ToInt32(r[3]),
                    ["avgQueueMs"] = r[4] is null ? null : Convert.ToInt32(r[4]), ["p95QueueMs"] = r[5] is null ? null : Convert.ToInt32(r[5]), ["maxQueueMs"] = r[6] is null ? null : Convert.ToInt32(r[6]) });
            }
            json["aiUsage"] = arr;
            // fairness of the interactive assistant between people (answered calls per person)
            var per = await Rows("""
                select user_id, count(*) filter (where status = 'ok')::int, count(*)::int, round(avg(queue_ms) filter (where status = 'ok'))::int,
                       sum(coalesce(tokens_in,0) + coalesce(tokens_out,0))::bigint
                from ai.usage where at between @from and @to and feature = 'assistant' and user_id is not null group by 1
                """);
            if (per.Count > 1)
            {
                var ok = per.Select(r => (double)Convert.ToInt32(r[1])).ToArray();
                var jain = ok.Sum() * ok.Sum() / (ok.Length * ok.Sum(x => x * x));
                var waits = per.Where(r => r[3] is not null).Select(r => Convert.ToDouble(r[3])).OrderBy(x => x).ToArray();
                sb.AppendLine($"  assistant fairness: {per.Count} people, answered per person min {ok.Min()} median {ok.OrderBy(x => x).ElementAt(ok.Length / 2)} max {ok.Max()}, Jain index {jain:0.000}; mean queue per person min {(waits.Length > 0 ? waits[0] : 0)} max {(waits.Length > 0 ? waits[^1] : 0)} ms");
                json["fairnessJain"] = Math.Round(jain, 3);
                json["answeredPerPersonMin"] = ok.Min();
                json["answeredPerPersonMax"] = ok.Max();
            }
            var quota = await Rows("""
                select u.username::text, sum(coalesce(a.tokens_in,0) + coalesce(a.tokens_out,0))::bigint as today
                from ai.usage a join iam.users u on u.id = a.user_id
                where a.at >= date_trunc('day', now() at time zone 'Asia/Tehran') at time zone 'Asia/Tehran'
                group by 1 order by 2 desc limit 3
                """);
            if (quota.Count > 0) sb.AppendLine($"  tokens used today (top): {string.Join(", ", quota.Select(r => $"{r[0]}={r[1]}"))}");
            json["tokensTodayTop"] = new JsonArray(quota.Select(r => (JsonNode?)new JsonObject { ["user"] = r[0]?.ToString(), ["tokens"] = Convert.ToInt64(r[1]) }).ToArray());
        }

        // ---- job dispatch lag (claim time − due time) per lane for jobs due in the window
        var lag = await Rows("""
            select lane, count(*)::int,
                   round(avg(extract(epoch from started_at - run_at))::numeric, 2)::float8,
                   round((percentile_disc(0.95) within group (order by extract(epoch from started_at - run_at)))::numeric, 2)::float8,
                   round(max(extract(epoch from started_at - run_at))::numeric, 2)::float8,
                   count(*) filter (where status in ('failed', 'dead'))::int,
                   count(*) filter (where status = 'queued')::int,
                   count(*) filter (where status = 'running')::int
            from core.jobs where run_at between @from and @to and started_at is not null and started_at >= run_at
            group by lane order by lane
            """);
        sb.AppendLine("  job dispatch lag (start − due) for jobs due in window: lane n avg p95 max (s) failed/dead queued running");
        var lagJson = new JsonArray();
        foreach (var r in lag)
        {
            sb.AppendLine($"    {r[0],-8} {r[1],6} {r[2],7} {r[3],7} {r[4],8} {r[5],4} {r[6],4} {r[7],4}");
            lagJson.Add(new JsonObject { ["lane"] = r[0]?.ToString(), ["n"] = Convert.ToInt32(r[1]), ["avgS"] = Convert.ToDouble(r[2]), ["p95S"] = Convert.ToDouble(r[3]), ["maxS"] = Convert.ToDouble(r[4]), ["failed"] = Convert.ToInt32(r[5]) });
        }
        json["jobLag"] = lagJson;
        var kinds = await Rows("""
            select kind, status, count(*)::int, max(attempts)::int, left(max(last_error), 160)
            from core.jobs where created_at between @from and @to group by 1, 2 order by 1, 2
            """);
        sb.AppendLine("  jobs created in window: " + string.Join("; ", kinds.Select(r => $"{r[0]} {r[1]}×{r[2]}{(r[1]?.ToString() is "failed" or "dead" ? $" ({r[4]})" : "")}")));
        var waiting = await Rows("""
            select lane, kind, count(*)::int, round(max(extract(epoch from now() - run_at))::numeric, 1)::float8
            from core.jobs where status = 'queued' and run_at <= now() group by 1, 2 order by 3 desc limit 8
            """);
        sb.AppendLine("  due jobs still waiting now: " + (waiting.Count == 0 ? "none" : string.Join("; ", waiting.Select(r => $"{r[0]}/{r[1]}×{r[2]} oldest {r[3]}s"))));
        json["dueJobsWaitingNow"] = waiting.Sum(r => Convert.ToInt32(r[2]));

        // ---- automation lag: record written → run finished
        var auto = await Rows("""
            select count(*)::int, count(*) filter (where ru.status = 'ok')::int,
                   round(avg(extract(epoch from ru.created_at - h.changed_at))::numeric, 2)::float8,
                   round((percentile_disc(0.95) within group (order by extract(epoch from ru.finished_at - h.changed_at)))::numeric, 2)::float8,
                   round(max(extract(epoch from ru.finished_at - h.changed_at))::numeric, 2)::float8
            from auto.runs ru join forms.record_history h on 'h:' || h.id = ru.event_key
            where h.changed_at between @from and @to
            """);
        var pendingAuto = await Rows("""
            select count(*)::int from forms.records r
            where r.form_id = @form and r.created_at between @from and @to and r.status <> 'draft'
              and not exists (select 1 from auto.runs ru where ru.record_id = r.id)
            """, ("form", s.FormId));
        if (auto.Count > 0)
        {
            var a = auto[0];
            sb.AppendLine($"  automation: runs {a[0]} ok {a[1]}; record→run queued avg {a[2]}s; record→run finished p95 {a[3]}s max {a[4]}s; records of window without a run yet: {pendingAuto[0][0]}");
            json["automation"] = new JsonObject { ["runs"] = Convert.ToInt32(a[0]), ["queuedAvgS"] = a[2] is null ? null : Convert.ToDouble(a[2]), ["finishedP95S"] = a[3] is null ? null : Convert.ToDouble(a[3]), ["finishedMaxS"] = a[4] is null ? null : Convert.ToDouble(a[4]), ["withoutRun"] = Convert.ToInt32(pendingAuto[0][0]) };
        }

        // ---- engine probe: a 1-second timer process should end ~1 s after its start
        if (timerProbes is { Count: > 0 })
        {
            var t = await Rows("""
                select count(*)::int, count(*) filter (where status = 'completed')::int,
                       round(avg(extract(epoch from ended_at - started_at))::numeric, 2)::float8,
                       round(max(extract(epoch from coalesce(ended_at, now()) - started_at))::numeric, 2)::float8
                from bpm.instances where id = any(@ids)
                """, ("ids", timerProbes.ToArray()));
            sb.AppendLine($"  engine probe (1 s timer): started {t[0][0]} completed {t[0][1]} avg duration {t[0][2]}s max {t[0][3]}s");
            json["engineProbe"] = new JsonObject { ["started"] = Convert.ToInt32(t[0][0]), ["completed"] = Convert.ToInt32(t[0][1]), ["avgS"] = t[0][2] is null ? null : Convert.ToDouble(t[0][2]), ["maxS"] = t[0][3] is null ? null : Convert.ToDouble(t[0][3]) };
        }
        if (aiProbes is { Count: > 0 })
        {
            var t = await Rows("""
                select count(*)::int, count(*) filter (where status = 'completed')::int,
                       round(avg(extract(epoch from ended_at - started_at))::numeric, 2)::float8,
                       round(max(extract(epoch from coalesce(ended_at, now()) - started_at))::numeric, 2)::float8,
                       count(*) filter (where status = 'completed' and variables->>'summaryStatus' = 'ok')::int
                from bpm.instances where id = any(@ids)
                """, ("ids", aiProbes.ToArray()));
            sb.AppendLine($"  AI-task cases (engine lane): started {t[0][0]} completed {t[0][1]} (AI ok {t[0][4]}) avg {t[0][2]}s max/age {t[0][3]}s");
            json["aiTaskCases"] = new JsonObject { ["started"] = Convert.ToInt32(t[0][0]), ["completed"] = Convert.ToInt32(t[0][1]), ["avgS"] = t[0][2] is null ? null : Convert.ToDouble(t[0][2]), ["maxS"] = t[0][3] is null ? null : Convert.ToDouble(t[0][3]) };
        }

        // ---- integrity: numbering and stuck work
        var dupRecords = await Rows("select count(*)::int from (select form_id, number from forms.records where number is not null group by 1, 2 having count(*) > 1) d");
        var dupCases = await Rows("select count(*)::int from (select process_id, number from bpm.instances where number is not null group by 1, 2 having count(*) > 1) d");
        var noNumber = await Rows("select count(*)::int from forms.records where form_id = @form and status = 'submitted' and number is null", ("form", s.FormId));
        var newRecords = await Rows("select count(*)::int from forms.records where created_at between @from and @to");
        var newCases = await Rows("select count(*)::int from bpm.instances where started_at between @from and @to");
        var gaps = await Rows("""
            select count(*)::int, coalesce(max(n) - min(n) + 1 - count(*), 0)::int from (
              select split_part(number, '-', 2)::int as n from forms.records where form_id = @form and number ~ '^[0-9]+-[0-9]+$') x
            """, ("form", s.FormId));
        var stuck = await Rows("""
            select count(*) filter (where status = 'running' and locked_until < now())::int,
                   count(*) filter (where status = 'running' and started_at < now() - interval '5 minutes')::int,
                   count(*) filter (where status in ('failed', 'dead'))::int
            from core.jobs
            """);
        sb.AppendLine($"  integrity: new records {newRecords[0][0]}, new cases {newCases[0][0]}; duplicate record numbers {dupRecords[0][0]}, duplicate case numbers {dupCases[0][0]}, submitted records without number {noNumber[0][0]}; record number gaps {gaps[0][1]} of {gaps[0][0]}");
        sb.AppendLine($"  jobs now: running with expired lease {stuck[0][0]}, running > 5 min {stuck[0][1]}, failed/dead in total {stuck[0][2]}");
        json["integrity"] = new JsonObject
        {
            ["newRecords"] = Convert.ToInt32(newRecords[0][0]), ["newCases"] = Convert.ToInt32(newCases[0][0]),
            ["duplicateRecordNumbers"] = Convert.ToInt32(dupRecords[0][0]), ["duplicateCaseNumbers"] = Convert.ToInt32(dupCases[0][0]),
            ["recordNumberGaps"] = Convert.ToInt32(gaps[0][1]), ["expiredLeases"] = Convert.ToInt32(stuck[0][0]), ["runningOver5Min"] = Convert.ToInt32(stuck[0][1]),
            ["failedOrDeadJobsTotal"] = Convert.ToInt32(stuck[0][2]),
        };
        return (sb.ToString(), json);
    }
}
