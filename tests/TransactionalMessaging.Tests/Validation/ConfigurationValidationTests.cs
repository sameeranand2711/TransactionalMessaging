using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.Core.Options;
using TransactionalMessaging.Hosting;
using TransactionalMessaging.Hosting.Options;
using Xunit;

namespace TransactionalMessaging.Tests.Validation;

public class ConfigurationValidationTests
{
    [Fact]
    public void OutboxDispatcher_NegativeBatchSize_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions { BatchSize = -1 });
        var retryOptions = Options.Create(new RetryOptions());

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("BatchSize", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_NegativePollingInterval_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions { PollingInterval = TimeSpan.FromSeconds(-1) });
        var retryOptions = Options.Create(new RetryOptions());

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("PollingInterval", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_NegativeErrorBackoffDelay_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions { ErrorBackoffDelay = TimeSpan.FromSeconds(-1) });
        var retryOptions = Options.Create(new RetryOptions());

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("ErrorBackoffDelay", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_NegativeRetryInitialDelay_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions());
        var retryOptions = Options.Create(new RetryOptions { InitialDelay = TimeSpan.FromSeconds(-1) });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("InitialDelay", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_MaxDelayLessThanInitialDelay_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions());
        var retryOptions = Options.Create(new RetryOptions
        {
            InitialDelay = TimeSpan.FromSeconds(10),
            MaxDelay = TimeSpan.FromSeconds(5)
        });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("MaxDelay", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_BackoffMultiplierNaN_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions());
        var retryOptions = Options.Create(new RetryOptions { BackoffMultiplier = double.NaN });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("BackoffMultiplier", ex.Message);
        Assert.Contains("finite", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_BackoffMultiplierInfinity_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions());
        var retryOptions = Options.Create(new RetryOptions { BackoffMultiplier = double.PositiveInfinity });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("BackoffMultiplier", ex.Message);
        Assert.Contains("finite", ex.Message);
    }

    [Fact]
    public void OutboxDispatcher_BackoffMultiplierLessThanOne_ThrowsArgumentOutOfRangeException()
    {
        var dispatcherOptions = Options.Create(new DispatcherOptions());
        var retryOptions = Options.Create(new RetryOptions { BackoffMultiplier = 0.5 });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxDispatcher(
                new FakeOutboxStore(),
                new FakePublisher(),
                dispatcherOptions,
                retryOptions,
                NullLogger<OutboxDispatcher>.Instance));

        Assert.Contains("BackoffMultiplier", ex.Message);
    }

    [Fact]
    public void OutboxCleanupService_NegativeRetentionPeriod_ThrowsArgumentOutOfRangeException()
    {
        var cleanupOptions = Options.Create(new CleanupOptions { PublishedRetentionPeriod = TimeSpan.FromDays(-1) });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxCleanupService(
                new FakeOutboxStore(),
                cleanupOptions,
                NullLogger<OutboxCleanupService>.Instance));

        Assert.Contains("PublishedRetentionPeriod", ex.Message);
    }

    [Fact]
    public void OutboxCleanupService_NegativeCleanupInterval_ThrowsArgumentOutOfRangeException()
    {
        var cleanupOptions = Options.Create(new CleanupOptions { CleanupInterval = TimeSpan.FromHours(-1) });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutboxCleanupService(
                new FakeOutboxStore(),
                cleanupOptions,
                NullLogger<OutboxCleanupService>.Instance));

        Assert.Contains("CleanupInterval", ex.Message);
    }

    [Fact]
    public void InboxCleanupService_NegativeRetentionPeriod_ThrowsArgumentOutOfRangeException()
    {
        var cleanupOptions = Options.Create(new InboxCleanupOptions { CompletedRetentionPeriod = TimeSpan.FromDays(-1) });

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new InboxCleanupService(
                new FakeInboxStore(),
                cleanupOptions,
                NullLogger<InboxCleanupService>.Instance));

        Assert.Contains("CompletedRetentionPeriod", ex.Message);
    }

    // Fake implementations for testing
    private class FakeOutboxStore : IOutboxStore
    {
        public Task WriteAsync(OutboxMessage message, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaimResult> ClaimBatchAsync(DateTime now, string workerId, int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ClaimResult
            {
                Messages = Array.Empty<OutboxMessage>(),
                ClaimToken = Guid.NewGuid().ToString("N"),
                ClaimExpiresAt = DateTime.UtcNow.Add(leaseDuration),
                WorkerId = workerId
            });
        public Task<bool> RenewLeaseAsync(string messageId, string claimToken, DateTime newExpiresAt, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> MarkPublishedAsync(string messageId, string claimToken, DateTime publishedAt, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> ScheduleRetryAsync(string messageId, string claimToken, DateTime nextAttemptAt, int attemptCount, string? errorCode, string? errorSummary, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> MoveToDeadLetterAsync(string messageId, string claimToken, string? errorCode, string? errorSummary, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<int> CleanupPublishedAsync(DateTime olderThan, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private class FakePublisher : IMessagePublisher
    {
        public Task<PublicationResult> PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult(PublicationResult.Succeeded(message.MessageId));
    }

    private class FakeInboxStore : IInboxStore
    {
        public Task<bool> TryReserveAsync(InboxMessage message, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkCompletedAsync(string consumerScope, string messageId, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkFailedAsync(string consumerScope, string messageId, string errorSummary, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> CleanupCompletedAsync(DateTime olderThan, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
