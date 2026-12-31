using System.Security.Claims;
using Ascendra.Agents.Domain;
using Ascendra.Agents.Infrastructure;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Npgsql;

namespace Ascendra.Agents.Tests;

public sealed class AppearanceTests
{
    private static async Task<AppearancePreferences> SignInAsync(PostgresAgentAppearanceRepository repository,
        Browser browser, string actor = "A", string username = "agente", bool postgres = true)
    {
        var preferences = new AppearancePreferences(repository,
            Options.Create(new AgentDirectoryOptions { UsePostgres = postgres }), browser,
            NullLogger<AppearancePreferences>.Instance);
        await preferences.LoadAsync(new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(AgentClaimTypes.AgentId, actor), new Claim(ClaimTypes.NameIdentifier, username)
        ], "Test")));
        await preferences.RestoreBrowserAsync();
        return preferences;
    }

    [PostgresFact]
    public async Task FirstBrowserImportsOnceAndOtherDevicesRespectTheAccountAcrossUsernameChanges()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        var repository = new PostgresAgentAppearanceRepository(test.Database);
        var original = new Browser("Pink");
        var first = await SignInAsync(repository, original);
        Assert.Equal(AppearanceMode.Pink, first.Mode);
        Assert.Equal(new AgentAppearance(AppearanceMode.Pink, 1), first.Saved);
        var other = new Browser("Aurora");
        var second = await SignInAsync(repository, other);
        Assert.Equal("Pink", other.Local);
        await second.SelectAsync(AppearanceMode.Dark);
        Assert.Equal("Dark", other.Local);
        Assert.Equal(AppearanceMode.Dark, (await SignInAsync(repository, original)).Mode);

        var agent = (await test.Service.GetAsync()).Directory.Single(a => a.Id == "A");
        await test.Service.SaveAsync(agent with { Username = "nuevo" }, "M", agent.Revision);
        Assert.Equal(AppearanceMode.Dark, (await SignInAsync(repository, new Browser(), username: "nuevo")).Mode);
        Assert.Null(await repository.ReadOwnAsync("S"));
        var all = await repository.ReadForManagementAsync("M");
        Assert.Equal(new AgentAppearance(AppearanceMode.Dark, 2), Assert.Single(all).Value);
        await using var connection = await test.Database.OpenConnectionAsync();
        await using var query = new NpgsqlCommand("SELECT updated_by FROM crm_agent_appearance WHERE agent_id='A'", connection);
        Assert.Equal("A", await query.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task ManagementCanChooseAllModesWithoutChangingDirectoryOrOverwritingConcurrentPreferences()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        var repository = new PostgresAgentAppearanceRepository(test.Database);
        var snapshot = await test.Service.GetAsync();
        var agent = snapshot.Directory.Single(a => a.Id == "A");
        Assert.Empty(await repository.ReadForManagementAsync("M"));
        var revision = 0L;
        foreach (var mode in Enum.GetValues<AppearanceMode>())
        {
            var saved = await test.Service.SaveAsync(agent, "M", agent.Revision, new AgentAppearance(mode, revision));
            Assert.Equal(agent, saved);
            var preferences = await repository.ReadForManagementAsync("D");
            Assert.Equal(new AgentAppearance(mode, ++revision), preferences["A"]);
        }
        Assert.Equal(snapshot.Version, (await test.Service.GetAsync()).Version);
        Assert.Equal(5, await test.CountAsync("crm_agent_directory_history"));
        var stale = new AgentAppearance(AppearanceMode.Light, revision);
        await repository.SaveOwnAsync("A", AppearanceMode.Pink);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.Service.SaveAsync(agent with { DisplayAlias = "Otra" }, "M", agent.Revision, stale));
        Assert.Equal(snapshot.Version, (await test.Service.GetAsync()).Version);
        var changed = await test.Service.SaveAsync(agent with { DisplayAlias = "Otro" }, "D", agent.Revision,
            new AgentAppearance(AppearanceMode.Ambar, revision + 1));
        Assert.Equal("Otro", changed.DisplayAlias);
        Assert.Equal(AppearanceMode.Ambar, (await SignInAsync(repository, new Browser("Dark"))).Mode);
        await using var connection = await test.Database.OpenConnectionAsync();
        await using var query = new NpgsqlCommand("SELECT updated_by FROM crm_agent_appearance WHERE agent_id='A'", connection);
        Assert.Equal("D", await query.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task BrowserDisconnectAfterSelectionDoesNotLoseTheSavedPreference()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        var repository = new PostgresAgentAppearanceRepository(test.Database);
        var browser = new Browser();
        var preferences = await SignInAsync(repository, browser);
        Assert.Null(preferences.Saved);
        browser.Disconnected = true;
        await preferences.SelectAsync(AppearanceMode.Aurora);
        Assert.Null(preferences.Warning);
        Assert.False(preferences.Busy);
        Assert.Equal(AppearanceMode.Aurora, (await SignInAsync(repository, new Browser())).Mode);
    }

    [PostgresFact]
    public async Task NewAccountAndPreferenceAreAtomicAndBrowserImportsCannotOverwriteAnExistingChoice()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        var repository = new PostgresAgentAppearanceRepository(test.Database);
        var person = DirectoryRulesTests.Person("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.Service.SaveAsync(person, "M", 0, new AgentAppearance((AppearanceMode)200, 0)));
        Assert.DoesNotContain((await test.Service.GetAsync()).Directory, row => row.Id == "N");
        var created = await test.Service.SaveAsync(person, "M", 0, new AgentAppearance(AppearanceMode.Light, 0));
        var imported = await repository.SaveOwnAsync(created.Id, AppearanceMode.Pink, onlyIfMissing: true);
        Assert.Equal(new AgentAppearance(AppearanceMode.Light, 1), imported);
        var initial = await Task.WhenAll(
            repository.SaveOwnAsync("A", AppearanceMode.Dark, onlyIfMissing: true),
            repository.SaveOwnAsync("a", AppearanceMode.Oceano, onlyIfMissing: true));
        Assert.Equal(initial[0], initial[1]);
        Assert.Equal(1, initial[0].Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.Service.SaveAsync(created, "M", created.Revision, new AgentAppearance(AppearanceMode.Dark, 0)));
    }

    [PostgresFact]
    public async Task NonManagersCannotManageThemesAndInactiveAccountsCannotWrite()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        var repository = new PostgresAgentAppearanceRepository(test.Database);
        var agent = (await test.Service.GetAsync()).Directory.Single(a => a.Id == "A");
        foreach (var actor in new[] { "S", "A", "I", "missing" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => repository.ReadForManagementAsync(actor));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                test.Service.SaveAsync(agent, actor, agent.Revision, new AgentAppearance(AppearanceMode.Pink, 0)));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveOwnAsync("I", AppearanceMode.Dark));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveOwnAsync("A", (AppearanceMode)100));
        Assert.Empty(await repository.ReadForManagementAsync("M"));
    }

    [Fact]
    public async Task LocalOnlyModeIgnoresUnknownValuesAndSupportsAllEightChoices()
    {
        Assert.Equal(Enum.GetValues<AppearanceMode>(), AppearanceOption.All.Select(o => o.Mode));
        var browser = new Browser("999");
        var prefs = await SignInAsync(null!, browser, postgres: false);
        Assert.Equal(AppearanceMode.Light, prefs.Mode);
        foreach (var option in AppearanceOption.All)
        {
            await prefs.SelectAsync(option.Mode);
            Assert.Equal(option.Mode.ToString(), browser.Local);
            Assert.Equal(option.Mode, (await SignInAsync(null!, browser, postgres: false)).Mode);
        }
    }

    private sealed class Browser(string? local = null) : IJSRuntime
    {
        public bool Disconnected { get; set; }
        public string? Local { get; private set; } = local;
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (Disconnected) throw new JSDisconnectedException("Sin conexión");
            if (identifier == "ascendraAppearance.load") return ValueTask.FromResult((T)(object)Local!);
            Assert.Equal("ascendraAppearance.save", identifier);
            Local = (string)args![1]!;
            return ValueTask.FromResult(default(T)!);
        }
    }
}
