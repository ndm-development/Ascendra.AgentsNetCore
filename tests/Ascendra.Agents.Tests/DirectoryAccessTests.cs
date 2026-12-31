using System.Security.Claims;
using Ascendra.Agents.Application;
using Ascendra.Agents.Domain;
using Ascendra.Agents.Infrastructure;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ascendra.Agents.Tests;

public sealed class DirectoryAccessTests
{
    [PostgresFact]
    public async Task DatabaseBootstrapAndRefreshDoNotDependOnHeadcountAfterImport()
    {
        await using var test = await TestDatabase.CreateAsync();
        using var host = new DirectoryTestHost(test.Service, postgres: true);
        var roster = TestDatabase.Roster.Where(person => person.Id is "M" or "I").ToArray();
        var source = new StaticHeadcountDirectorySource(new HeadcountImport(roster, "headcount-current", []));
        var bootstrap = new AgentDirectoryBootstrapService(test.Repository, test.Service, source,
            host.DirectoryOptions, NullLogger<AgentDirectoryBootstrapService>.Instance);
        await bootstrap.StartAsync(default);
        await bootstrap.StartAsync(default);
        await host.Snapshots.RefreshAsync();
        Assert.True(host.Snapshots.Health.IsReady);
        Assert.Single(host.Snapshots.Current.Users);
        Assert.Equal(2, host.Snapshots.Current.AgentDirectory.Count);
        var version = host.Snapshots.Current.Version;
        var notifications = 0;
        host.Snapshots.Changed += () => notifications++;
        var manager = (await test.Service.GetAsync()).Directory.Single(row => row.Id == "M");
        await test.Service.SaveAsync(manager with { FirstName = "Nombre actualizado" }, "M", manager.Revision);
        await host.Snapshots.RefreshAsync();
        Assert.NotEqual(version, host.Snapshots.Current.Version);
        Assert.StartsWith("Nombre actualizado", Assert.Single(host.Snapshots.Current.Users).DisplayName);
        Assert.Equal(1, notifications);
        Assert.Equal(1, await test.CountAsync("crm_agent_directory_imports"));
        Assert.Equal(1, source.Reads);
    }

    [PostgresFact]
    public async Task PostgresHeadcountSourceReadsTheCurrentImportedLot()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var dataSource = NpgsqlDataSource.Create(test.ConnectionString);
        var columns = new[] { "id", "nombre", "a_paterno", "a_materno", "nombre_visible", "usuario", "estado", "rol" }
            .Select(name => new ImportColumn(name, name, ImportValueType.Text)).ToArray();
        var batch = new DataImportBatch("headcount_fuente", "headcount_fuente", "headcount.xlsx", "Hoja1", "headcount-db",
            columns, [new ImportRow(2, ["M", "María", "Pérez", "López", "M. Pérez", "MPEREZ", "Activo", "Gerente"])]);
        await new PostgresOperationalImportRepository(dataSource).ImportAsync(batch);

        var import = await new PostgresHeadcountDirectorySource(test.Database).ReadAsync();

