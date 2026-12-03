using Ascendra.Agents.Application;
using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Tests;

public sealed class OperationalProcessingServiceTests
{
    [Fact]
    public async Task ConcurrentRequestsMaterializeTheSameCutOnlyOnce()
    {
        var repository = new SingleCutRepository();
        var service = new OperationalProcessingService(repository);

        var runs = await Task.WhenAll(
            service.ProcessAsync(new DateOnly(2026, 11, 28)),
            service.ProcessAsync(new DateOnly(2026, 11, 28)));

        Assert.Equal(runs[0].Id, runs[1].Id);
        Assert.Equal(1, repository.ReadInputs);
        Assert.Equal(1, repository.Saves);
    }

    [Fact]
    public async Task NewPaymentWeekUsesOnlyTheAffectedClientsWhenTheOtherSourcesAreUnchanged()
    {
        var date = new DateOnly(2026, 12, 2);
        var repository = new IncrementalRepository(
            current: new(Guid.NewGuid(), $"payments-before:{OperationalProcessingRules.Version}:20261202", DateTimeOffset.UtcNow,
                $"other-sources:{OperationalProcessingRules.Version}:20261202"),
            source: "payments-after", nonPaymentSource: "other-sources");
        var service = new OperationalProcessingService(repository);

        var run = await service.ProcessPaymentsIncrementallyAsync(date, [" cliente-1 "]);

        Assert.Equal(1, repository.IncrementalReads);
        Assert.Equal(0, repository.FullReads);
        Assert.Equal(1, repository.IncrementalSaves);
        Assert.Equal(0, repository.FullSaves);
        Assert.Equal(["CLIENTE-1"], repository.LastClients);
        Assert.Equal(1, run.Counts.Payments);
    }

    [Fact]
    public async Task NewPaymentWeekFallsBackToFullCutWhenAnotherSourceChanged()
    {
        var date = new DateOnly(2026, 12, 2);
        var repository = new IncrementalRepository(
            current: new(Guid.NewGuid(), $"payments-before:{OperationalProcessingRules.Version}:20261202", DateTimeOffset.UtcNow,
                $"other-sources-before:{OperationalProcessingRules.Version}:20261202"),
            source: "payments-after", nonPaymentSource: "other-sources-after");
        var service = new OperationalProcessingService(repository);

        await service.ProcessPaymentsIncrementallyAsync(date, ["CLIENTE-1"]);

        Assert.Equal(1, repository.IncrementalReads);
        Assert.Equal(1, repository.FullReads);
        Assert.Equal(0, repository.IncrementalSaves);
        Assert.Equal(1, repository.FullSaves);
    }

    [Fact]
    public async Task VerifiedLegacyCutUsesTheDirectedPathWithoutAFirstFullRebuild()
    {
        var date = new DateOnly(2026, 12, 2);
        var repository = new IncrementalRepository(
            current: new(Guid.NewGuid(), $"payments-before:{OperationalProcessingRules.Version}:20261202", DateTimeOffset.UtcNow),
            source: "payments-after", nonPaymentSource: "other-sources", canEstablishLegacyBaseline: true);
        var service = new OperationalProcessingService(repository);

        await service.ProcessPaymentsIncrementallyAsync(date, ["CLIENTE-1"]);

        Assert.Equal(1, repository.BaselineAttempts);
        Assert.Equal(1, repository.IncrementalReads);
        Assert.Equal(1, repository.IncrementalSaves);
        Assert.Equal(0, repository.FullReads);
        Assert.Equal(0, repository.FullSaves);
    }

    [Fact]
    public async Task LegacyCutWithoutVerifiedBaselineFallsBackToFullRebuild()
    {
        var date = new DateOnly(2026, 12, 2);
        var repository = new IncrementalRepository(
            current: new(Guid.NewGuid(), $"payments-before:{OperationalProcessingRules.Version}:20261202", DateTimeOffset.UtcNow),
            source: "payments-after", nonPaymentSource: "other-sources", canEstablishLegacyBaseline: false);
        var service = new OperationalProcessingService(repository);

        await service.ProcessPaymentsIncrementallyAsync(date, ["CLIENTE-1"]);

        Assert.Equal(1, repository.BaselineAttempts);
        Assert.Equal(1, repository.IncrementalReads);
        Assert.Equal(0, repository.IncrementalSaves);
        Assert.Equal(1, repository.FullReads);
        Assert.Equal(1, repository.FullSaves);
    }

