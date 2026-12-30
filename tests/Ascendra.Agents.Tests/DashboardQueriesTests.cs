using System.Text.Json;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Services;

namespace Ascendra.Agents.Tests;

public sealed class DashboardQueriesTests
{
    [Fact]
    public void WeeklyTotalsSumVisibleAgentsAcrossNonConsecutiveWeeks()
    {
        int[] weeks = [40, 43, 46];
        CollectionWeeklyMatrixRow[] rows = [
            new("A", "Ana", "A", true, weeks, [100m, 0m, 50.50m]),
            new("B", "Beto", "B", false, weeks, [40m, 0m, 10m])
        ];
        Assert.Equal(new decimal[] { 140m, 0m, 60.50m }, DashboardQueries.CollectionWeeklyTotals(rows, 3));
        Assert.Equal(rows[0].Values, DashboardQueries.CollectionWeeklyTotals([rows[0]], 3));
        Assert.Equal(new decimal[3], DashboardQueries.CollectionWeeklyTotals([], 3));
    }

    [Fact]
    public void PaymentHistoryExport_IncludesAllWeeksAndExcludesZeroRecovery()
    {
        var scope = new ScopedOperations(
        [
            Payment("cliente-uno", new DateOnly(2026, 11, 24), 48, 100m),
            Payment("cliente-uno", new DateOnly(2026, 12, 1), 49, 200m),
            Payment("cliente-uno", new DateOnly(2026, 12, 2), 49, 0m),
        ], [], [], [48, 49]);

        var payments = DashboardQueries.PaymentHistoryExport(scope);

        Assert.Collection(payments,
            payment =>
            {
                Assert.Equal(48, payment.Week);
                Assert.Equal(100m, payment.Recovery);
            },
            payment =>
            {
                Assert.Equal(49, payment.Week);
                Assert.Equal(200m, payment.Recovery);
            });
    }

    [Fact]
    public void PersonalRecovery_UsesWeeklyAmountsForProgressAndHorizontalLabels()
    {
        var queries = new DashboardQueries(null!, new DashboardSession());
        var scope = new ScopedOperations(
        [
            Payment("a", new DateOnly(2026, 12, 28), 53, 7378m),
            Payment("b", new DateOnly(2026, 12, 29), 53, 2502m),
            Payment("c", new DateOnly(2026, 12, 22), 52, 12000m)
        ], [], [], [52, 53]);

        var pulse = queries.WeeklyPulse(scope, 53);
        var series = JsonSerializer.SerializeToElement(queries.DailyRecoveryChart(scope, 53, true).Data)[0];

        Assert.Equal(.494, pulse.Progress, 4);
        Assert.Equal(0, series.GetProperty("textangle").GetInt32());
        Assert.Equal(pulse.Recovery, series.GetProperty("y").EnumerateArray().Sum(value => value.GetDecimal()));
    }

    [Fact]
    public void PersonalPromises_KeepSingleCountsHorizontalAndUseOnlyEligibleRecordsForCompliance()
    {
        var queries = new DashboardQueries(null!, new DashboardSession());
        var date = new DateOnly(2026, 12, 28);
        PromiseRecord[] promises = [
            Promise("a", date, 100m, "Activa"),
            Promise("b", date, 100m, "Incumplida"),
            Promise("c", date, 100m, "Duplicada")
        ];

        var summary = queries.PersonalPromiseSummary(promises, 53);
        var series = JsonSerializer.SerializeToElement(queries.PromiseStatusChart(promises, 53).Data);

        Assert.Equal(.5m, summary.Rate);
        Assert.Contains("una promesa sin pago", summary.Focus);
        Assert.All(series.EnumerateArray(), trace => Assert.Equal(0, trace.GetProperty("textangle").GetInt32()));
        var paid = series.EnumerateArray().Single(trace => trace.GetProperty("name").GetString() == "Pagada");
        Assert.Equal("1", paid.GetProperty("text")[0].GetString());
        Assert.Equal("", paid.GetProperty("text")[1].GetString());
    }

    [Fact]
    public void DailyProjection_UsesSameDayMedianAndResolvedPromiseRate()
    {
        var payments = new[]
        {
            Payment("cliente-uno", new DateOnly(2026, 3, 3), 10, 100m),
            Payment("cliente-uno", new DateOnly(2026, 3, 10), 11, 200m),
            Payment("cliente-uno", new DateOnly(2026, 3, 17), 12, 300m),
            Payment("cliente-uno", new DateOnly(2026, 3, 24), 13, 400m),
            Payment("cliente-uno", new DateOnly(2026, 3, 31), 14, 0m),
        };
        var promises = new[]
        {
            Promise("p10", new DateOnly(2026, 3, 3), 100m, "Activa"),
            Promise("p11", new DateOnly(2026, 3, 10), 100m, "Activa"),
            Promise("p12", new DateOnly(2026, 3, 17), 100m, "Incumplida"),
            Promise("p13", new DateOnly(2026, 3, 24), 100m, "Vigente"),
            Promise("p14", new DateOnly(2026, 3, 31), 250m, "Vigente"),
        };
        var scope = new ScopedOperations(payments, promises, [], [10, 11, 12, 13, 14]);
        var queries = new DashboardQueries(null!, new DashboardSession());

        var result = queries.DailyProjection(scope, new DateOnly(2026, 3, 31), [10, 11, 12, 13], "initial", 4);

        Assert.Equal(250m, result.Context.HistoricalCollectionMedian);
        Assert.Equal(100m, result.Context.HistoricalPromisedMedian);
        Assert.Equal(250m, result.Context.TargetAmount);
        Assert.NotNull(result.Context.FailureRate);
        Assert.Equal(2d / 3d, 1d - result.Context.FailureRate!.Value, 6);
        Assert.Equal(350m, Math.Round(result.Context.BaseProjection, 2));
        Assert.Equal(350m, Math.Round(result.Context.Projection, 2));
        Assert.Equal(4, result.Context.SelectedWeeks.Count);
    }

    private static PromiseRecord Promise(string id, DateOnly date, decimal initialAmount, string status) => new(
        id, "cliente-uno", "Cliente de prueba", string.Empty, "Agente de prueba", "agent-1", date,
        initialAmount, 0m, "Tipo", 1, date, status);

    private static PaymentRecord Payment(string clientId, DateOnly receivedOn, int week, decimal recovery) => new(
        "Agente de prueba", "agent-1", receivedOn, "Producto", string.Empty, recovery, week,
        clientId, "Cliente de prueba", DashboardQueries.DayName(receivedOn), string.Empty, string.Empty, string.Empty, string.Empty);
}
