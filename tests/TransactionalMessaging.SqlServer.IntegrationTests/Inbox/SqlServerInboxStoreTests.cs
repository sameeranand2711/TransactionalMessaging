using Microsoft.Data.SqlClient;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.SqlServer.Inbox;
using Xunit;

namespace TransactionalMessaging.SqlServer.IntegrationTests.Inbox;

/// <summary>
/// Integration tests for SqlServerInboxStore.
/// CRITICAL: These tests verify inbox deduplication contract from SPEC.md section 18:
/// "Duplicate message delivery is detected and suppressed within the business transaction."
/// </summary>
public class SqlServerInboxStoreTests : IDisposable
{
    private readonly string _connectionString;
    private readonly SqlServerInboxStore _store;
    private bool _schemaCreated;

    public SqlServerInboxStoreTests()
    {
        _connectionString = Environment.GetEnvironmentVariable("SQLSERVER_TEST_CONNECTION")
            ?? "Server=(localdb)\\mssqllocaldb;Database=TransactionalMessagingTests;Integrated Security=true;TrustServerCertificate=true";

        _store = new SqlServerInboxStore(_connectionString);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_FirstDelivery_ReturnsTrue()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();

        var isNew = await _store.TryReserveAsync(message, transaction);

        Assert.True(isNew, "First delivery should be reserved successfully");
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_DuplicateDelivery_ReturnsFalse()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        // First delivery
        using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            await _store.TryReserveAsync(message, transaction);
            await transaction.CommitAsync();
        }

        // Duplicate delivery - same ConsumerScope and MessageId
        using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            var isNew = await _store.TryReserveAsync(message, transaction);

