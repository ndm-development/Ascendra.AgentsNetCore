using Ascendra.Agents.Domain;
using Npgsql;

namespace Ascendra.Agents.Tests;

public sealed class PostgresAgentRestDayTests
{
    [PostgresFact]
    public async Task AssignmentChangeAndRemovalAreAuditedWithoutDeletingHistory()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");

        Assert.Null(await test.RestDayService.GetForAgentAsync("A"));

        var assigned = await test.RestDayService.SaveForManagementAsync(
            new AgentRestDayAssignment("A", AgentRestDay.Wednesday), "M");
        Assert.Equal(1, assigned.Revision);
        Assert.Equal(AgentRestDay.Wednesday, (await test.RestDayService.GetForAgentAsync("A"))!.Day);
        Assert.Equal(1, await test.CountAsync("crm_agent_rest_days"));
        Assert.Equal(1, await test.CountAsync("crm_agent_rest_days_history"));

        var changed = await test.RestDayService.SaveForManagementAsync(
            assigned with { Day = AgentRestDay.Friday }, "D");
        Assert.Equal(2, changed.Revision);
        Assert.Equal(AgentRestDay.Friday, (await test.RestDayService.GetForManagementAsync("M")).Single().Day);

        await test.RestDayService.RemoveForManagementAsync("A", changed.Revision, "M");
        Assert.Null(await test.RestDayService.GetForAgentAsync("A"));
        Assert.Equal(0, await test.CountAsync("crm_agent_rest_days"));
        Assert.Equal(3, await test.CountAsync("crm_agent_rest_days_history"));

        await using var connection = await test.Database.OpenConnectionAsync();
        await using var history = new NpgsqlCommand("""
            SELECT action, recorded_by, previous_data ->> 'Day', new_data ->> 'Day'
            FROM crm_agent_rest_days_history
            ORDER BY id;
            """, connection);
        await using var reader = await history.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Asignación", reader.GetString(0)); Assert.Equal("M", reader.GetString(1)); Assert.True(reader.IsDBNull(2)); Assert.Equal("3", reader.GetString(3));
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Cambio de descanso", reader.GetString(0)); Assert.Equal("D", reader.GetString(1)); Assert.Equal("3", reader.GetString(2)); Assert.Equal("5", reader.GetString(3));
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Retiro", reader.GetString(0)); Assert.Equal("M", reader.GetString(1)); Assert.Equal("5", reader.GetString(2)); Assert.True(reader.IsDBNull(3));
        Assert.False(await reader.ReadAsync());
    }

    [PostgresFact]
    public async Task PermissionsActiveStatusAndRevisionAreVerifiedInTheWriteTransaction()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.RestDayService.SaveForManagementAsync(
            new AgentRestDayAssignment("A", AgentRestDay.Monday), "A"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.RestDayService.SaveForManagementAsync(
            new AgentRestDayAssignment("I", AgentRestDay.Monday), "M"));

        var assigned = await test.RestDayService.SaveForManagementAsync(
            new AgentRestDayAssignment("A", AgentRestDay.Monday), "M");
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.RestDayService.SaveForManagementAsync(
            assigned with { Day = AgentRestDay.Tuesday, Revision = 0 }, "M"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.RestDayService.RemoveForManagementAsync("A", assigned.Revision + 1, "M"));
        Assert.Equal(1, await test.CountAsync("crm_agent_rest_days"));
        Assert.Equal(1, await test.CountAsync("crm_agent_rest_days_history"));
    }
}
