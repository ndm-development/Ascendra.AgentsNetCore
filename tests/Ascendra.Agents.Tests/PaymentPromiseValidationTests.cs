using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Tests;

public sealed class PaymentPromiseValidationTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    [Fact]
    public void CurrentDayWithoutPublishedHourStaysLocked()
    {
        var status = PaymentPromiseValidationRules.Status(
            Today.ToDateTime(TimeOnly.MinValue), Today,
            new DateTimeOffset(2026, 12, 18, 1, 0, 0, TimeSpan.FromHours(-6)), Today);

        Assert.Equal(PaymentPromiseValidationStatuses.PendingHour, status);
    }

    [Fact]
    public void PromiseCreatedAfterPaymentRequiresReview()
    {
        var received = new DateTime(2026, 12, 17, 10, 30, 0);
        var created = new DateTimeOffset(2026, 12, 17, 11, 0, 0, TimeSpan.FromHours(-6));

        var status = PaymentPromiseValidationRules.Status(received, new DateOnly(2026, 12, 17), created, Today);

        Assert.Equal(PaymentPromiseValidationStatuses.PendingReview, status);
        Assert.Contains("después", PaymentPromiseValidationRules.Reason(received, new DateOnly(2026, 12, 17), created, Today));
    }

    [Fact]
    public void DifferentPromiseDateRequiresReview()
    {
        var received = new DateTime(2026, 12, 17, 10, 30, 0);
        var created = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(-6));

        var status = PaymentPromiseValidationRules.Status(received, new DateOnly(2026, 12, 16), created, Today);

        Assert.Equal(PaymentPromiseValidationStatuses.PendingReview, status);
        Assert.Contains("fecha", PaymentPromiseValidationRules.Reason(received, new DateOnly(2026, 12, 16), created, Today));
    }

    [Fact]
    public void ValidTimestampAndSameDateHasNoReviewStatus()
    {
        var received = new DateTime(2026, 12, 17, 10, 30, 0);
        var created = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(-6));

        var status = PaymentPromiseValidationRules.Status(received, new DateOnly(2026, 12, 17), created, Today);

        Assert.Equal(string.Empty, status);
    }
}