            Assert.False(isNew, "Duplicate delivery should be rejected");
        }
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_WithRolledBackTransaction_DoesNotPersist()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        // Reserve but rollback
        using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            await _store.TryReserveAsync(message, transaction);
            await transaction.RollbackAsync();
        }

        // Same message should be reservable again
        using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            var isNew = await _store.TryReserveAsync(message, transaction);

            Assert.True(isNew, "Rolled-back reservation should not prevent future delivery");
        }
    }

    [RequiresSqlServer]
    public async Task MarkCompletedAsync_AfterReservation_UpdatesState()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        // Reserve
        using (var transaction = connection.BeginTransaction())
        {
            await _store.TryReserveAsync(message, transaction);
            await transaction.CommitAsync();
        }

        // Complete
        using (var transaction = connection.BeginTransaction())
        {
            await _store.MarkCompletedAsync(
                message.ConsumerScope,
                message.MessageId,
                transaction);

            await transaction.CommitAsync();
        }

        // Verify state is Completed
        var state = await GetInboxStateAsync(message.ConsumerScope, message.MessageId);
        Assert.Equal(InboxState.Completed, state);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_DifferentFingerprint_Throws()
    {
        await VerifyDuplicateFingerprintAsync("original", "different", true);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_FingerprintCaseDifference_Throws()
    {
        await VerifyDuplicateFingerprintAsync("abc", "ABC", true);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_MissingIncomingFingerprint_ReturnsFalse()
    {
        await VerifyDuplicateFingerprintAsync("original", null, false);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_MissingStoredFingerprint_ReturnsFalse()
    {
        await VerifyDuplicateFingerprintAsync(null, "incoming", false);
    }

    [RequiresSqlServer]
    public async Task TryReserveAsync_BothFingerprintsMissing_ReturnsFalse()
    {
        await VerifyDuplicateFingerprintAsync(null, null, false);
    }

    private async Task VerifyDuplicateFingerprintAsync(
        string? storedFingerprint, string? incomingFingerprint, bool expectMismatch)
    {
        await EnsureSchemaAsync();
        var messageId = Guid.NewGuid().ToString("N");
        InboxMessage Message(string? fingerprint) => new()
        {
            ConsumerScope = "fingerprint-consumer",
            MessageId = messageId,
            PayloadFingerprint = fingerprint,
            ReceivedAt = DateTime.UtcNow
        };

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.True(await _store.TryReserveAsync(Message(storedFingerprint), transaction));
            await _store.MarkCompletedAsync("fingerprint-consumer", messageId, transaction);
            await transaction.CommitAsync();
        }

        using (var transaction = connection.BeginTransaction())
        {
            if (expectMismatch)
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => _store.TryReserveAsync(Message(incomingFingerprint), transaction));
            else
                Assert.False(await _store.TryReserveAsync(Message(incomingFingerprint), transaction));
            await transaction.RollbackAsync();
        }

        // A rejected duplicate must leave the original reservation intact.
        using (var transaction = connection.BeginTransaction())
        {
            Assert.False(await _store.TryReserveAsync(Message(storedFingerprint), transaction));
        }
        Assert.Equal(InboxState.Completed, await GetInboxStateAsync("fingerprint-consumer", messageId));
    }

    private static InboxMessage CreateTestMessage() => new()
    {
        ConsumerScope = "test-consumer",
        MessageId = Guid.NewGuid().ToString("N"),
        PayloadFingerprint = Guid.NewGuid().ToString("N"),
        State = InboxState.Reserved,
        ReceivedAt = DateTime.UtcNow,
        AttemptCount = 0
    };

    private async Task<InboxState> GetInboxStateAsync(string consumerScope, string messageId)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var command = new SqlCommand(
            "SELECT [State] FROM [dbo].[TransactionalInbox] WHERE [ConsumerScope] = @ConsumerScope AND [MessageId] = @MessageId",
            connection);
        command.Parameters.AddWithValue("@ConsumerScope", consumerScope);
        command.Parameters.AddWithValue("@MessageId", messageId);
        var state = (int)(await command.ExecuteScalarAsync() ?? -1);
        return (InboxState)state;
    }

    private async Task EnsureSchemaAsync()
    {
        if (_schemaCreated) return;

        var connectionStringBuilder = new SqlConnectionStringBuilder(_connectionString);
        var databaseName = connectionStringBuilder.InitialCatalog;
        connectionStringBuilder.InitialCatalog = "master";
        using (var masterConnection = new SqlConnection(connectionStringBuilder.ConnectionString))
        {
            await masterConnection.OpenAsync();
            using var checkCmd = new SqlCommand(
                @"IF DB_ID(@DatabaseName) IS NULL
                  BEGIN
                      DECLARE @CreateDatabase nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@DatabaseName);
                      EXEC sp_executesql @CreateDatabase;
                  END",
                masterConnection);
            checkCmd.Parameters.AddWithValue("@DatabaseName", databaseName);
            await checkCmd.ExecuteNonQueryAsync();
        }

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        // Drop and recreate tables for clean test state
        using (var dropCmd = new SqlCommand(
            @"IF OBJECT_ID('[dbo].[TransactionalInbox]', 'U') IS NOT NULL DROP TABLE [dbo].[TransactionalInbox];
              IF OBJECT_ID('[dbo].[TransactionalOutbox]', 'U') IS NOT NULL DROP TABLE [dbo].[TransactionalOutbox]",
            connection))
        {
            await dropCmd.ExecuteNonQueryAsync();
        }

        // Create outbox first (no FK dependency, but keep consistent)
        var outboxSchemaPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "TransactionalMessaging.SqlServer", "Schema", "Outbox.sql");

        if (File.Exists(outboxSchemaPath))
        {
            var schema = await File.ReadAllTextAsync(outboxSchemaPath);
            using var createCmd = new SqlCommand(schema, connection);
            await createCmd.ExecuteNonQueryAsync();
        }

        // Create inbox
        var inboxSchemaPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "TransactionalMessaging.SqlServer", "Schema", "Inbox.sql");

        if (File.Exists(inboxSchemaPath))
        {
            var schema = await File.ReadAllTextAsync(inboxSchemaPath);
            using var createCmd = new SqlCommand(schema, connection);
            await createCmd.ExecuteNonQueryAsync();
        }
        else
        {
            throw new InvalidOperationException($"Schema file not found: {inboxSchemaPath}");
        }

        _schemaCreated = true;
    }

    public void Dispose()
    {
        // Cleanup handled by outbox tests
    }
}
