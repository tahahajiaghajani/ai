using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Analytics;

namespace Raval.Tests.Reports;

/// <summary>Business calendar, Holt-Winters, anomalies, process mining/conformance on known logs and SLA risk (no database).</summary>
public class AnalyticsPureTests
{
    [Fact]
    public void BusinessCalendarCountsWorkingMinutes()
    {
        var cal = new BusinessCalendar([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0));
        var wed = Jalali.ToUtc(1405, 9, 4, 14, 30); // Wednesday afternoon
        var sat = Jalali.ToUtc(1405, 9, 7, 8, 30);  // Saturday morning
        Assert.Equal(120, cal.WorkingMinutes(wed, sat), 3);
        Assert.Equal(sat, cal.AddWorkingMinutes(wed, 120));
        var withHoliday = new BusinessCalendar([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0), [DateOnly.FromDateTime(Jalali.ToTehran(sat).Date)]);
        Assert.Equal(60, withHoliday.WorkingMinutes(wed, sat), 3);
    }

    [Fact]
    public void HoltWintersForecastsASeasonalSeries()
    {
        var rnd = new Random(7);
        double Truth(int t) => 100 + 0.5 * t + 15 * Math.Sin(2 * Math.PI * t / 7);
        var y = Enumerable.Range(0, 140).Select(t => Truth(t) + (rnd.NextDouble() - 0.5) * 6).ToList();
        var fit = Ets.Fit(y, 7);
        Assert.EndsWith("A", fit.Model); // seasonal
        var fc = Ets.Forecast(fit, y.Count, 14);
        var mape = fc.Select((f, i) => Math.Abs(f.Mean - Truth(140 + i)) / Truth(140 + i)).Average();
        Assert.True(mape < 0.05, $"MAPE {mape:P1}");
        var inside = fc.Count(f => Truth(140 + f.Step - 1) >= f.Lower95 && Truth(140 + f.Step - 1) <= f.Upper95);
        Assert.True(inside >= 12, $"{inside}/14 inside the 95% interval");
        Assert.True(fc[^1].Upper95 - fc[^1].Lower95 >= fc[0].Upper95 - fc[0].Lower95); // intervals widen
        Assert.All(fc, f => Assert.True(f.Lower80 >= f.Lower95 && f.Upper80 <= f.Upper95));

        // a flat series: simple smoothing, no negative counts
        var flat = Ets.Fit([3, 2, 4, 3, 3, 2, 4, 3, 2, 3], 7);
        Assert.All(Ets.Forecast(flat, 10, 5), f => Assert.True(f.Lower95 >= 0));
    }

    [Fact]
    public void AnomaliesUseRobustZOnTheSameWeekday()
    {
        var start = Jalali.ToUtc(1405, 6, 1);
        var series = Enumerable.Range(0, 70).Select(i =>
        {
            var weekday = i % 7;
            var v = weekday == 6 ? 2.0 : 40 + (i * 7 % 5); // Fridays are quiet
            return (start.AddDays(i), v);
        }).ToList();
        Assert.Empty(AnomalyDetector.Scan("cases", series, 14));
        series[66] = (series[66].Item1, 140);
        var found = AnomalyDetector.Scan("cases", series, 14);
        var a = Assert.Single(found);
        Assert.Equal(("up", series[66].Item1), (a.Direction, a.Day));
        Assert.Equal("critical", a.Severity);
    }

    private static readonly Guid U1 = Guid.NewGuid(), U2 = Guid.NewGuid(), Unit1 = Guid.NewGuid(), Unit2 = Guid.NewGuid();

    private static (List<CaseInfo>, List<LogEvent>) KnownLog()
    {
        var t0 = Jalali.ToUtc(1405, 8, 1, 9, 0);
        var cases = new List<CaseInfo>();
        var events = new List<LogEvent>();
        long seq = 0;
        void Case(string[] acts, bool done, int k)
        {
            var id = Guid.NewGuid();
            var t = t0.AddDays(k);
            var start = t;
            foreach (var a in acts)
            {
                t = t.AddHours(1);
                var actor = a == "B" ? U2 : U1;
                events.Add(new LogEvent(id, a, "userTask", "گام " + a, t, t.AddHours(a == "B" ? 2 : 1), actor, actor == U1 ? Unit1 : Unit2, seq++));
                events.Add(new LogEvent(id, "g" + seq, "exclusiveGateway", "", t, t, null, null, seq++)); // ignored
                t = t.AddHours(a == "B" ? 2 : 1);
            }
            cases.Add(new CaseInfo(id, start, done ? t.AddHours(1) : null, done ? "completed" : "active"));
        }
        Case(["A", "B", "C"], true, 0);
        Case(["A", "B", "C"], true, 1);
        Case(["A", "B", "B", "C"], true, 2);
        Case(["A", "C"], true, 3);
        Case(["A", "B"], false, 4);
        return (cases, events);
    }

