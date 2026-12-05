# TransactionalMessaging

TransactionalMessaging is a .NET library for implementing the transactional outbox and inbox patterns with SQL Server or PostgreSQL. It stores publication intent in the same local database transaction as business state, dispatches messages through an application-provided publisher, and lets consumers deduplicate deliveries in their own database transactions.

## Guarantees and limitations

- **Atomic outbox write:** committing the business transaction also commits the outbox row; rolling it back removes both.
- **At-least-once publication:** a dispatcher can publish successfully and crash before recording that acknowledgement. Once its lease expires, another dispatcher can reclaim and publish the same message again.
- **Recoverable claims:** due `Pending` messages and `Claimed` messages with expired leases are eligible for claiming. Claiming is atomic and uses provider-specific row locking. Reclaiming replaces the claim token; state changes from an old owner are rejected after a new claim is established.
- **Stable redelivery identity:** reclaiming updates claim/lease fields, not the message ID, type, version, payload, headers, correlation ID, or causation ID stored in the row.
- **Inbox deduplication:** a consumer can reserve `(ConsumerScope, MessageId)` in the same transaction as its database effects. This prevents a repeated delivery from committing those effects twice while the inbox record is retained.

This is not exactly-once publication. Fencing cannot undo an external publish already performed by an expired worker. External effects such as payments also need destination-supported idempotency. The library does not provide a broker, distributed transactions, automatic schema migration, or message ordering guarantees. `OrderingKey` and `OrderingSequence` are persisted metadata; they do not serialize publication.

## Projects and installation

The repository contains four package projects:

| Package | Purpose |
|---|---|
| `TransactionalMessaging.Core` | Message contracts, serializer, options, validation, and store abstractions |
| `TransactionalMessaging.SqlServer` | SQL Server outbox and inbox stores |
| `TransactionalMessaging.PostgreSql` | PostgreSQL outbox and inbox stores |
| `TransactionalMessaging.Hosting` | Background dispatcher and outbox/inbox cleanup services |

Target frameworks are .NET 8 and .NET 10. Install Core, one database provider, and Hosting when using the background services. The package IDs must be available from your configured NuGet feed:

```powershell
dotnet add package TransactionalMessaging.Core
dotnet add package TransactionalMessaging.PostgreSql # or TransactionalMessaging.SqlServer
dotnet add package TransactionalMessaging.Hosting
```

When developing from this checkout instead, add project references to the corresponding projects under `src/`.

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

`OutboxMessage.Payload` is a byte array. Core registers `IMessageSerializer` with a UTF-8 JSON implementation by default; applications can also serialize payloads themselves. `MessageValidator` is available for application-side checks. The store's `WriteAsync` method does not invoke it automatically.

## Publisher contract and delivery lifecycle

Implement `IMessagePublisher.PublishAsync` to map an `OutboxMessage` to your transport. Return `PublicationResult.Succeeded(message.MessageId)` after the transport acknowledges publication. For a known failure, return `PublicationResult.Failed(message.MessageId, errorCode, errorMessage, isRetryable)`. The dispatcher uses the retryable flag; unexpected exceptions are also treated as retryable.

The dispatcher claims a bounded batch, publishes outside the database transaction, and completes each message using its claim token. On retryable failures it schedules a retry with exponential backoff and jitter; non-retryable failures or exhausted attempts are moved to `DeadLettered`. The default maximum is 20 attempts. Dead-lettered messages are retained for operator inspection.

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
| `DispatcherOptions` | Batch size 100; lease 2 minutes; polling 1 second; error backoff 10 seconds; concurrency up to 8; worker ID defaults to machine name plus process ID |
| `RetryOptions` | 20 maximum attempts; 1-second initial delay; 5-minute maximum delay; multiplier 2; jitter enabled |
| Outbox `CleanupOptions` | Enabled; retain Published rows 7 days; run hourly; batch size 1,000 |
| `InboxCleanupOptions` | Enabled; retain Completed rows 30 days; run hourly; batch size 1,000 |
| `MessageOptions` | Maximum payload 1 MiB; maximum headers 16 KiB; message ID length 128; message type length 256 |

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

`MessageValidator.Validate` checks required message fields, configured payload/header limits, message ID/type lengths, and the consistency of `OrderingKey` and `OrderingSequence`. It is registered by Core but, like serialization, must be called by application code if desired; writing directly to an outbox store does not automatically invoke it.

The library persists ordering metadata but the dispatcher does not enforce per-key ordering. Do not rely on `OrderingKey` or `OrderingSequence` alone to preserve event order; implement ordering at the application and transport layers as required.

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

The PostgreSQL and SQL Server integration-test projects require dedicated disposable databases. Configure `POSTGRESQL_TEST_CONNECTION` and `SQLSERVER_TEST_CONNECTION` respectively. The integration tests drop/recreate their outbox or inbox tables; SQL Server test cleanup can drop the configured test database. **Never point these tests at production or any database containing data you need.** If the connection variable is unset, the corresponding integration tests are skipped.

## Project status and license

The API is under active development and may change before a stable 1.0 release. No license is specified in this repository; contact the repository owner for licensing terms.
