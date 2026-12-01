using Ascendra.Agents.Infrastructure;

namespace Ascendra.Agents.Tests;

public sealed class OperationalProcessingScheduleTests
{
    [Theory]
    [InlineData("2026-12-01T08:30:00+00:00", "2026-12-01T09:00:00+00:00")]
    [InlineData("2026-12-01T09:00:00+00:00", "2026-12-02T09:00:00+00:00")]
    [InlineData("2026-12-01T12:15:00+00:00", "2026-12-02T09:00:00+00:00")]
    public void NextNightlyRunUtc_UsesNextThreeAmInMexicoCity(string instant, string expected)
    {
        var next = OperationalProcessingSchedule.NextNightlyRunUtc(DateTimeOffset.Parse(instant), 3);

        Assert.Equal(DateTimeOffset.Parse(expected), next);
    }

    [Fact]
    public void NextNightlyRunUtc_ClampsConfiguredHour()
    {
        var next = OperationalProcessingSchedule.NextNightlyRunUtc(
            DateTimeOffset.Parse("2026-12-01T08:30:00+00:00"), 99);

        Assert.Equal(DateTimeOffset.Parse("2026-12-02T05:00:00+00:00"), next);
    }
}