        var manager = Assert.Single(import.Directory);
        Assert.Equal("M", manager.Id);
        Assert.Equal("mperez", manager.Username);
        Assert.Equal("Gerente", manager.Role);
        Assert.Equal("headcount-db", import.Fingerprint);
    }

    [PostgresFact]
    public async Task LoginAndSessionsUseFreshDatabaseIdentityWithoutSnapshotRefresh()
    {
        await using var test = await TestDatabase.CreateAsync();
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "source");
        using var host = new DirectoryTestHost(test.Service, postgres: true, database: test.Database);
        await host.Snapshots.RefreshAsync();
        var user = await host.Authenticator.AuthenticateAsync(" M ", "test-only");
        Assert.NotNull(user);
        Assert.Null(await host.Authenticator.AuthenticateAsync("m", "incorrect"));
        Assert.Null(await host.Authenticator.AuthenticateAsync("i", "test-only"));
        var session = Principal("M", "m", "Gerente");
        ((ClaimsIdentity)session.Identity!).AddClaim(new Claim(AgentClaimTypes.SessionId,
            await host.Authenticator.StartSessionAsync(user)));
        Assert.True(await host.Authenticator.IsSessionCurrentAsync(session));
        Assert.False(await host.Authenticator.IsSessionCurrentAsync(Principal("A", "m", "Gerente")));
        var manager = (await test.Service.GetAsync()).Directory.Single(row => row.Id == "M");
        manager = await test.Service.SaveAsync(manager with { Role = "Agente" }, "D", 1);
        Assert.False(await host.Authenticator.IsSessionCurrentAsync(session));
        Assert.Equal("Agente", (await host.Authenticator.AuthenticateAsync("m", "test-only"))!.Role);
        Assert.Equal("Gerente", host.Snapshots.Current.Users.Single(row => row.Id == "M").Role);
        var promises = new PromiseRegistrationService(host.Snapshots, test.Database, test.Service,
            host.DirectoryOptions, host.ProcessingOptions,
            new PromiseOperationalRecalculationScheduler(host.ProcessingOptions,
                NullLogger<PromiseOperationalRecalculationScheduler>.Instance),
            NullLogger<PromiseRegistrationService>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => promises.DeleteAsync(1,
            DirectoryRulesTests.Person("M", "Gerente").ToUser()));
        await test.Service.SaveAsync(manager with { IsActive = false }, "D", manager.Revision);
        Assert.Null(await host.Authenticator.AuthenticateAsync("m", "test-only"));
        Assert.False(await host.Authenticator.IsSessionCurrentAsync(Principal("M", "m", "Agente")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Service.RequireActiveAsync("M"));
    }

    [Fact]
    public async Task LegacyModeDoesNotReadDatabaseDirectory()
    {
        var repository = new SwitchableDirectoryRepository { Fail = true };
        var service = new AgentDirectoryService(repository);
        using var host = new DirectoryTestHost(service, postgres: false);
        var paths = new OperationalDataPaths(host.DataOptions, host.Environment);
        DirectoryRulesTests.WriteWorkbook(paths.Input("headcount.xlsx"));
        var bootstrap = new AgentDirectoryBootstrapService(repository, service,
            new StaticHeadcountDirectorySource(new HeadcountImport(TestDatabase.Roster, "unused", [])),
            host.DirectoryOptions, NullLogger<AgentDirectoryBootstrapService>.Instance);
        await bootstrap.StartAsync(default);
        await host.Snapshots.RefreshAsync();
        Assert.True(host.Snapshots.Health.IsReady);
        Assert.NotNull(await host.Authenticator.AuthenticateAsync("m", "test-only"));
        Assert.True(await host.Authenticator.IsSessionCurrentAsync(Principal("M", "m", "Gerente")));
        Assert.Equal(0, repository.Reads);
    }

    [Fact]
    public async Task DatabaseFailureCannotAuthenticateFromOldSnapshotOrExcel()
    {
        var repository = new SwitchableDirectoryRepository();
        using var host = new DirectoryTestHost(new(repository), postgres: true);
        DirectoryRulesTests.WriteWorkbook(Path.Combine(host.Environment.ContentRootPath, "headcount.xlsx"));
        await host.Snapshots.RefreshAsync();
        Assert.True(host.Snapshots.Health.IsReady);
        repository.Fail = true;
        await host.Snapshots.RefreshAsync();
        Assert.False(host.Snapshots.Health.IsReady);
        Assert.NotEmpty(host.Snapshots.Current.Users);
        await Assert.ThrowsAsync<TimeoutException>(() => host.Authenticator.AuthenticateAsync("m", "test-only"));
        await Assert.ThrowsAsync<TimeoutException>(() => host.Authenticator.IsSessionCurrentAsync(Principal("M", "m", "Gerente")));
        repository.Fail = false;
        await host.Snapshots.RefreshAsync();
        Assert.True(host.Snapshots.Health.IsReady);
    }

    private static ClaimsPrincipal Principal(string id, string username, string role) => new(new ClaimsIdentity(
        [new(AgentClaimTypes.AgentId, id), new(ClaimTypes.NameIdentifier, username), new(ClaimTypes.Role, role)], "test"));

    private sealed class SwitchableDirectoryRepository : IAgentDirectoryRepository
    {
        public bool Fail { get; set; }
        public int Reads { get; private set; }
        public Task<IReadOnlyList<AgentDirectoryRecord>> ReadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Fail) throw new TimeoutException("Synthetic database outage.");
            return Task.FromResult(TestDatabase.Roster);
        }
        public Task<bool> SeedIfEmptyAsync(IReadOnlyList<AgentDirectoryRecord> directory, string fingerprint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentDirectoryRecord> SaveAsync(AgentDirectoryRecord agent, string editorId, long expectedRevision, AgentAppearance? appearance = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StaticHeadcountDirectorySource(HeadcountImport import) : IHeadcountDirectorySource
    {
        public int Reads { get; private set; }

        public Task<HeadcountImport> ReadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(import);
        }
    }
}

