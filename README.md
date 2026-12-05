# TransactionalMessaging

TransactionalMessaging is a .NET library for implementing the transactional outbox and inbox patterns with SQL Server or PostgreSQL. It stores publication intent in the same local database transaction as business state, dispatches messages through an application-provided publisher, and lets consumers deduplicate deliveries in their own database transactions.

All five packages use version `1.0.0-rc.4`.

## Guarantees and limitations

- **Atomic outbox write:** committing the business transaction also commits the outbox row; rolling it back removes both.
- **At-least-once publication:** a dispatcher can publish successfully and crash before recording that acknowledgement. Once its lease expires, another dispatcher can reclaim and publish the same message again.
- **Recoverable claims:** due `Pending` messages and `Claimed` messages with expired leases are eligible for claiming. Claiming is atomic and uses provider-specific row locking. Reclaiming replaces the claim token; state changes from an old owner are rejected after a new claim is established.
- **Stable redelivery identity:** reclaiming updates claim/lease fields, not the message ID, type, version, payload, headers, correlation ID, or causation ID stored in the row.
- **Inbox deduplication:** a consumer can reserve `(ConsumerScope, MessageId)` in the same transaction as its database effects. This prevents a repeated delivery from committing those effects twice while the inbox record is retained.

This is not exactly-once publication. Fencing cannot undo an external publish already performed by an expired or timed-out worker. A timeout does not establish whether the destination accepted a message. External effects such as payments also need destination-supported idempotency. The library does not provide a broker, distributed transactions, automatic schema migration, or message ordering guarantees. `OrderingKey` and `OrderingSequence` are persisted metadata; they do not serialize publication.

## Projects and installation

The repository contains five package projects:

| Package | Purpose |
|---|---|
| `TransactionalMessaging` | Aggregate package for Core and Hosting, with compatibility type forwarders |
| `TransactionalMessaging.Core` | Message contracts, serializer, options, validation, and store abstractions |
| `TransactionalMessaging.SqlServer` | SQL Server outbox and inbox stores |
| `TransactionalMessaging.PostgreSql` | PostgreSQL outbox and inbox stores |
| `TransactionalMessaging.Hosting` | Background dispatcher and outbox/inbox cleanup services |

Target frameworks are .NET 8 and .NET 10. Install Core, one database provider, and Hosting when using the background services. The package IDs must be available from your configured NuGet feed:

```powershell
dotnet add package TransactionalMessaging.Core --version 1.0.0-rc.4
dotnet add package TransactionalMessaging.PostgreSql --version 1.0.0-rc.4 # or TransactionalMessaging.SqlServer
dotnet add package TransactionalMessaging.Hosting --version 1.0.0-rc.4
```

When developing from this checkout instead, add project references to the corresponding projects under `src/`.

Alternatively, install `TransactionalMessaging` and one database provider. The aggregate package brings in Core and Hosting as dependencies:

```powershell
dotnet add package TransactionalMessaging --version 1.0.0-rc.4
dotnet add package TransactionalMessaging.PostgreSql --version 1.0.0-rc.4 # or TransactionalMessaging.SqlServer
```

`TransactionalMessaging.dll` forwards the public Core and Hosting types to their component assemblies, preserving resolution for consumers referencing those type names through the aggregate assembly. Namespaces and service registration stay the same; database providers are installed separately.

## Database schema

Schema scripts are provided in the repository and must be applied before starting the stores or hosted services. They create tables and indexes; they are initial-schema scripts, not a migration runner.

**PostgreSQL**

- `src/TransactionalMessaging.PostgreSql/Schema/Outbox.sql`
- `src/TransactionalMessaging.PostgreSql/Schema/Inbox.sql`

**SQL Server**

- `src/TransactionalMessaging.SqlServer/Schema/Outbox.sql`
- `src/TransactionalMessaging.SqlServer/Schema/Inbox.sql`

The outbox schema stores message data, lifecycle state, retry time, claim token, worker ID, and lease expiration. The inbox schema stores the consumer scope/message key, optional payload fingerprint, and processing state. Apply schema changes to existing databases using your normal migration process; do not rerun the `CREATE TABLE` scripts as migrations.

