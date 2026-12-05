using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Exceptions;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.Core.Options;
using TransactionalMessaging.Core.Validation;
using TransactionalMessaging.Hosting;
using TransactionalMessaging.Hosting.Extensions;

namespace TransactionalMessaging.Tests.Integration;

public class DependencyInjectionTests
{
    [Fact]
    public void AddTransactionalMessaging_RegistersCoreServices()
    {
        var services = new ServiceCollection();

        services.AddTransactionalMessaging();

        var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<IMessageSerializer>());
        Assert.NotNull(provider.GetService<MessageValidator>());
    }

    [Fact]
    public void AddTransactionalMessaging_MultipleCallsDoNotDuplicateServices()
    {
        var services = new ServiceCollection();

        services.AddTransactionalMessaging();
        services.AddTransactionalMessaging();

        var provider = services.BuildServiceProvider();

        var serializers = provider.GetServices<IMessageSerializer>().ToList();
        Assert.Single(serializers);

        var validators = provider.GetServices<MessageValidator>().ToList();
        Assert.Single(validators);
    }

    [Fact]
    public void UseSqlServer_RegistersOutboxAndInboxStores()
    {
        var services = new ServiceCollection();
        const string connectionString = "Server=test;Database=test;";

        services.AddTransactionalMessaging()
            .UseSqlServer(connectionString);

        var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<IOutboxStore>());
        Assert.NotNull(provider.GetService<IInboxStore>());
    }

    [Fact]
    public void UsePostgreSql_RegistersOutboxAndInboxStores()
    {
        var services = new ServiceCollection();
        const string connectionString = "Host=localhost;Database=test;";

        services.AddTransactionalMessaging()
            .UsePostgreSql(connectionString);

        var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<IOutboxStore>());
        Assert.NotNull(provider.GetService<IInboxStore>());
    }

    [Fact]
    public void AddDispatcher_RegistersHostedServices()
    {
        var services = new ServiceCollection();
        const string connectionString = "Server=test;Database=test;";

        services.AddTransactionalMessaging()
            .UseSqlServer(connectionString)
            .AddDispatcher();

        var hostedServices = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .ToList();

        Assert.Contains(hostedServices, d => d.ImplementationType?.Name == "OutboxDispatcher");
        Assert.Contains(hostedServices, d => d.ImplementationType?.Name == "OutboxCleanupService");
    }

    [Fact]
    public void AddInboxCleanup_RegistersInboxCleanupService()
    {
        var services = new ServiceCollection();
        const string connectionString = "Server=test;Database=test;";

        services.AddTransactionalMessaging()
            .UseSqlServer(connectionString)
            .AddInboxCleanup();

        var hostedServices = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .ToList();

        Assert.Contains(hostedServices, d => d.ImplementationType?.Name == "InboxCleanupService");
    }

    [Fact]
    public void FullConfiguration_AllServicesRegistered()
    {
        var services = new ServiceCollection();
        const string connectionString = "Server=test;Database=test;";

        // Simulate a real application setup
        services.AddTransactionalMessaging()
            .UseSqlServer(connectionString)
            .AddDispatcher()
            .AddInboxCleanup();

        services.AddLogging();
        services.AddSingleton<IMessagePublisher>(
            new TestPublisher((message, _) => Task.FromResult(PublicationResult.Succeeded(message.MessageId))));

        var provider = services.BuildServiceProvider();

        // Verify all required services are present
        Assert.NotNull(provider.GetRequiredService<IOutboxStore>());
        Assert.NotNull(provider.GetRequiredService<IInboxStore>());
        Assert.NotNull(provider.GetRequiredService<IMessageSerializer>());
        Assert.NotNull(provider.GetRequiredService<MessageValidator>());
        Assert.NotNull(provider.GetRequiredService<IMessagePublisher>());

        var hostedServices = provider.GetServices<IHostedService>().ToList();
        Assert.True(hostedServices.Count >= 3, "Expected at least 3 hosted services");
    }

    [Fact]
    public async Task ConfiguredOptions_ControlResolvedDispatcherBehavior()
    {
        var store = new TestOutboxStore([CreateMessage()]);
        long publicationFailures = 0;
        long deadLetteredMessages = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "TransactionalMessaging.Hosting")
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == "outbox_publish_failure_total")
                Interlocked.Add(ref publicationFailures, measurement);
            if (instrument.Name == "outbox_deadletter_total")
                Interlocked.Add(ref deadLetteredMessages, measurement);
        });
        meterListener.Start();

        var services = new ServiceCollection();
        services.AddTransactionalMessaging(
                configureRetry: options => options.MaxAttempts = 1,
                configureDispatcher: options =>
                {
                    options.BatchSize = 7;
                    options.WorkerId = "configured-worker";
                    options.LeaseDuration = TimeSpan.FromSeconds(30);
                    options.MaxConcurrency = 3;
                    options.PollingInterval = TimeSpan.FromHours(1);
                    options.PublishTimeout = TimeSpan.FromSeconds(5);
                });
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IMessagePublisher>(
            new TestPublisher((message, _) => Task.FromResult(PublicationResult.Failed(
                message.MessageId,
                new string('c', 200),
                new string('s', 3000),
                isRetryable: true))));
        services.AddSingleton<ILogger<OutboxDispatcher>>(NullLogger<OutboxDispatcher>.Instance);
        services.AddTransient<OutboxDispatcher>();

        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();
        await dispatcher.StartAsync(CancellationToken.None);
        await store.DeadLettered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(7, store.ClaimedBatchSize);
        Assert.Equal("configured-worker", store.ClaimedWorkerId);
        Assert.Equal(TimeSpan.FromSeconds(30), store.ClaimedLeaseDuration);
        Assert.Equal(128, store.LastErrorCode!.Length);
        Assert.Equal(2000, store.LastErrorSummary!.Length);
        Assert.EndsWith("...", store.LastErrorSummary);
        Assert.Equal(1, publicationFailures);
        Assert.Equal(1, deadLetteredMessages);
    }

    [Fact]
    public void ConfigureMessage_AppliesPayloadLimitToRegisteredValidator()
    {
        var services = new ServiceCollection();
        services.AddTransactionalMessaging(configureMessage: options => options.DefaultMaxPayloadSize = 2);

        using var provider = services.BuildServiceProvider();
        var message = CreateMessage("123"u8.ToArray());

        Assert.Throws<MessageValidationException>(
            () => provider.GetRequiredService<MessageValidator>().Validate(message));
    }

    [Fact]
    public async Task DispatcherRenewsClaimsForMessagesWaitingOnConcurrencyLimit()
    {
        var messages = new[] { CreateMessage(), CreateMessage() };
        var store = new TestOutboxStore(messages);
        var publisher = new BlockingPublisher();
        var dispatcher = new OutboxDispatcher(
            store,
            publisher,
            Options.Create(new DispatcherOptions
            {
                BatchSize = 2,
                WorkerId = "slow-worker",
                LeaseDuration = TimeSpan.FromMilliseconds(300),
                PublishTimeout = TimeSpan.FromSeconds(5),
                MaxConcurrency = 1,
                PollingInterval = TimeSpan.FromHours(1)
            }),
            Options.Create(new RetryOptions()),
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await publisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await store.AllMessagesRenewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        publisher.Release();
        await store.AllMessagesPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(2, store.RenewedMessageIds.Count);
    }

    [Fact]
    public async Task DispatcherDoesNotPublishQueuedMessageAfterLosingClaimDuringRenewal()
    {
        var messages = new[] { CreateMessage(), CreateMessage() };
        var renewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRenewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestOutboxStore(messages)
        {
            Renew = async (messageId, _, cancellationToken) =>
            {
                if (messageId != messages[1].MessageId)
                    return true;
                renewalStarted.TrySetResult();
                return await releaseRenewal.Task.WaitAsync(cancellationToken);
            }
        };
        var publisher = new BlockingPublisher();
        using var dispatcher = CreateLeaseTestDispatcher(store, publisher);
        try
        {
            await dispatcher.StartAsync(CancellationToken.None);
            await publisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            publisher.Release();
            releaseRenewal.TrySetResult(false);
            await store.BatchDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, publisher.CallCount);
        }
        finally
        {
            releaseRenewal.TrySetResult(false);
            publisher.Release();
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatcherConfirmsExpiredClaimBeforePublishing(bool stillOwned)
    {
        var store = new TestOutboxStore([CreateMessage()])
        {
            InitialExpiry = DateTime.UtcNow.AddSeconds(-1),
            Renew = (_, _, _) => Task.FromResult(stillOwned)
        };
        var calls = 0;
        using var dispatcher = CreateLeaseTestDispatcher(store, new TestPublisher((message, _) =>
        {
            Assert.NotEmpty(store.RenewedMessageIds);
            Interlocked.Increment(ref calls);
            return Task.FromResult(PublicationResult.Succeeded(message.MessageId));
        }));
        try
        {
            await dispatcher.StartAsync(CancellationToken.None);
            await store.BatchDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(stillOwned ? 1 : 0, calls);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DispatcherRejectsRenewalThatHasExpiredBeforeItReturns()
    {
        var store = new TestOutboxStore([CreateMessage()])
        {
            Renew = async (_, expiresAt, cancellationToken) =>
            {
                var delay = expiresAt - DateTime.UtcNow + TimeSpan.FromMilliseconds(50);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
                return true;
            }
        };
        var calls = 0;
        using var dispatcher = CreateLeaseTestDispatcher(store, new TestPublisher((message, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(PublicationResult.Succeeded(message.MessageId));
        }));
        try
        {
            await dispatcher.StartAsync(CancellationToken.None);
            await store.BatchDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, calls);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private static OutboxDispatcher CreateLeaseTestDispatcher(IOutboxStore store, IMessagePublisher publisher) => new(
        store,
        publisher,
        Options.Create(new DispatcherOptions
        {
            BatchSize = 2,
            LeaseDuration = TimeSpan.FromMilliseconds(300),
            PublishTimeout = TimeSpan.FromSeconds(5),
            MaxConcurrency = 1,
            PollingInterval = TimeSpan.FromHours(1)
        }),
        Options.Create(new RetryOptions()),
        NullLogger<OutboxDispatcher>.Instance);

    [Fact]
    public async Task DispatcherTimesOutSlowPublisherAndPersistsBoundedFailure()
    {
        var store = new TestOutboxStore([CreateMessage()]);
        var dispatcher = new OutboxDispatcher(
            store,
            new TestPublisher(async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return PublicationResult.Succeeded("unreachable");
            }),
            Options.Create(new DispatcherOptions
            {
                BatchSize = 1,
                WorkerId = "timeout-worker",
                LeaseDuration = TimeSpan.FromSeconds(3),
                PublishTimeout = TimeSpan.FromMilliseconds(100),
                MaxConcurrency = 1,
                PollingInterval = TimeSpan.FromHours(1)
            }),
            Options.Create(new RetryOptions { MaxAttempts = 1 }),
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await store.DeadLettered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal("PUBLISH_TIMEOUT", store.LastErrorCode);
        Assert.True(store.LastErrorSummary!.Length <= 2000);
    }

    [Fact]
    public void ServiceLifetimes_AreCorrect()
    {
        var services = new ServiceCollection();
        const string connectionString = "Server=test;Database=test;";

        services.AddTransactionalMessaging()
            .UseSqlServer(connectionString);

        // Stores should be singleton
        var outboxDescriptor = services.First(d => d.ServiceType == typeof(IOutboxStore));
        Assert.Equal(ServiceLifetime.Singleton, outboxDescriptor.Lifetime);

        var inboxDescriptor = services.First(d => d.ServiceType == typeof(IInboxStore));
        Assert.Equal(ServiceLifetime.Singleton, inboxDescriptor.Lifetime);

        // Core services should be singleton
        var serializerDescriptor = services.First(d => d.ServiceType == typeof(IMessageSerializer));
        Assert.Equal(ServiceLifetime.Singleton, serializerDescriptor.Lifetime);
    }

    private static OutboxMessage CreateMessage(byte[]? payload = null) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        MessageType = "test.event",
        MessageVersion = "1",
        Payload = payload ?? "{}"u8.ToArray(),
        ContentType = "application/json",
        State = OutboxState.Pending,
        AttemptCount = 0,
        OccurredAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow
    };

    private sealed class TestPublisher(
        Func<OutboxMessage, CancellationToken, Task<PublicationResult>> publish) : IMessagePublisher
    {
        public Task<PublicationResult> PublishAsync(
            OutboxMessage message,
            CancellationToken cancellationToken = default) => publish(message, cancellationToken);
    }

    private sealed class BlockingPublisher : IMessagePublisher
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<PublicationResult> PublishAsync(
            OutboxMessage message,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return PublicationResult.Succeeded(message.MessageId);
        }
    }

    private sealed class TestOutboxStore(IReadOnlyList<OutboxMessage> messages) : IOutboxStore
    {
        private int _claimCount;
        private int _publishedCount;

        public DateTime? InitialExpiry { get; init; }
        public Func<string, DateTime, CancellationToken, Task<bool>>? Renew { get; init; }
        public TaskCompletionSource BatchDrained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DeadLettered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllMessagesRenewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllMessagesPublished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<string, byte> RenewedMessageIds { get; } = new();
        public int ClaimedBatchSize { get; private set; }
        public string? ClaimedWorkerId { get; private set; }
        public TimeSpan ClaimedLeaseDuration { get; private set; }
        public string? LastErrorCode { get; private set; }
        public string? LastErrorSummary { get; private set; }

        public Task WriteAsync(OutboxMessage message, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ClaimResult> ClaimBatchAsync(
            DateTime now,
            string workerId,
            int batchSize,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
        {
            ClaimedBatchSize = batchSize;
            ClaimedWorkerId = workerId;
            ClaimedLeaseDuration = leaseDuration;
            var claimedMessages = Interlocked.Increment(ref _claimCount) == 1
                ? messages
                : Array.Empty<OutboxMessage>();
            if (claimedMessages.Count == 0)
                BatchDrained.TrySetResult();

            return Task.FromResult(new ClaimResult
            {
                Messages = claimedMessages,
                ClaimToken = "test-claim-token",
                ClaimExpiresAt = InitialExpiry ?? now.Add(leaseDuration),
                WorkerId = workerId
            });
        }

        public Task<bool> MarkPublishedAsync(
            string messageId,
            string claimToken,
            DateTime publishedAt,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _publishedCount) == messages.Count)
                AllMessagesPublished.TrySetResult();
            return Task.FromResult(true);
        }

        public Task<bool> ScheduleRetryAsync(
            string messageId,
            string claimToken,
            DateTime nextAttemptAt,
            int attemptCount,
            string? errorCode,
            string? errorSummary,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> MoveToDeadLetterAsync(
            string messageId,
            string claimToken,
            string? errorCode,
            string? errorSummary,
            CancellationToken cancellationToken = default)
        {
            LastErrorCode = errorCode;
            LastErrorSummary = errorSummary;
            DeadLettered.TrySetResult();
            return Task.FromResult(true);
        }

        public async Task<bool> RenewLeaseAsync(
            string messageId,
            string claimToken,
            DateTime newExpiresAt,
            CancellationToken cancellationToken = default)
        {
            RenewedMessageIds.TryAdd(messageId, 0);
            if (RenewedMessageIds.Count == messages.Count)
                AllMessagesRenewed.TrySetResult();
            return Renew == null || await Renew(messageId, newExpiresAt, cancellationToken);
        }

        public Task<int> CleanupPublishedAsync(
            DateTime olderThan,
            int batchSize,
            CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
