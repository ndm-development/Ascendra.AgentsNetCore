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
        public Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_current is null ? null : new OperationalProcessingCurrent(
                _current.Id, _current.SourceFingerprint, _current.CompletedAt));
        public Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(_current);
        public Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, OperationalProcessingResult result,
            CancellationToken cancellationToken = default)
        {
            Saves++;
            _current = new OperationalProcessingRun(Guid.NewGuid(), sourceFingerprint, DateTimeOffset.UtcNow, result);
            return Task.FromResult(_current);
        }
    }
}