    [Fact]
    public async Task ConcurrentPaymentScopeConflictFallsBackToFullCutBeforePublishing()
    {
        var date = new DateOnly(2026, 12, 2);
        var repository = new IncrementalRepository(
            current: new(Guid.NewGuid(), $"payments-before:{OperationalProcessingRules.Version}:20261202", DateTimeOffset.UtcNow,
                $"other-sources:{OperationalProcessingRules.Version}:20261202"),
            source: "payments-after", nonPaymentSource: "other-sources", requireFullOnIncrementalSave: true);
        var service = new OperationalProcessingService(repository);

        await service.ProcessPaymentsIncrementallyAsync(date, ["CLIENTE-1"]);

        Assert.Equal(1, repository.IncrementalSaves);
        Assert.Equal(1, repository.FullReads);
        Assert.Equal(1, repository.FullSaves);
    }

    private sealed class SingleCutRepository : IOperationalProcessingRepository
    {
        private OperationalProcessingRun? _current;
        public int ReadInputs { get; private set; }
        public int Saves { get; private set; }

        public Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default) => Task.FromResult("source");
        public async Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default)
        {
            ReadInputs++;
            await Task.Delay(20, cancellationToken);
            return new("source", [], [], [], [], [], [], []);
        }
        public Task<OperationalProcessingInput> ReadPaymentIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_current is null ? null : new OperationalProcessingCurrent(
                _current.Id, _current.SourceFingerprint, _current.CompletedAt));
        public Task<bool> TryEstablishPaymentIncrementalBaselineAsync(OperationalProcessingCurrent current,
            string nonPaymentFingerprint, DateOnly cutoff, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(_current);
        public Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, string nonPaymentFingerprint,
            OperationalProcessingResult result,
            CancellationToken cancellationToken = default)
        {
            Saves++;
            _current = new OperationalProcessingRun(Guid.NewGuid(), sourceFingerprint, DateTimeOffset.UtcNow, result);
            return Task.FromResult(_current);
        }
        public Task<OperationalProcessingRun> SavePaymentIncrementalAsync(string sourceFingerprint,
            string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class IncrementalRepository(OperationalProcessingCurrent current, string source, string nonPaymentSource,
        bool requireFullOnIncrementalSave = false, bool canEstablishLegacyBaseline = false)
        : IOperationalProcessingRepository
    {
        private OperationalProcessingCurrent? _current = current;
        public int FullReads { get; private set; }
        public int IncrementalReads { get; private set; }
        public int FullSaves { get; private set; }
        public int IncrementalSaves { get; private set; }
        public int BaselineAttempts { get; private set; }
        public IReadOnlyList<string> LastClients { get; private set; } = [];

        public Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default) => Task.FromResult(source);
        public Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default)
        {
            FullReads++;
            return Task.FromResult(Input(source, nonPaymentSource));
        }
        public Task<OperationalProcessingInput> ReadPaymentIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
            CancellationToken cancellationToken = default)
        {
            IncrementalReads++;
            LastClients = clientIds.ToArray();
            return Task.FromResult(Input(source, nonPaymentSource));
        }
        public Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_current);
        public Task<bool> TryEstablishPaymentIncrementalBaselineAsync(OperationalProcessingCurrent current,
            string nonPaymentFingerprint, DateOnly cutoff, CancellationToken cancellationToken = default)
        {
            BaselineAttempts++;
            if (!canEstablishLegacyBaseline) return Task.FromResult(false);
            _current = current with { NonPaymentFingerprint = nonPaymentFingerprint };
            return Task.FromResult(true);
        }
        public Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<OperationalProcessingRun?>(null);
        public Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, string nonPaymentFingerprint,
            OperationalProcessingResult result, CancellationToken cancellationToken = default)
        {
            FullSaves++;
            return Task.FromResult(Save(sourceFingerprint, nonPaymentFingerprint, result));
        }
        public Task<OperationalProcessingRun> SavePaymentIncrementalAsync(string sourceFingerprint,
            string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
            CancellationToken cancellationToken = default)
        {
            IncrementalSaves++;
            if (requireFullOnIncrementalSave)
                throw new OperationalProcessingFullRebuildRequiredException("Concurrencia simulada.");
            return Task.FromResult(Save(sourceFingerprint, nonPaymentFingerprint, result));
        }

        private OperationalProcessingRun Save(string sourceFingerprint, string nonPaymentFingerprint,
            OperationalProcessingResult result)
        {
            var id = Guid.NewGuid();
            _current = new(id, sourceFingerprint, DateTimeOffset.UtcNow, nonPaymentFingerprint);
            return new(id, sourceFingerprint, DateTimeOffset.UtcNow, result);
        }

        private static OperationalProcessingInput Input(string sourceFingerprint, string nonPaymentFingerprint) => new(
            sourceFingerprint,
            [new OperationalPayment(1, "CLIENTE-1", new(2026, 12, 2), 1m, 49, null, null, null, null)],
            [], [], [], [], [], [], NonPaymentFingerprint: nonPaymentFingerprint);
    }
}
