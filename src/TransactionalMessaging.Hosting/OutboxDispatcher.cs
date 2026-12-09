using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Internal;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.Core.Options;

namespace TransactionalMessaging.Hosting;

/// <summary>
/// Background service that dispatches outbox messages to the configured publisher.
/// Implements SPEC.md section 14 publish flow with bounded batching, lease renewal,
/// retry/backoff, and fencing.
/// </summary>
public sealed class OutboxDispatcher : BackgroundService
{
    private const int MaxErrorCodeLength = 128;
    private const int MaxErrorSummaryLength = 2000;
    private static readonly Meter Meter = new("TransactionalMessaging.Hosting");
    private static readonly Counter<long> PublicationSuccesses = Meter.CreateCounter<long>("outbox_publish_success_total");
    private static readonly Counter<long> PublicationFailures = Meter.CreateCounter<long>("outbox_publish_failure_total");
    private static readonly Counter<long> ScheduledRetries = Meter.CreateCounter<long>("outbox_retry_total");
    private static readonly Counter<long> DeadLetteredMessages = Meter.CreateCounter<long>("outbox_deadletter_total");

    private readonly IOutboxStore _store;
    private readonly IMessagePublisher _publisher;
    private readonly ILogger<OutboxDispatcher> _logger;
    private readonly DispatcherOptions _dispatcherOptions;
    private readonly RetryOptions _retryOptions;

