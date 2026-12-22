using Ascendra.Agents.Infrastructure;
using System.Security.Claims;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Components.Pages;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ascendra.Agents.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ascendra.Agents.Tests;

public class PromiseDistributionTests
{
    [Theory]
    [InlineData(1, 3)]
    [InlineData(12, 3)]
    [InlineData(17, 4)]
    [InlineData(10, 1)]
    public void PlanBalancesCountsAndReproducesPreview(int count, int agents)
    {
        var source = new TransferSource(DirectoryRulesTests.Person("I", active: false).ToUser(),
            Enumerable.Range(1, count).Select(i => new TransferPromise(i, $"C{i}", new DateOnly(2026, 1, 1),
                i % 2 == 0, "1")).ToArray());
        var targets = Enumerable.Range(1, agents).Select(i => DirectoryRulesTests.Person($"A{i}").ToUser()).ToArray();
        var plan = PromiseRegistrationService.PlanDistribution(source, targets);
        Assert.Equal(count, plan.Select(p => p.Promise.Id).Distinct().Count());
        Assert.Equal(plan, PromiseRegistrationService.PlanDistribution(source, targets.Reverse()));
        var loads = targets.Select(a => plan.Count(p => p.Recipient == a)).ToArray();
        Assert.InRange(loads.Max() - loads.Min(), 0, 1);
        Assert.Throws<InvalidOperationException>(() => PromiseRegistrationService.PlanDistribution(source, []));
        Assert.Throws<InvalidOperationException>(() => PromiseRegistrationService.PlanDistribution(source, [targets[0], targets[0]]));
    }