## Register services

Register Core, one provider, a publisher implementation, and the hosted services. `AddDispatcher` registers the outbox dispatcher and outbox cleanup service; `AddInboxCleanup` is separate.

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Hosting.Extensions;

var builder = Host.CreateApplicationBuilder(args);
var connectionString =
    builder.Configuration.GetConnectionString("Messaging")
    ?? throw new InvalidOperationException("Connection string 'Messaging' is required.");

builder.Services
    .AddTransactionalMessaging(
        configureRetry: options =>
        {
            options.MaxAttempts = 20;
        },
        configureDispatcher: options =>
        {
            options.BatchSize = 100;
            options.LeaseDuration = TimeSpan.FromMinutes(2);
            options.MaxConcurrency = 8;
            options.PublishTimeout = TimeSpan.FromSeconds(30);
        })
    .UsePostgreSql(connectionString) // Or .UseSqlServer(connectionString)
    .AddDispatcher()
    .AddInboxCleanup();

// Implement IMessagePublisher using your broker or transport.
builder.Services.AddSingleton<IMessagePublisher, YourMessagePublisher>();

await builder.Build().RunAsync();
```

Keep connection strings and credentials in environment-specific configuration or a secret store, not source control. The provider registers `IOutboxStore` and `IInboxStore`; your application supplies `IMessagePublisher`.

The code examples below use PostgreSQL. Keep the provider registration and database connection type consistent: PostgreSQL stores require an `NpgsqlTransaction`; SQL Server stores require a `SqlTransaction`. To use SQL Server instead, register `.UseSqlServer(connectionString)` and use `Microsoft.Data.SqlClient.SqlConnection` for the producer and consumer transactions. A store rejects transactions from the other provider.

## Write an outbox message

Pass the same open database transaction used for business changes to `IOutboxStore.WriteAsync`. Commit only after both the business changes and outbox write succeed.

```csharp
using System.Text.Json;
using Npgsql;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Models;

public async Task CreateOrderAsync(
    IOutboxStore outbox,
    string connectionString,
    Order order,
    CancellationToken cancellationToken)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

    try
    {
        await SaveOrderAsync(connection, transaction, order, cancellationToken); // Application code

        var now = DateTime.UtcNow;
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "orders.created",
            MessageVersion = "1",
            Payload = JsonSerializer.SerializeToUtf8Bytes(order),
            ContentType = "application/json; charset=utf-8",
            CorrelationId = order.CorrelationId,
            CausationId = order.CausationId,
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = now,
            CreatedAt = now
        };

        await outbox.WriteAsync(message, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
    catch
    {
        await transaction.RollbackAsync(cancellationToken);
        throw;
    }
}
```

`OutboxMessage.Payload` is a byte array. Core registers `IMessageSerializer` with a UTF-8 JSON implementation by default; applications can also serialize payloads themselves. Provider `WriteAsync` methods validate messages before inserting them.

## Publisher contract and delivery lifecycle

Implement `IMessagePublisher.PublishAsync` to map an `OutboxMessage` to your transport. Return `PublicationResult.Succeeded(message.MessageId)` after the transport acknowledges publication. For a known failure, return `PublicationResult.Failed(message.MessageId, errorCode, errorMessage, isRetryable)`. The dispatcher uses the retryable flag; unexpected exceptions are also treated as retryable.

The dispatcher claims a bounded batch, keeps leases renewed for active work (including messages waiting for a concurrency slot), publishes outside the database transaction, and completes each message using its claim token. `PublishTimeout` bounds how long the dispatcher waits for one publish; the publisher must honor the cancellation token. On retryable failures it schedules a retry with exponential backoff and jitter; non-retryable failures or exhausted attempts are moved to `DeadLettered`. The default maximum is 20 attempts. Dead-lettered messages are retained for operator inspection.

When a worker crashes before publishing, the row remains `Claimed`; it becomes eligible again when `ClaimedUntil` expires. A new claim gets a replacement token, fencing off the previous worker's later completion, retry, dead-letter, or lease-renewal operations. If the first worker published before crashing, redelivery is possible and expected under the at-least-once contract. The message's stored identity and payload remain unchanged.

PostgreSQL uses `FOR UPDATE SKIP LOCKED`; SQL Server uses update/row locks with `READPAST`. These operations allow multiple dispatcher instances to compete without a separate distributed lock service.

## Deduplicate incoming messages with the inbox

Use the producer's message ID and a stable consumer scope. Reserve the inbox key, apply database business changes, and mark the inbox record completed in the **same transaction**.

```csharp
using System.Security.Cryptography;
using Npgsql;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Models;