    public OutboxDispatcher(
        IOutboxStore store,
        IMessagePublisher publisher,
        IOptions<DispatcherOptions> dispatcherOptions,
        IOptions<RetryOptions> retryOptions,
        ILogger<OutboxDispatcher> logger)
    {
        _store = store;
        _publisher = publisher;
        _logger = logger;
        _dispatcherOptions = dispatcherOptions.Value;
        _retryOptions = retryOptions.Value;

        // Validate DispatcherOptions
        if (_dispatcherOptions.BatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "BatchSize must be positive.");
        if (_dispatcherOptions.MaxConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "MaxConcurrency must be positive.");
        if (_dispatcherOptions.LeaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "LeaseDuration must be positive.");
        if (_dispatcherOptions.PublishTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "PublishTimeout must be positive.");
        if (_dispatcherOptions.PollingInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "PollingInterval must be positive.");
        if (_dispatcherOptions.ErrorBackoffDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(dispatcherOptions), "ErrorBackoffDelay must be positive.");

        // Validate RetryOptions
        if (_retryOptions.MaxAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(retryOptions), "MaxAttempts must be positive.");
        if (_retryOptions.InitialDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryOptions), "InitialDelay must be positive.");
        if (_retryOptions.MaxDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryOptions), "MaxDelay must be positive.");
        if (_retryOptions.MaxDelay < _retryOptions.InitialDelay)
            throw new ArgumentOutOfRangeException(nameof(retryOptions), "MaxDelay must be greater than or equal to InitialDelay.");
        if (!double.IsFinite(_retryOptions.BackoffMultiplier) || _retryOptions.BackoffMultiplier <= 1.0)
            throw new ArgumentOutOfRangeException(nameof(retryOptions), "BackoffMultiplier must be a finite value greater than 1.0.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "OutboxDispatcher starting: WorkerId={WorkerId}, BatchSize={BatchSize}, LeaseDuration={LeaseDuration}, MaxConcurrency={MaxConcurrency}",
            _dispatcherOptions.WorkerId,
            _dispatcherOptions.BatchSize,
            _dispatcherOptions.LeaseDuration,
            _dispatcherOptions.MaxConcurrency);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("OutboxDispatcher stopping due to cancellation");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in OutboxDispatcher loop");
                await Task.Delay(_dispatcherOptions.ErrorBackoffDelay, stoppingToken);
            }
        }

        _logger.LogInformation("OutboxDispatcher stopped");
    }

    private async Task DispatchBatchAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        // Step 1: Claim a bounded batch in a short DB transaction (SPEC.md section 14)
        ClaimResult? claimResult;
        try
        {
            claimResult = await _store.ClaimBatchAsync(
                now,
                _dispatcherOptions.WorkerId,
                _dispatcherOptions.BatchSize,
                _dispatcherOptions.LeaseDuration,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to claim batch from outbox store");
            await Task.Delay(_dispatcherOptions.ErrorBackoffDelay, cancellationToken);
            return;
        }

        // No messages available
        if (claimResult.Messages.Count == 0)
        {
            await Task.Delay(_dispatcherOptions.PollingInterval, cancellationToken);
            return;
        }

        _logger.LogDebug(
            "Claimed {Count} messages with token {ClaimToken}, expires at {ExpiresAt:O}",
            claimResult.Messages.Count,
            claimResult.ClaimToken,
            claimResult.ClaimExpiresAt);

        // Step 2: Commit claim transaction (already committed by ClaimBatchAsync)
        // Step 3: Publish outside the DB transaction
        await PublishBatchAsync(claimResult, cancellationToken);
    }

    private async Task PublishBatchAsync(ClaimResult claimResult, CancellationToken cancellationToken)
    {
        using var publishSemaphore = new SemaphoreSlim(_dispatcherOptions.MaxConcurrency);
        using var renewalSemaphore = new SemaphoreSlim(_dispatcherOptions.MaxConcurrency);
        var workItems = claimResult.Messages
            .Select(message => new ClaimWork(message, claimResult.ClaimExpiresAt, cancellationToken))
            .ToArray();
        using var renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewalTask = RenewClaimsAsync(
            workItems,
            claimResult.ClaimToken,
            renewalSemaphore,
            renewalCancellation.Token);

        var tasks = workItems.Select(async work =>
        {
            var acquired = false;
            try
            {
                await publishSemaphore.WaitAsync(work.CancellationToken);
                acquired = true;
                // Confirm ownership after leaving the queue, serialized with background renewal.
                await RenewClaimAsync(work, claimResult.ClaimToken, renewalSemaphore, work.CancellationToken);
                work.CancellationToken.ThrowIfCancellationRequested();
                if (work.ConfirmedExpiresAt <= DateTime.UtcNow)
                {
                    work.Stop();
                    return;
                }
                await PublishMessageAsync(
                    work.Message,
                    claimResult.ClaimToken,
                    work.CancellationToken,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && work.CancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Stopped processing message {MessageId} after losing its claim",
                    work.Message.MessageId);
            }
            finally
            {
                work.Complete();
                if (acquired)
                    publishSemaphore.Release();
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        finally
        {
            renewalCancellation.Cancel();
            try
            {
                await renewalTask;
            }
            catch (OperationCanceledException) when (renewalCancellation.IsCancellationRequested)
            {
            }

            foreach (var work in workItems)
                work.Dispose();
        }
    }

    private async Task RenewClaimsAsync(
        IReadOnlyCollection<ClaimWork> workItems,
        string claimToken,
        SemaphoreSlim renewalSemaphore,
        CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromTicks(Math.Max(1, _dispatcherOptions.LeaseDuration.Ticks / 3));

        while (true)
        {
            await Task.Delay(interval, cancellationToken);
            var renewals = workItems
                .Where(work => work.IsActive)
                .Select(work => RenewClaimAsync(work, claimToken, renewalSemaphore, cancellationToken));
            await Task.WhenAll(renewals);
        }
    }

    private async Task RenewClaimAsync(
        ClaimWork work,
        string claimToken,
        SemaphoreSlim renewalSemaphore,
        CancellationToken cancellationToken)
    {
        await work.RenewalLock.WaitAsync(cancellationToken);
        try
        {
            await renewalSemaphore.WaitAsync(cancellationToken);
            try
            {
                if (!work.IsActive)
                    return;

                var newExpiresAt = DateTime.UtcNow.Add(_dispatcherOptions.LeaseDuration);
                var renewed = await _store.RenewLeaseAsync(
                    work.Message.MessageId,
                    claimToken,
                    newExpiresAt,
                    cancellationToken);

                if (renewed)
                    work.ConfirmExpiry(newExpiresAt);

                if ((!renewed || newExpiresAt <= DateTime.UtcNow) && work.Stop())
                {
                    _logger.LogWarning(
                        "Failed to renew lease for message {MessageId}; claim is no longer owned",
                        work.Message.MessageId);
                }
            }
            finally
            {
                renewalSemaphore.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (work.Stop())
            {
                _logger.LogError(
                    ex,
                    "Failed to renew lease for message {MessageId}; processing is being cancelled",
                    work.Message.MessageId);
            }
        }
        finally
        {
            work.RenewalLock.Release();
        }
    }

    private async Task PublishMessageAsync(
        OutboxMessage message,
        string claimToken,
        CancellationToken claimCancellationToken,
        CancellationToken stoppingToken)
    {
        using var publishTimeout = CancellationTokenSource.CreateLinkedTokenSource(
            claimCancellationToken,
            stoppingToken);
        publishTimeout.CancelAfter(_dispatcherOptions.PublishTimeout);

        PublicationResult result;
        try
        {
            var publishTask = _publisher.PublishAsync(message, publishTimeout.Token);
            result = await AwaitPublisherAsync(publishTask, publishTimeout.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("Publication cancelled for message {MessageId}", message.MessageId);
            throw;
        }
        catch (OperationCanceledException) when (claimCancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Publication cancelled after losing claim for message {MessageId}", message.MessageId);
            return;
        }
        catch (OperationCanceledException) when (publishTimeout.IsCancellationRequested)
        {
            PublicationFailures.Add(1);
            await ScheduleRetryOrDeadLetterAsync(
                message,
                claimToken,
                "PUBLISH_TIMEOUT",
                $"Publisher exceeded the configured timeout of {_dispatcherOptions.PublishTimeout}.",
                isRetryable: true,
                claimCancellationToken);
            return;
        }
        catch (Exception ex) when (claimCancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Ignoring publisher completion for message {MessageId} after losing its claim",
                message.MessageId);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error publishing message {MessageId}", message.MessageId);
            PublicationFailures.Add(1);
            await ScheduleRetryOrDeadLetterAsync(
                message,
                claimToken,
                "UNEXPECTED_ERROR",
                ex.Message,
                isRetryable: true,
                claimCancellationToken);
            return;
        }

        if (!result.Success)
        {
            await HandlePublicationFailureAsync(message, claimToken, result, claimCancellationToken);
            return;
        }

        PublicationSuccesses.Add(1);
        var marked = await _store.MarkPublishedAsync(
            message.MessageId,
            claimToken,
            DateTime.UtcNow,
            claimCancellationToken);

        if (marked)
        {
            _logger.LogInformation(
                "Published message {MessageId} of type {MessageType}",
                message.MessageId,
                message.MessageType);
        }
        else
        {
            _logger.LogWarning(
                "Published message {MessageId} but failed to mark as published (stale claim token) - will be republished",
                message.MessageId);
        }
    }

    private async Task HandlePublicationFailureAsync(
        OutboxMessage message,
        string claimToken,
        PublicationResult result,
        CancellationToken cancellationToken)
    {
        PublicationFailures.Add(1);
        _logger.LogWarning(
            "Failed to publish message {MessageId}: {ErrorCode} - {ErrorMessage}, Retryable={IsRetryable}",
            message.MessageId,
            result.ErrorCode,
            result.ErrorMessage,
            result.IsRetryable);

        await ScheduleRetryOrDeadLetterAsync(
            message,
            claimToken,
            result.ErrorCode ?? "UNKNOWN_ERROR",
            result.ErrorMessage ?? "Publication failed",
            result.IsRetryable,
            cancellationToken);
    }

    private async Task ScheduleRetryOrDeadLetterAsync(
        OutboxMessage message,
        string claimToken,
        string errorCode,
        string errorSummary,
        bool isRetryable,
        CancellationToken cancellationToken)
    {
        errorCode = BoundStoredValue(errorCode, MaxErrorCodeLength);
        errorSummary = BoundStoredValue(errorSummary, MaxErrorSummaryLength);
        var newAttemptCount = message.AttemptCount + 1;

        // Check if max attempts reached (SPEC.md section 15)
        if (!isRetryable || newAttemptCount >= _retryOptions.MaxAttempts)
        {
            var moved = await _store.MoveToDeadLetterAsync(
                message.MessageId,
                claimToken,
                errorCode,
                errorSummary,
                cancellationToken);

            if (moved)
            {
                DeadLetteredMessages.Add(1);
                _logger.LogWarning(
                    "Moved message {MessageId} to dead letter after {AttemptCount} attempts. Reason: {ErrorCode}",
                    message.MessageId,
                    newAttemptCount,
                    errorCode);
            }
            else
            {
                _logger.LogWarning(
                    "Failed to move message {MessageId} to dead letter (stale claim token)",
                    message.MessageId);
            }
        }
        else
        {
            // Calculate exponential backoff with jitter (SPEC.md section 15)
            var retryDelay = RetryDelayCalculator.CalculateDelay(newAttemptCount, _retryOptions);
            var nextAttemptAt = DateTime.UtcNow.Add(retryDelay);

            var scheduled = await _store.ScheduleRetryAsync(
                message.MessageId,
                claimToken,
                nextAttemptAt,
                newAttemptCount,
                errorCode,
                errorSummary,
                cancellationToken);

            if (scheduled)
            {
                ScheduledRetries.Add(1);
                _logger.LogDebug(
                    "Scheduled retry for message {MessageId} at {NextAttemptAt:O} (attempt {AttemptCount}/{MaxAttempts})",
                    message.MessageId,
                    nextAttemptAt,
                    newAttemptCount,
                    _retryOptions.MaxAttempts);
            }
            else
            {
                _logger.LogWarning(
                    "Failed to schedule retry for message {MessageId} (stale claim token)",
                    message.MessageId);
            }
        }
    }

    private static string BoundStoredValue(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        var prefixLength = maxLength - 3;
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
            prefixLength--;

        return string.Concat(value[..prefixLength], "...");
    }

    private static async Task<PublicationResult> AwaitPublisherAsync(
        Task<PublicationResult> publishTask,
        CancellationToken cancellationToken)
    {
        try
        {
            return await publishTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = publishTask.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private sealed class ClaimWork : IDisposable
    {
        private int _active = 1;
        private long _confirmedExpiresAtTicks;
        private readonly CancellationTokenSource _cancellation;

        public OutboxMessage Message { get; }
        public SemaphoreSlim RenewalLock { get; } = new(1, 1);
        public DateTime ConfirmedExpiresAt => new(Interlocked.Read(ref _confirmedExpiresAtTicks), DateTimeKind.Utc);
        public CancellationToken CancellationToken => _cancellation.Token;
        public bool IsActive => Volatile.Read(ref _active) == 1;

        public ClaimWork(OutboxMessage message, DateTime expiresAt, CancellationToken stoppingToken)
        {
            Message = message;
            _confirmedExpiresAtTicks = expiresAt.Ticks;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        }

        public void ConfirmExpiry(DateTime expiresAt) => Interlocked.Exchange(ref _confirmedExpiresAtTicks, expiresAt.Ticks);

        public bool Stop()
        {
            if (Interlocked.CompareExchange(ref _active, 0, 1) != 1)
                return false;

            _cancellation.Cancel();
            return true;
        }

        public void Complete() => Interlocked.Exchange(ref _active, 0);

        public void Dispose()
        {
            RenewalLock.Dispose();
            _cancellation.Dispose();
        }
    }
}