    [Fact]
    public void MiningAKnownLog()
    {
        var (cases, events) = KnownLog();
        var model = ProcessModelInfo.Parse(JsonNode.Parse("""
            {"nodes":[{"id":"s","type":"startEvent"},{"id":"A","type":"userTask"},{"id":"B","type":"userTask"},{"id":"g","type":"exclusiveGateway"},
                      {"id":"C","type":"bpmn:UserTask"},{"id":"e","type":"endEvent"}],
             "flows":[{"sourceRef":"s","targetRef":"A"},{"sourceRef":"A","targetRef":"B"},{"sourceRef":"B","targetRef":"g"},
                      {"sourceRef":"g","targetRef":"C"},{"sourceRef":"g","targetRef":"B"},{"sourceRef":"C","targetRef":"e"}]}
            """));
        var m = ProcessMining.Mine(cases, events, model);
        int E(string a, string b) => m.Edges.FirstOrDefault(e => e.Source == a && e.Target == b)?.Count ?? 0;
        Assert.Equal(5, E(ProcessMining.Start, "A"));
        Assert.Equal(4, E("A", "B"));
        Assert.Equal(3, E("B", "C"));
        Assert.Equal(1, E("B", "B"));
        Assert.Equal(1, E("A", "C"));
        Assert.Equal(4, E("C", ProcessMining.End));
        Assert.Equal(1.0, m.Edges.First(e => e.Source == "A" && e.Target == "B").MeanHours); // one hour of waiting
        Assert.Equal(2.0, m.Nodes.First(n => n.Id == "B").MeanHours);
        Assert.DoesNotContain(m.Nodes, n => n.Id.StartsWith('g'));

        var top = m.Variants[0];
        Assert.Equal(["A", "B", "C"], top.Activities);
        Assert.Equal(2, top.Cases);
        Assert.Equal(4, m.Variants.Count);
        Assert.Equal(1, m.Rework.Cases);
        Assert.Equal(("B", 1), (m.Rework.Activities.Single().Id, m.Rework.Activities.Single().Extra));
        Assert.Equal(4, m.PeopleHandovers.First(h => h.From == U1 && h.To == U2).Count);
        Assert.Equal(3, m.PeopleHandovers.First(h => h.From == U2 && h.To == U1).Count);
        Assert.Equal(4, m.UnitHandovers.First(h => h.From == Unit1 && h.To == Unit2).Count);
        Assert.Equal("B", m.Bottlenecks[0].Id);

        var c = m.Conformance!;
        Assert.True(c.Available);
        Assert.Equal(Math.Round(17.0 / 18, 4), c.Fitness);
        Assert.Equal((4, 5), (c.ConformingCases, c.Cases));
        var d = Assert.Single(c.Deviations);
        Assert.Equal(("A", "C", 1), (d.Source, d.Target, d.Count));
        Assert.Equal(4, m.Summary.Completed);
    }

    [Fact]
    public void ConformanceAllowsParallelInterleaving()
    {
        var model = ProcessModelInfo.Parse(JsonNode.Parse("""
            {"elements":{"s":{"type":"startEvent"},"A":{"type":"userTask"},"P":{"type":"parallelGateway"},"B":{"type":"serviceTask"},
                         "C":{"type":"userTask"},"J":{"type":"parallelGateway"},"D":{"type":"userTask","multiInstance":{"collection":"x"}},"e":{"type":"endEvent"}},
             "sequenceFlows":[{"source":"s","target":"A"},{"source":"A","target":"P"},{"source":"P","target":"B"},{"source":"P","target":"C"},
                              {"source":"B","target":"J"},{"source":"C","target":"J"},{"source":"J","target":"D"},{"source":"D","target":"e"}]}
            """));
        foreach (var (a, b) in new[] { ("A", "B"), ("A", "C"), ("B", "C"), ("C", "B"), ("B", "D"), ("C", "D"), ("D", "D"), ("D", ProcessMining.End), (ProcessMining.Start, "A") })
            Assert.True(model.Allows(a, b), $"{a} → {b}");
        Assert.False(model.Allows("A", "D"));
        Assert.False(model.Allows(ProcessMining.Start, "B"));
        Assert.False(ProcessModelInfo.Parse(JsonNode.Parse("{}")).HasFlows);
    }

    [Fact]
    public void SlaRiskFromTheEmpiricalDistribution()
    {
        double[] history = [2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        var (fresh, remaining, basis) = AnalyticsService.EstimateRisk(history, 0, 8);
        Assert.Equal("history", basis);
        Assert.Equal(3.5 / 11, fresh!.Value, 6);
        Assert.Equal(6.5, remaining!.Value, 6);
        var (late, _, _) = AnalyticsService.EstimateRisk(history, 9, 10);
        Assert.Equal(0.5, late!.Value, 6);
        Assert.True(AnalyticsService.EstimateRisk(history, 7.5, 8).Risk > fresh);
        Assert.Equal((1.0, "overdue"), (AnalyticsService.EstimateRisk(history, 12, 10).Risk!.Value, AnalyticsService.EstimateRisk(history, 12, 10).Basis));
        Assert.Equal("low", AnalyticsService.Level(0.1, "history"));
        Assert.Equal("high", AnalyticsService.Level(0.9, "history"));
        Assert.Equal("breached", AnalyticsService.Level(1, "overdue"));
        // little history: elapsed / budget
        var (h1, _, hb) = AnalyticsService.EstimateRisk([1, 2], 1, 10);
        var (h2, _, _) = AnalyticsService.EstimateRisk([1, 2], 9, 10);
        Assert.Equal("heuristic", hb);
        Assert.True(h1 < 0.1 && h2 > 0.6);
        Assert.Null(AnalyticsService.EstimateRisk(history, 3, null).Risk);
    }
}