internal sealed class DirectoryTestHost : IDisposable
{
    private readonly string _credentialsVariable = $"ASCENDRA_TEST_CREDENTIALS_{Guid.NewGuid():N}";
    public TestEnvironment Environment { get; }
    public StaticOptions<AgentDataOptions> DataOptions { get; }
    public IOptions<AgentDirectoryOptions> DirectoryOptions { get; }
    public IOptions<OperationalProcessingOptions> ProcessingOptions { get; }
    public ExcelSnapshotStore Snapshots { get; }
    public AgentAuthenticator Authenticator { get; }

    public DirectoryTestHost(AgentDirectoryService service, bool postgres, PostgresDatabase? database = null)
    {
        Environment = new TestEnvironment { ContentRootPath = Path.Combine(Path.GetTempPath(), $"ascendra-directory-{Guid.NewGuid():N}") };
        Directory.CreateDirectory(Environment.ContentRootPath);
        DataOptions = new(new() { InputPath = Environment.ContentRootPath, GeneratedPath = Environment.ContentRootPath });
        DirectoryOptions = Options.Create(new AgentDirectoryOptions { UsePostgres = postgres });
        ProcessingOptions = Options.Create(new OperationalProcessingOptions());
        Snapshots = new(DataOptions, Environment, service, DirectoryOptions, ProcessingOptions,
            new OperationalProcessingService(new EmptyOperationalProcessingRepository()), NullLogger<ExcelSnapshotStore>.Instance);
        System.Environment.SetEnvironmentVariable(_credentialsVariable, "{\"m\":\"test-only\",\"i\":\"test-only\"}");
        Authenticator = new(Snapshots, service, DirectoryOptions,
            new StaticOptions<SecurityOptions>(new() { CredentialsEnvironmentVariable = _credentialsVariable }),
            Environment, NullLogger<AgentAuthenticator>.Instance, database: database);
    }

    public void Dispose()
    {
        System.Environment.SetEnvironmentVariable(_credentialsVariable, null);
        Directory.Delete(Environment.ContentRootPath, recursive: true);
    }
}

internal sealed class EmptyOperationalProcessingRepository : IOperationalProcessingRepository
{
    public Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Empty);
    public Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<OperationalProcessingInput> ReadPaymentIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<OperationalProcessingCurrent?>(null);
    public Task<bool> TryEstablishPaymentIncrementalBaselineAsync(OperationalProcessingCurrent current,
        string nonPaymentFingerprint, DateOnly cutoff, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<OperationalProcessingRun?>(null);
    public Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, string nonPaymentFingerprint,
        OperationalProcessingResult result,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<OperationalProcessingRun> SavePaymentIncrementalAsync(string sourceFingerprint,
        string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

internal sealed class StaticOptions<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal sealed class TestEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Ascendra.Tests";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = string.Empty;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = string.Empty;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