    [PostgresFact]
    public async Task OnlyManagerCanDistributeEligiblePromisesExactlyOnce()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync([..TestDatabase.Roster, DirectoryRulesTests.Person("B"),
            DirectoryRulesTests.Person("F","Floor Support"), DirectoryRulesTests.Person("X",active:false)], "distribution");
        using var host = new DirectoryTestHost(test.Service, true);
        var service = new PromiseRegistrationService(host.Snapshots, test.Database, test.Service,
            host.DirectoryOptions, host.ProcessingOptions, new PromiseOperationalRecalculationScheduler(
                host.ProcessingOptions, NullLogger<PromiseOperationalRecalculationScheduler>.Instance),
            NullLogger<PromiseRegistrationService>.Instance);
        var manager = DirectoryRulesTests.Person("M", "Gerente").ToUser();
        await using var db = await test.Database.OpenConnectionAsync();
        var monday = (await service.GetDistributionAsync(manager)).Monday;
        await using var seed = new NpgsqlCommand("""
            INSERT INTO promesas (cliente_unico,numero_cliente,fecha_promesa,numero_semanas,fecha_creacion,usu_alta,estatus,monto_inicial)
            SELECT 'c'||n,'5555555555',@monday+offset_days,1,now(),owner,status,100 FROM (VALUES
                (1,0,'I','Incumplida'),(2,6,'I','Incumplida'),(3,8,'I','Esperando pago'),
                (4,0,'I','Pendiente de pago'),(5,3,'I','Vigente'),(6,-1,'I','Incumplida'),
                (7,7,'I','Incumplida'),(8,1,'I','Activa'),(9,2,'I','Duplicada'),
                (10,0,'I','Robada'),(11,0,'A','Vigente'),(12,0,'X','Pendiente de pago')
            ) AS t(n,offset_days,owner,status);
            INSERT INTO crm_proceso_ejecuciones(id_ejecucion,huella_fuentes,version_reglas)
                VALUES (@run,'test','test');
            INSERT INTO crm_proceso_actual(id_ejecucion) VALUES (@run);
            INSERT INTO crm_proceso_promesas(id_ejecucion,id_promesa_base,estatus)
                SELECT @run,id_promesa,'Activa' FROM promesas WHERE cliente_unico='c12';
            """, db);
        seed.Parameters.AddWithValue("monday", monday);
        seed.Parameters.AddWithValue("run", Guid.NewGuid());
        await seed.ExecuteNonQueryAsync();
        var session = new DashboardSession();
        session.Apply(new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Role, "Gerente"),
            new Claim(AgentClaimTypes.AgentId, "M")
        }, "test")));
        await using var provider = new ServiceCollection().AddLogging()
            .AddSingleton(session).AddSingleton(service).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<PromiseDistributionPanel>()).ToHtmlString());
        Assert.Contains("value=\"I\"", html);
        Assert.DoesNotContain("value=\"X\"", html);
        Assert.Equal(2, html.Split("type=\"checkbox\"").Length - 1);
        Assert.DoesNotContain("Confirmar reparto", html);

        var data = await service.GetDistributionAsync(manager);
        var source = Assert.Single(data.Sources);
        Assert.Equal("I", source.Agent.Id);
        Assert.Equal(5, source.Items.Length);
        Assert.Equal(2, source.Items.Count(p => p.Failed));
        Assert.Equal(2, data.Targets.Length);
        foreach (var actor in (await test.Service.GetAsync()).Users.Where(a => !a.IsManager).Append(manager with { Id = "D" }))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetDistributionAsync(actor));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RedistributeAsync(actor, monday, source, data.Targets));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RedistributeAsync(manager, monday, source, [manager]));
        await using var edit = new NpgsqlCommand("UPDATE promesas SET monto_inicial=90 WHERE cliente_unico='c1'", db);
        await edit.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RedistributeAsync(manager, monday, source, data.Targets));
        var current = Assert.Single((await service.GetDistributionAsync(manager)).Sources);
        var totals = await service.RedistributeAsync(manager, monday, current, data.Targets);
        Assert.Equal(3, totals.Single(t => t.Id == "A").Count);
        Assert.Equal(2, totals.Single(t => t.Id == "B").Count);
        var accounts = new PostgresAssignmentRepository(test.Database);
        var received = await accounts.ReadForAgentAsync("A");
        Assert.Equal(3, received.Count);
        Assert.Equal(2, (await accounts.ReadForAgentAsync("B")).Count);
        Assert.Empty(await accounts.ReadForAgentAsync("I"));
        Assert.All(received, account =>
        {
            Assert.True(account.IsPromiseAnchored);
            var at = account.RedistributedAt!.Value;
            Assert.True(account.IsRecentlyRedistributed(at));
            Assert.True(account.IsRecentlyRedistributed(at.AddHours(72).AddTicks(-1)));
            Assert.False(account.IsRecentlyRedistributed(at.AddHours(72)));
        });
        await using var manual = new NpgsqlCommand("""
            INSERT INTO crm_assignment_accounts (cliente_unico,producto_grupo,dique_grupo,agente_id,updated_by)
            VALUES (@client,'P','D','A','M'), ('manual','P','D','A','M')
            """, db);
        manual.Parameters.AddWithValue("client", received[0].ClientId);
        await manual.ExecuteNonQueryAsync();
        var combined = await accounts.ReadForAgentAsync("A");
        Assert.Equal(4, combined.Count);
        Assert.Null(Assert.Single(combined, a => a.ClientId == "manual").RedistributedAt);
        Assert.True(Assert.Single(combined, a => a.ClientId == received[0].ClientId)
            .IsRecentlyRedistributed(DateTimeOffset.UtcNow));
        await using var expire = new NpgsqlCommand("""
            UPDATE promesas_historial SET registrado_en=now()-interval '73 hours'
            WHERE accion='Reparto de promesas' AND datos_nuevos->>'cliente_unico'='c4'
            """, db);
        Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        var older = Assert.Single(await accounts.ReadForAgentAsync("A"), a => a.ClientId == "c4");
        Assert.True(older.IsPromiseAnchored);
        Assert.False(older.IsRecentlyRedistributed(DateTimeOffset.UtcNow));
        var parameters = Microsoft.AspNetCore.Components.ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(PromiseReceipt.Totals)] = totals });
        var summary = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<PromiseReceipt>(parameters)).ToHtmlString());
        Assert.Contains("5 promesas", summary);
        Assert.Contains(">3</b>", summary);
        Assert.Contains(">2</b>", summary);
        Assert.DoesNotContain("Reparto confirmado", html);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RedistributeAsync(manager, monday, current, data.Targets));
        Assert.Empty((await service.GetDistributionAsync(manager)).Sources);
        await using var check = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE p.usu_alta='A'),count(*) FILTER (WHERE p.usu_alta='B'),
                bool_and(h.datos_nuevos->>'gerente_id'='M' AND h.accion='Reparto de promesas'
                AND h.datos_anteriores->>'usu_alta'='I' AND h.datos_nuevos->>'usu_alta'=p.usu_alta
                AND h.datos_anteriores->>'monto_inicial'=p.monto_inicial::text
                AND h.datos_anteriores->>'estatus'=p.estatus)
            FROM promesas_historial h JOIN promesas p USING(id_promesa)
            """, db);
        await using var reader = await check.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(5, reader.GetInt64(0));
        Assert.Equal(3, reader.GetInt64(1));
        Assert.Equal(2, reader.GetInt64(2));
        Assert.True(reader.GetBoolean(3));
    }
}
