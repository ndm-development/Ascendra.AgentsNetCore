using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Services;

namespace Ascendra.Agents.Tests;

public sealed class DashboardQueriesTests
{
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

    private static PaymentRecord Payment(string clientId, DateOnly receivedOn, int week, decimal recovery) => new(
        "Agente de prueba", "agent-1", receivedOn, "Producto", string.Empty, recovery, week,
        clientId, "Cliente de prueba", "Lunes", string.Empty, string.Empty, string.Empty, string.Empty);
}
