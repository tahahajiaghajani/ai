using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Analytics;
using Raval.Modules.Reports;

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
    public void ForecastIntervalsMatchASimulationOfTheModel()
    {
        // damped trend + weekly season: simulate the model forward and compare the spread of the last step and of the total
        double[] seasonals = [3, -2, 1, 0, -1, 2, -3];
        var fit = new EtsFit("AAdA", 7, 0.3, 0.05, 0.1, 0.9, 2.0, 0, 0, null, 100, 1.5, seasonals, []);
        const int n = 50, h = 14, sims = 20000;
        var rnd = new Random(11);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        var last = new double[sims];
        var sums = new double[sims];
        for (var k = 0; k < sims; k++)
        {
            double l = fit.Level, b = fit.Trend, y = 0, sum = 0;
            var s = (double[])seasonals.Clone();
            for (var t = 1; t <= h; t++)
            {
                var i = (n - 1 + t) % 7;
                var e = fit.Sigma * Gauss();
                y = l + fit.Phi * b + s[i] + e;
                l = l + fit.Phi * b + fit.Alpha * e;
                b = fit.Phi * b + fit.Beta * e;
                s[i] += fit.Gamma * e;
                sum += y;
            }
            last[k] = y;
            sums[k] = sum;
        }
        static (double Mean, double Sd) Stats(double[] xs)
        {
            var m = xs.Average();
            return (m, Math.Sqrt(xs.Sum(x => (x - m) * (x - m)) / (xs.Length - 1)));
        }
        var step = Ets.Forecast(fit, n, h, nonNegative: false)[^1];
        var total = Ets.Total(fit, n, h, counts: false);
        var (lastMean, lastSd) = Stats(last);
        var (sumMean, sumSd) = Stats(sums);
        Assert.True(Math.Abs(step.Mean - lastMean) < 0.2, $"{step.Mean} vs {lastMean}");
        Assert.InRange((step.Upper95 - step.Mean) / 1.96 / lastSd, 0.96, 1.04);
        Assert.True(Math.Abs(total.Mean - sumMean) < 1.5, $"{total.Mean} vs {sumMean}");
        Assert.InRange((total.Upper95 - total.Mean) / 1.96 / sumSd, 0.96, 1.04);
    }

    [Fact]
    public void CountForecastsNeverClaimCertainty()
    {
        // a perfectly periodic series is fitted exactly (σ ≈ 0); Poisson noise still widens the intervals
        var y = Enumerable.Range(0, 70).Select(i => i % 7 is 0 or 3 ? 2.0 : 0.0).ToList();
        var fit = Ets.Fit(y, 7);
        Assert.True(fit.Sigma < 1e-3);
        var steps = Ets.Forecast(fit, y.Count, 14, counts: true);
        Assert.Contains(steps, s => s.Mean > 1 && s.Upper80 - s.Mean >= 1.28 * Math.Sqrt(s.Mean) - 1e-9);
        var total = Ets.Total(fit, y.Count, 14);
        Assert.Equal(8, total.Mean, 1);
        Assert.True(total.Lower80 < total.Mean && total.Upper80 > total.Mean + 3);

        // the total's spread is smaller than adding up the steps' spreads
        var rnd = new Random(5);
        var noisy = Enumerable.Range(0, 120).Select(t => 30 + 8 * Math.Sin(2 * Math.PI * t / 7) + rnd.NextDouble() * 10).ToList();
        var nf = Ets.Fit(noisy, 7);
        var perStep = Ets.Forecast(nf, noisy.Count, 14).Sum(f => f.Upper80 - f.Mean);
        var sum = Ets.Total(nf, noisy.Count, 14, counts: false);
        Assert.True(sum.Upper80 - sum.Mean < perStep, $"{sum.Upper80 - sum.Mean} vs {perStep}");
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

    [Fact]
    public void AnAnomalysFingerprintHasTheGregorianDayInEveryCulture()
    {
        // the key that replaces yesterday's insight with today's: on a thread set to Persian (fa-IR), whose own calendar is
        // the Persian one, it stays the day of the anomaly's data (the migration 0404 rewrote those written otherwise)
        string? fingerprint = null;
        var thread = new Thread(() =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");
            fingerprint = InsightsJob.AnomalyFingerprint("form:loans", new DateTime(2026, 12, 3, 20, 30, 0, DateTimeKind.Utc));
        });
        thread.Start();
        thread.Join();
        Assert.Equal("anomaly:form:loans:20261203", fingerprint);
    }

    [Fact]
    public void AFewCasesOnAQuietProcessAreNoAnomaly()
    {
        // one case against eight earlier same weekdays of which one had a case: the spread is no reason to call it unusual
        Assert.Equal(0, Stats.RobustZ(1, [0, 0, 0, 0, 0, 0, 0, 1]));
        Assert.Equal(0, Stats.RobustZ(2, [0, 0, 0, 0, 0, 0, 1, 1]));

        // a low-volume process: about 35 cases over three months, at most three on a day
        var start = Jalali.ToUtc(1405, 6, 1);
        var series = Enumerable.Range(0, 93).Select(i => (Day: start.AddDays(i), Value: 0.0)).ToList();
        void Set(int day, double v) => series[day] = (series[day].Day, v);
        foreach (var day in new[] { 3, 9, 15, 20, 26, 33, 38, 41, 47, 52, 58, 61, 66, 70, 74, 77, 80, 83, 85, 86, 88, 89, 90, 91, 92 }) Set(day, 1);
        Set(10, 3); Set(17, 2); Set(64, 1); Set(78, 2); Set(92, 3); Set(85, 2);
        var quiet = AnomalyDetector.Scan("cases", series, 30);
        Assert.True(quiet.Count == 0, string.Join("; ", quiet.Select(x => $"{Jalali.Format(x.Day)} {x.Value} vs {x.Baseline}: {x.Z} {x.Severity}")));

        // a real burst on such a process is still reported
        Set(90, 12);
        var burst = Assert.Single(AnomalyDetector.Scan("cases", series, 30));
        Assert.Equal((series[90].Day, "up"), (burst.Day, burst.Direction));
    }

    [Fact]
    public void HolidaysAreNoUnusualDays()
    {
        // a busy process: about forty cases a working day (Saturday to Wednesday), six on Thursday, none on Friday
        var start = Jalali.ToUtc(1405, 6, 1); // a Sunday
        var holiday = Jalali.ToUtc(1405, 8, 4); // a Monday
        var calendar = new BusinessCalendar([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0), [DateOnly.FromDateTime(Jalali.ToTehran(holiday).Date)]);
        static double Usual(DateTime day, int i) => (((int)Jalali.ToTehran(day).DayOfWeek + 1) % 7) switch { 5 => 6, 6 => 0, _ => 40 + i * 7 % 5 };
        List<(DateTime Day, double Value)> Series(int days) => [.. Enumerable.Range(0, days).Select(i => (start.AddDays(i), Usual(start.AddDays(i), i)))];
        var series = Series(70);
        var h = series.FindIndex(p => p.Day == holiday);
        Assert.Equal(64, h);
        Assert.Empty(AnomalyDetector.Scan("cases", series, 14, calendar));

        // nothing on the holiday, and the next day twice the usual: without the calendar a critical drop and a rise
        series[h] = (series[h].Day, 0);
        series[h + 1] = (series[h + 1].Day, 2 * series[h + 1].Value);
        var plain = AnomalyDetector.Scan("cases", series, 14);
        Assert.Equal([(holiday, "down"), (series[h + 1].Day, "up")], plain.Select(a => (a.Day, a.Direction)));
        Assert.Equal("critical", plain[0].Severity);
        Assert.Empty(AnomalyDetector.Scan("cases", series, 14, calendar));

        // a real drop still is one: on a working Monday, and on the day after the holiday
        series[h - 7] = (series[h - 7].Day, 3);
        series[h + 1] = (series[h + 1].Day, 3);
        Assert.Equal([(series[h - 7].Day, "down"), (series[h + 1].Day, "down")], AnomalyDetector.Scan("cases", series, 14, calendar).Select(a => (a.Day, a.Direction)));

        // with too little history to compare a day with its own weekday, a working day is compared with the working days
        // before it and a day off with the days off: a young process's quiet Thursday and Friday were critical drops
        var young = Series(27);
        Assert.Equal((DayOfWeek.Thursday, DayOfWeek.Friday), (Jalali.ToTehran(young[25].Day).DayOfWeek, Jalali.ToTehran(young[26].Day).DayOfWeek));
        Assert.Equal([(young[25].Day, "down"), (young[26].Day, "down")], AnomalyDetector.Scan("cases", young, 7).Select(a => (a.Day, a.Direction)));
        Assert.Empty(AnomalyDetector.Scan("cases", young, 7, calendar));
        young[23] = (young[23].Day, 5);
        var drop = Assert.Single(AnomalyDetector.Scan("cases", young, 7, calendar));
        Assert.Equal((young[23].Day, "down"), (drop.Day, drop.Direction));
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
        Assert.Equal(1.5 / 4, late!.Value, 6);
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

    /// <summary>
    /// The late share of the steps a task is compared with is read with one pseudo-step late with probability one half: the
    /// risk lies between that share and one half, however far into its budget the task is, so a share at a level's edge keeps
    /// its level or leans to "medium". A step late 150 times in the 500 last read (the most history read) is at 0.3 and so
    /// "medium" for a fresh task, and so is one late 3 times in 10 — round 6 made the pseudo-step late with the elapsed/budget
    /// probability, about 0.002 for a fresh task, which read them as "low" (0.2994 and 0.273).
    /// </summary>
    [Fact]
    public void TheRiskLiesBetweenTheLateShareOfPastStepsAndOneHalf()
    {
        double[] mostRead = [.. Enumerable.Repeat(10.0, 150), .. Enumerable.Repeat(2.0, 350)];
        var (risk, _, basis) = AnalyticsService.EstimateRisk(mostRead, 0, 8);
        Assert.Equal(("history", "medium"), (basis, AnalyticsService.Level(risk, basis)));
        Assert.Equal(150.5 / 501, risk!.Value, 10);
        double[] ten = [10, 10, 10, 2, 2, 2, 2, 2, 2, 2];
        (risk, _, basis) = AnalyticsService.EstimateRisk(ten, 0, 8);
        Assert.Equal(("history", "medium"), (basis, AnalyticsService.Level(risk, basis)));
        Assert.Equal(3.5 / 11, risk!.Value, 10);

        // every step compared at every elapsed time, late ones over the budget of eight hours and the others just within it
        var wrong = new List<string>();
        foreach (var n in new[] { 8, 9, 10, 11, 12, 15, 20, 33, 50, 100, 500 })
            for (var late = 0; late <= n; late++)
            {
                double[] history = [.. Enumerable.Repeat(10.0, late), .. Enumerable.Repeat(7.9, n - late)];
                var share = late / (double)n;
                foreach (var elapsed in new[] { 0, 1 / 6.0, 4, 7.5, 7.9 })
                {
                    var (r, _, b) = AnalyticsService.EstimateRisk(history, elapsed, 8);
                    var level = AnalyticsService.Level(r, b);
                    if (b != "history" || Math.Abs(r!.Value - (late + 0.5) / (n + 1)) > 1e-9
                        || r < Math.Min(share, 0.5) - 1e-9 || r > Math.Max(share, 0.5) + 1e-9
                        || level != AnalyticsService.Level(share, "history") && level != "medium")
                        wrong.Add($"{late} late of {n}, {elapsed} working hours in: {b} {r} {level}");
                }
            }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
    }

    /// <summary>
    /// Outside office hours the working clock stands still: a task opened at night, on a weekend or a holiday has had no
    /// working time yet, and a step done entirely outside office hours took none. Such steps finished in time and are part
    /// of what the task is compared with; a task that has had more working time than every past step leans on the
    /// elapsed/budget rule instead of reading one half; and a task whose working budget is spent while its due time is still
    /// ahead (due before the next working minute) has not breached it.
    /// </summary>
    [Fact]
    public void SlaRiskIsWellDefinedWhenTheWorkingClockStandsStill()
    {
        // every past step done after hours, the task opened after hours: all of them finished in time
        double[] afterHours = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (atNight, remaining, basis) = AnalyticsService.EstimateRisk(afterHours, 0, 8);
        Assert.Equal("history", basis);
        Assert.Equal(0.5 / 11, atNight!.Value, 6);
        Assert.Equal("low", AnalyticsService.Level(atNight, basis));
        Assert.Equal(0, remaining!.Value, 6);
        // ten working minutes in, longer than every past step: the history tells nothing of what is left, so the elapsed/budget
        // rule decides, low early in a long budget and high late in it — not one half whatever the budget
        var (tenMinutes, unknown, ruled) = AnalyticsService.EstimateRisk(afterHours, 1 / 6.0, 64);
        Assert.Equal((AnalyticsService.Heuristic(1 / 6.0, 64), "heuristic"), (tenMinutes!.Value, ruled));
        Assert.Equal("low", AnalyticsService.Level(tenMinutes, ruled));
        Assert.Null(unknown);
        var (lateInIt, _, lateBasis) = AnalyticsService.EstimateRisk(afterHours, 7.5, 8);
        Assert.Equal(("heuristic", "high"), (lateBasis, AnalyticsService.Level(lateInIt, lateBasis)));

        // half the steps done after hours, half took ten working hours: at zero elapsed every step counts, not the long ones only
        double[] mixed = [0, 0, 0, 0, 0, 10, 10, 10, 10, 10];
        var (fresh, half, _) = AnalyticsService.EstimateRisk(mixed, 0, 8);
        Assert.Equal(5.5 / 11, fresh!.Value, 6);
        Assert.Equal("medium", AnalyticsService.Level(fresh, "history"));
        Assert.Equal(5, half!.Value, 6);

        // in office hours, where the clock never stands still, a task that has had all its working budget is due right now: six
        // of the ten steps it is compared with took longer, which ten steps read as medium, leaning to one half
        // (ASpentBudgetIsReadByWhenInTheStretchPastStepsWereDone has the evening)
        double[] evening = [1.5, 1.5, 1.5, 1.5, 3, 3, 3, 3, 3, 3];
        var (spent, _, spentBasis) = AnalyticsService.EstimateRisk(evening, 1.5, 1.5);
        Assert.Equal("history", spentBasis);
        Assert.Equal(6.5 / 11, spent!.Value, 6);
        Assert.Equal("medium", AnalyticsService.Level(spent, spentBasis));
        Assert.Equal((1.0, "overdue"), (AnalyticsService.EstimateRisk(evening, 1.6, 1.5).Risk!.Value, AnalyticsService.EstimateRisk(evening, 1.6, 1.5).Basis));

        // due before the next working minute (opened on Thursday, due Thursday evening): no working budget at all
        var (noBudget, _, noBudgetBasis) = AnalyticsService.EstimateRisk(mixed, 0, 0);
        Assert.Equal(5.5 / 11, noBudget!.Value, 6);
        Assert.Equal("medium", AnalyticsService.Level(noBudget, noBudgetBasis));
        var (rule, _, ruleBasis) = AnalyticsService.EstimateRisk([1, 2], 0, 0);
        Assert.Equal(("heuristic", "high"), (ruleBasis, AnalyticsService.Level(rule, ruleBasis)));
        Assert.Equal(AnalyticsService.Heuristic(1, 1), AnalyticsService.Heuristic(0, 0));
    }

    /// <summary>
    /// The elapsed/budget rule (a new process, no history) reads how little working time is left, not only its share: due
    /// before office hours resume (no working budget) and due a working minute after they do read the same, high — round 6
    /// read the first "high" (a spent budget) and the second "low" (none of it spent) — and the rule runs on, without a step,
    /// from no budget to a long one, rising with the time spent and falling with the time given. A spent budget is high
    /// whatever its length, and long budgets read by their share as before.
    /// </summary>
    [Fact]
    public void TheElapsedBudgetRuleReadsHowLittleWorkingTimeIsLeft()
    {
        string Level(double elapsed, double budget) => AnalyticsService.Level(AnalyticsService.Heuristic(elapsed, budget), "heuristic");
        Assert.Equal(new[] { "high", "high", "high", "low" }, new[] { Level(0, 0), Level(0, 1 / 60.0), Level(0, 1 / 6.0), Level(0, 1) });
        for (var minutes = 0; minutes < 64 * 60; minutes++)
        {
            var (b, next) = (minutes / 60.0, (minutes + 1) / 60.0);
            Assert.True(AnalyticsService.Heuristic(0, next) <= AnalyticsService.Heuristic(0, b), $"a minute more to the due time reads riskier at {minutes}");
            Assert.True(AnalyticsService.Heuristic(0, b) - AnalyticsService.Heuristic(0, next) < 0.05, $"a step at {minutes} minutes");
            Assert.True(AnalyticsService.Heuristic(next, 64) >= AnalyticsService.Heuristic(b, 64), $"a minute more spent reads safer at {minutes}");
            Assert.Equal(AnalyticsService.Heuristic(0, 0), AnalyticsService.Heuristic(b, b));
        }
        foreach (var (e, b) in new[] { (0.0, 64.0), (32.0, 64.0), (40.0, 48.0), (60.0, 64.0) })
        {
            var share = 1 / (1 + Math.Exp(-8 * (e / b - 0.8)));
            Assert.True(Math.Abs(share - AnalyticsService.Heuristic(e, b)) < 0.01, $"{e} of {b}");
            Assert.Equal(AnalyticsService.Level(share, "heuristic"), Level(e, b));
        }
    }

    private static WorkSpan Span(int workingMinutes, int stillMinutes = 0) => new(TimeSpan.FromMinutes(workingMinutes), TimeSpan.FromMinutes(stillMinutes));

    /// <summary>
    /// The working clock of the default calendar (Saturday to Wednesday, 07:30–15:30): a span is the working time and how long
    /// the clock has stood still since it last ran — since the end of office hours, or since the task was opened outside them;
    /// at 07:30 sharp it has not run yet. The budget to a due time the clock runs at is any span of that working time; the
    /// instant a span is reached runs the clock forward, then stands still as long as the span did, until office hours resume.
    /// </summary>
    [Fact]
    public void BusinessCalendarSpansTellHowLongTheClockStoodStill()
    {
        var cal = BusinessCalendar.Default;
        var opened = Jalali.ToUtc(1405, 9, 11, 14, 0); // Wednesday 14:00
        Assert.Equal(Span(60), cal.Span(opened, Jalali.ToUtc(1405, 9, 11, 15, 0)));
        Assert.Equal(Span(90), cal.Span(opened, Jalali.ToUtc(1405, 9, 11, 15, 30)));
        Assert.Equal(Span(90, 270), cal.Span(opened, Jalali.ToUtc(1405, 9, 11, 20, 0)));
        Assert.Equal(Span(90, 3810), cal.Span(opened, Jalali.ToUtc(1405, 9, 14, 7, 0))); // Saturday 07:00: 63½ hours since 15:30 on Wednesday
        Assert.Equal(Span(90, 3840), cal.Span(opened, Jalali.ToUtc(1405, 9, 14, 7, 30)));
        Assert.Equal(Span(120), cal.Span(opened, Jalali.ToUtc(1405, 9, 14, 8, 0)));
        var thursday = Jalali.ToUtc(1405, 9, 12, 10, 50);
        Assert.Equal(Span(0, 10), cal.Span(thursday, thursday.AddMinutes(10)));
        Assert.Equal(default, cal.Span(thursday, thursday));
        var holiday = new BusinessCalendar([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0),
            [DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(1405, 9, 14)).Date)]);
        Assert.Equal(Span(90, 5250), holiday.Span(opened, Jalali.ToUtc(1405, 9, 15, 7, 0))); // Saturday a holiday: until Sunday 07:00

        Assert.Equal(Span(90, 3810), cal.Budget(opened, Jalali.ToUtc(1405, 9, 14, 7, 0)));
        Assert.Equal(new WorkSpan(TimeSpan.FromMinutes(90), TimeSpan.MaxValue), cal.Budget(opened, Jalali.ToUtc(1405, 9, 14, 7, 30)));
        Assert.Equal(new WorkSpan(TimeSpan.FromMinutes(240), TimeSpan.MaxValue), cal.Budget(opened, Jalali.ToUtc(1405, 9, 14, 10, 0)));
        Assert.Equal(Span(90), cal.Budget(opened, Jalali.ToUtc(1405, 9, 11, 15, 30)));

        var evening = Jalali.ToUtc(1405, 9, 11, 20, 0);
        var elapsed = cal.Span(opened, evening);
        Assert.Equal(Jalali.ToUtc(1405, 9, 11, 21, 0), cal.At(evening, elapsed, Span(90, 330)));
        Assert.Equal(Jalali.ToUtc(1405, 9, 14, 7, 30), cal.At(evening, elapsed, Span(90, 6000))); // stands still no longer than the clock does
        Assert.Equal(Jalali.ToUtc(1405, 9, 14, 8, 0), cal.At(evening, elapsed, Span(120)));
        Assert.Equal(evening, cal.At(evening, elapsed, Span(60)));
        Assert.Equal(evening, cal.At(evening, elapsed, elapsed));
        var afternoon = Jalali.ToUtc(1405, 9, 11, 15, 0);
        Assert.Equal(Jalali.ToUtc(1405, 9, 11, 17, 30), cal.At(afternoon, cal.Span(opened, afternoon), Span(90, 120)));
        Assert.Equal(Jalali.ToUtc(1405, 9, 11, 15, 10), cal.At(afternoon, cal.Span(opened, afternoon), Span(70, 120))); // the clock runs there
        foreach (var t in new[] { evening, Jalali.ToUtc(1405, 9, 11, 23, 59), Jalali.ToUtc(1405, 9, 12, 10, 0), Jalali.ToUtc(1405, 9, 14, 7, 0),
                     Jalali.ToUtc(1405, 9, 14, 7, 30), Jalali.ToUtc(1405, 9, 14, 7, 31), Jalali.ToUtc(1405, 9, 14, 15, 30), Jalali.ToUtc(1405, 9, 14, 16, 0) })
            Assert.Equal(t, cal.At(evening, elapsed, cal.Span(opened, t)));
    }

    /// <summary>
    /// The risk and the probable finish read a span the same way, whatever the time of the week: over random tasks (opened,
    /// asked about and due on a ten-minute grid that hits the edges of office hours, the weekend and a holiday) and random
    /// histories, a past step's span reaches an instant after the due time exactly when it is longer than the budget, and the
    /// probable finish is after the due time only when at least half the steps the task is compared with are late, so at a
    /// risk of at least one half, never a low one (round 6: a task due before office hours resume read "low risk" and
    /// "probable finish after the due time").
    /// </summary>
    [Fact]
    public void TheProbableFinishIsAfterTheDueTimeOnlyWhenMostComparedStepsAreLate()
    {
        var cal = new BusinessCalendar([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0),
            [DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(1405, 9, 14)).Date)]);
        var origin = Jalali.ToUtc(1405, 9, 1);
        DateTime Slot(int n) => origin.AddMinutes(10 * n);
        const int day = 6 * 24;
        var rnd = new Random(1405);
        int steps = 0, lateFinishes = 0, stillFinishes = 0;
        for (var n = 0; n < 3000; n++)
        {
            var opened = rnd.Next(0, 14 * day);
            var now = opened + rnd.Next(0, rnd.Next(2) == 0 ? day / 4 : 4 * day);
            var due = now + 1 + rnd.Next(0, rnd.Next(2) == 0 ? day / 2 : 5 * day);
            var elapsed = cal.Span(Slot(opened), Slot(now));
            var budget = cal.Budget(Slot(opened), Slot(due));
            var history = Enumerable.Range(0, rnd.Next(8, 25)).Select(_ =>
            {
                var c = rnd.Next(0, 21 * day);
                return cal.Span(Slot(c), Slot(c + rnd.Next(0, rnd.Next(2) == 0 ? day / 3 : 3 * day)));
            }).ToList();
            var compared = history.Where(x => x.CompareTo(elapsed) >= 0).ToList();
            foreach (var x in compared)
            {
                var reached = cal.At(Slot(now), elapsed, x);
                Assert.True(reached >= Slot(now), $"{x} reached before now");
                Assert.True(x.CompareTo(budget) > 0 == reached > Slot(due),
                    $"opened {Jalali.Format(Slot(opened), true)}, now {Jalali.Format(Slot(now), true)}, due {Jalali.Format(Slot(due), true)}: {x} reaches {Jalali.Format(reached, true)}, budget {budget}");
                steps++;
            }
            var (risk, expected, basis) = AnalyticsService.EstimateRisk(history, elapsed, budget);
            if (expected is not { } e) continue;
            var finish = cal.At(Slot(now), elapsed, e);
            if (e.Working == elapsed.Working) stillFinishes++;
            if (finish <= Slot(due)) continue;
            lateFinishes++;
            var late = compared.Count(x => x.CompareTo(budget) > 0);
            Assert.True(late * 2 >= compared.Count, $"{late} of {compared.Count} late, yet the probable finish {Jalali.Format(finish, true)} is after the due time {Jalali.Format(Slot(due), true)}");
            Assert.True(risk >= 0.5 && AnalyticsService.Level(risk, basis) != "low", $"risk {risk} ({late} of {compared.Count} late), yet the probable finish is after the due time");
        }
        Assert.True(steps > 10_000 && lateFinishes > 100 && stillFinishes > 50, $"{steps} steps, {lateFinishes} late finishes, {stillFinishes} finishes while the clock stands still");
    }

    /// <summary>
    /// A task due before office hours resume has its working budget spent; whether it will be late depends on when, in the
    /// stretch the clock stands still in, the past steps of that working time were done. Opened at 14:00 on Wednesday, it is
    /// 20:00 and it is due at 07:00 on Saturday: steps that took one and a half working hours done in office hours (at 09:00 on
    /// a Saturday, say) are no comparison — this one would be done by now — and those that took longer are late, so the risk
    /// is high; steps done at 21:00 after such working hours are not late, and it is probably done at 21:00 too.
    /// </summary>
    [Fact]
    public void ASpentBudgetIsReadByWhenInTheStretchPastStepsWereDone()
    {
        var cal = BusinessCalendar.Default;
        var opened = Jalali.ToUtc(1405, 9, 11, 14, 0);
        var now = Jalali.ToUtc(1405, 9, 11, 20, 0);
        var due = Jalali.ToUtc(1405, 9, 14, 7, 0);
        var (elapsed, budget) = (cal.Span(opened, now), cal.Budget(opened, due));
        Assert.Equal((Span(90, 270), Span(90, 3810)), (elapsed, budget));

        WorkSpan[] inOfficeHours = [.. Enumerable.Repeat(Span(90), 4), .. Enumerable.Repeat(Span(180), 6)];
        var (risk, expected, basis) = AnalyticsService.EstimateRisk(inOfficeHours, elapsed, budget);
        Assert.Equal(6.5 / 7, risk!.Value, 6);
        Assert.Equal("high", AnalyticsService.Level(risk, basis));
        Assert.True(cal.At(now, elapsed, expected!.Value) > due);

        WorkSpan[] inTheEvening = [.. Enumerable.Repeat(Span(90, 330), 7), .. Enumerable.Repeat(Span(180), 3)];
        (risk, expected, basis) = AnalyticsService.EstimateRisk(inTheEvening, elapsed, budget);
        Assert.Equal(3.5 / 11, risk!.Value, 6);
        Assert.Equal("medium", AnalyticsService.Level(risk, basis));
        Assert.Equal(Span(90, 330), expected);
        Assert.Equal(Jalali.ToUtc(1405, 9, 11, 21, 0), cal.At(now, elapsed, expected!.Value));

        // done at 21:00 after its working hours, but asked about at 22:00: those steps are no comparison any more
        (risk, expected, basis) = AnalyticsService.EstimateRisk(inTheEvening, cal.Span(opened, Jalali.ToUtc(1405, 9, 11, 22, 0)), budget);
        Assert.Equal(("high", Span(180)), (AnalyticsService.Level(risk, basis), expected!.Value));
        // and due at 20:30 that evening, the steps done at 21:00 are late
        (risk, _, _) = AnalyticsService.EstimateRisk(inTheEvening, elapsed, cal.Budget(opened, Jalali.ToUtc(1405, 9, 11, 20, 30)));
        Assert.Equal(10.5 / 11, risk!.Value, 6);
    }
}