public async Task HandleAsync(
    IInboxStore inbox,
    string connectionString,
    string messageId,
    byte[] payload,
    CancellationToken cancellationToken)
{
    const string consumerScope = "orders-projection";

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

    try
    {
        var reserved = await inbox.TryReserveAsync(
            new InboxMessage
            {
                ConsumerScope = consumerScope,
                MessageId = messageId,
                PayloadFingerprint = Convert.ToHexString(SHA256.HashData(payload)),
                State = InboxState.Reserved,
                ReceivedAt = DateTime.UtcNow,
                AttemptCount = 0
            },
            transaction,
            cancellationToken);

        if (!reserved)
        {
            await transaction.RollbackAsync(cancellationToken);
            return; // Already reserved/completed for this consumer scope
        }

        await ApplyBusinessChangesAsync(connection, transaction, payload, cancellationToken); // Application code
        await inbox.MarkCompletedAsync(consumerScope, messageId, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
    catch
    {
        await transaction.RollbackAsync(cancellationToken);
        throw;
    }
}
```

The deduplication key is `(ConsumerScope, MessageId)`, so separate consumers can process the same message independently. If both the stored and incoming payload fingerprints are non-null, providers compare them ordinally; a mismatch throws `InvalidOperationException` and the transaction should be rolled back and investigated. If either fingerprint is null, only the key is checked. A duplicate reservation returns `false` regardless of the existing inbox state.

Inbox deduplication protects effects in the transaction containing the inbox write. It cannot atomically cover a separate database or an external service. Use idempotency keys or another suitable mechanism for such effects.

## Configuration

Options are configured through `AddTransactionalMessaging` and hosting extensions.

| Option group | Defaults |
|---|---|
| `DispatcherOptions` | Batch size 100; lease 2 minutes; publish timeout 30 seconds; polling 1 second; error backoff 10 seconds; concurrency up to 8; worker ID defaults to machine name plus process ID |
| `RetryOptions` | 20 maximum attempts; 1-second initial delay; 5-minute maximum delay; multiplier 2; jitter enabled |
| Outbox `CleanupOptions` | Enabled; retain Published rows 7 days; run hourly; batch size 1,000 |
| `InboxCleanupOptions` | Enabled; retain Completed rows 30 days; run hourly; batch size 1,000 |
| `MessageOptions` | Default payload maximum 256 KiB (configurable up to the 1 MiB hard ceiling); serialized UTF-8 headers maximum 16 KiB; message ID length 128; message type length 256 |

For example, configure cleanup retention with the hosting extensions:

```csharp
builder.Services
    .AddTransactionalMessaging()
    .UsePostgreSql(connectionString)
    .AddDispatcher(options =>
    {
        options.PublishedRetentionPeriod = TimeSpan.FromDays(14);
        options.BatchSize = 500;
    })
    .AddInboxCleanup(options =>
    {
        options.CompletedRetentionPeriod = TimeSpan.FromDays(60);
    });
```

Outbox cleanup deletes only old `Published` rows; it does not recover claims and does not delete `Pending`, `Claimed`, or `DeadLettered` rows. Claim recovery belongs to the dispatcher. Inbox cleanup deletes only old `Completed` records. Set inbox retention longer than the maximum plausible broker redelivery or replay window, or an old duplicate can be processed again after its inbox record is deleted.

## Message validation and ordering metadata

`MessageValidator.Validate` checks required message fields, configured payload/header limits, message ID/type lengths, and the consistency of `OrderingKey` and `OrderingSequence`. Both provider `WriteAsync` methods invoke it before issuing an insert. The default payload threshold is 256 KiB; applications may raise it up to, but not above, the 1 MiB hard ceiling. Header size is measured using the UTF-8 JSON representation stored by the providers. `configureMessage` controls the validator used by the registered stores.

The library persists ordering metadata but the dispatcher does not enforce per-key ordering. Do not rely on `OrderingKey` or `OrderingSequence` alone to preserve event order; implement ordering at the application and transport layers as required.

## Operations, metrics, and recovery

The Hosting package emits these .NET `Meter` counters: `outbox_publish_success_total`, `outbox_publish_failure_total`, `outbox_retry_total`, and `outbox_deadletter_total`. Connect a `MeterListener` or OpenTelemetry metrics exporter to collect them. The dispatcher does not currently expose database backlog gauges; use the following provider-specific query to monitor pending count, oldest pending age, and dead-letter count.

PostgreSQL:

```sql
SELECT
    COUNT(*) FILTER (WHERE state = 0) AS pending_count,
    COALESCE(EXTRACT(EPOCH FROM (CURRENT_TIMESTAMP - MIN(created_at) FILTER (WHERE state = 0))), 0)
        AS oldest_pending_age_seconds,
    COUNT(*) FILTER (WHERE state = 3) AS dead_letter_count
FROM transactional_outbox;
```

SQL Server:

```sql
SELECT
    COUNT_BIG(CASE WHEN [State] = 0 THEN 1 END) AS pending_count,
    COALESCE(DATEDIFF_BIG(SECOND, MIN(CASE WHEN [State] = 0 THEN [CreatedAt] END), SYSUTCDATETIME()), 0)
        AS oldest_pending_age_seconds,
    COUNT_BIG(CASE WHEN [State] = 3 THEN 1 END) AS dead_letter_count
FROM [dbo].[TransactionalOutbox];
```

For a dead-letter, inspect its message identity and last error, correct the publisher or destination issue, and establish whether the destination may already have accepted it. The library has no public dead-letter requeue API. Any manual redrive must be reviewed and performed by an authorized operator in a database transaction, targeting only the intended `DeadLettered` row and verifying exactly one row changed. Preserve the message ID, payload, headers, correlation ID, and causation ID; record existing diagnostics before clearing them, and reset attempts only if the previous attempt history has been retained. Do not redrive during an active claim. Because publication may have succeeded before a crash or timeout, retain consumer inbox records and use destination idempotency where available.

## Sample application

`samples/TransactionalMessaging.Sample` is a .NET 8 console-host sample with an in-memory publisher. It demonstrates an outbox write, hosted dispatch, and inbox duplicate detection; the publisher is for demonstration and does not provide durable broker delivery.

The sample reads `DatabaseProvider` (`SqlServer` by default) and the matching `ConnectionStrings:SqlServer` or `ConnectionStrings:PostgreSql` setting from configuration. Apply the matching outbox and inbox schemas before running it. Supply database credentials through user secrets or environment-specific configuration, not committed settings.

```powershell
dotnet run --project .\samples\TransactionalMessaging.Sample
```

## Build and tests

```powershell
dotnet test .\TransactionalMessaging.sln --framework net8.0
dotnet test .\TransactionalMessaging.sln --framework net10.0
```

The PostgreSQL and SQL Server integration-test projects require dedicated disposable databases. Configure `POSTGRESQL_TEST_CONNECTION` and `SQLSERVER_TEST_CONNECTION` respectively. The integration tests drop/recreate their outbox or inbox tables; SQL Server test cleanup can drop the configured test database. **Never point these tests at production or any database containing data you need.** If a connection variable is unset, that provider's integration tests are skipped. The GitHub Actions workflow starts disposable instances of both databases and runs the suites for both target frameworks.

## Project status and license

This project is released as `1.0.0-rc.4` and remains prerelease software; public APIs may change before a stable 1.0 release. The repository is licensed under the MIT License; see [LICENSE](./LICENSE).
