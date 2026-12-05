using Microsoft.Data.SqlClient;
using TransactionalMessaging.Core.Exceptions;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.SqlServer.Outbox;
using Xunit;

namespace TransactionalMessaging.SqlServer.IntegrationTests.Outbox;

/// <summary>
/// Integration tests for SqlServerOutboxStore.
/// CRITICAL: These tests verify the core invariant from SPEC.md section 25:
/// "A rolled-back business transaction exposes no publishable outbox message."
/// "A committed business transaction with an outbox insert retains durable publication intent."
/// </summary>
public class SqlServerOutboxStoreTests : IDisposable
{
    private readonly string _connectionString;
    private readonly SqlServerOutboxStore _store;
    private bool _schemaCreated;

    public SqlServerOutboxStoreTests()
    {
        // Use LocalDB or configurable connection string
        _connectionString = Environment.GetEnvironmentVariable("SQLSERVER_TEST_CONNECTION")
            ?? "Server=(localdb)\\mssqllocaldb;Database=TransactionalMessagingTests;Integrated Security=true;TrustServerCertificate=true";

        _store = new SqlServerOutboxStore(_connectionString);
    }

    [RequiresSqlServer]
    public async Task WriteAsync_WithCommittedTransaction_PersistsMessage()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();

        await _store.WriteAsync(message, transaction);
        await transaction.CommitAsync();

        // Verify message was persisted
        var exists = await MessageExistsAsync(message.MessageId);
        Assert.True(exists, "Message should exist after committed transaction");
    }

    [RequiresSqlServer]
    public async Task WriteAsync_WithRolledBackTransaction_DoesNotPersistMessage()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();

        await _store.WriteAsync(message, transaction);
        await transaction.RollbackAsync();

        // Verify message was NOT persisted - CRITICAL invariant
        var exists = await MessageExistsAsync(message.MessageId);
        Assert.False(exists, "Message should NOT exist after rolled-back transaction");
    }

    [RequiresSqlServer]
    public async Task ClaimBatchAsync_WithPendingMessages_ClaimsSuccessfully()
    {
        await EnsureSchemaAsync();

        // Insert pending messages
        var message1 = CreateTestMessage();
        var message2 = CreateTestMessage();
        await InsertMessageAsync(message1);
        await InsertMessageAsync(message2);

        var result = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "test-worker",
            10,
            TimeSpan.FromMinutes(2));

        Assert.Equal(2, result.Messages.Count);
        Assert.NotEmpty(result.ClaimToken);
        Assert.Equal("test-worker", result.WorkerId);
    }

    [RequiresSqlServer]
    public async Task MarkPublishedAsync_WithValidClaimToken_ReturnsTrue()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();
        await InsertMessageAsync(message);

        var claimResult = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "test-worker",
            1,
            TimeSpan.FromMinutes(2));

        var claimed = claimResult.Messages.First();
        var success = await _store.MarkPublishedAsync(
            claimed.MessageId,
            claimResult.ClaimToken,
            DateTime.UtcNow);

        Assert.True(success);
    }

    [RequiresSqlServer]
    public async Task MarkPublishedAsync_WithInvalidClaimToken_ReturnsFalse()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();
        await InsertMessageAsync(message);

        var claimResult = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "test-worker",
            1,
            TimeSpan.FromMinutes(2));

        var claimed = claimResult.Messages.First();

        // Use wrong claim token - should fail due to fencing
        var success = await _store.MarkPublishedAsync(
            claimed.MessageId,
            "wrong-token",
            DateTime.UtcNow);

        Assert.False(success, "Should fail with invalid claim token - fencing protection");
    }

    [RequiresSqlServer]
    public async Task ClaimBatchAsync_ReclaimsExpiredLeaseAndFencesPreviousOwner()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();
        await InsertMessageAsync(message);

        var initialClaim = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "worker-a",
            1,
            TimeSpan.FromMinutes(2));
        var originallyClaimed = Assert.Single(initialClaim.Messages);

        var activeClaimAttempt = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "worker-b",
            1,
            TimeSpan.FromMinutes(2));
        Assert.Empty(activeClaimAttempt.Messages);

        await ExpireLeaseAsync(message.MessageId);

        var reclaimed = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "worker-b",
            1,
            TimeSpan.FromMinutes(2));
        var reclaimedMessage = Assert.Single(reclaimed.Messages);

        Assert.NotEqual(initialClaim.ClaimToken, reclaimed.ClaimToken);
        Assert.Equal(originallyClaimed.MessageId, reclaimedMessage.MessageId);
        Assert.Equal(originallyClaimed.Payload, reclaimedMessage.Payload);
        Assert.Equal(originallyClaimed.CorrelationId, reclaimedMessage.CorrelationId);
        Assert.Equal(originallyClaimed.CausationId, reclaimedMessage.CausationId);

        Assert.False(await _store.MarkPublishedAsync(
            message.MessageId, initialClaim.ClaimToken, DateTime.UtcNow));
        Assert.False(await _store.ScheduleRetryAsync(
            message.MessageId, initialClaim.ClaimToken, DateTime.UtcNow, 1, "stale", "stale"));
        Assert.False(await _store.MoveToDeadLetterAsync(
            message.MessageId, initialClaim.ClaimToken, "stale", "stale"));
        Assert.False(await _store.RenewLeaseAsync(
            message.MessageId, initialClaim.ClaimToken, DateTime.UtcNow.AddMinutes(2)));

        Assert.True(await _store.MarkPublishedAsync(
            message.MessageId, reclaimed.ClaimToken, DateTime.UtcNow));

        var afterPublication = await _store.ClaimBatchAsync(
            DateTime.UtcNow.AddMinutes(3),
            "worker-c",
            1,
            TimeSpan.FromMinutes(2));
        Assert.Empty(afterPublication.Messages);
    }

    [RequiresSqlServer]
    public async Task ClaimBatchAsync_DoesNotClaimPendingMessageBeforeScheduledTime()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage(DateTime.UtcNow.AddHours(1));
        await InsertMessageAsync(message);

        var result = await _store.ClaimBatchAsync(
            DateTime.UtcNow,
            "test-worker",
            1,
            TimeSpan.FromMinutes(2));

        Assert.Empty(result.Messages);
    }

    [RequiresSqlServer]
    public async Task WriteAsync_InvalidMessage_IsRejectedBeforeInsert()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage(messageId: "");
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();

        await Assert.ThrowsAsync<MessageValidationException>(
            () => _store.WriteAsync(message, transaction));
    }

    [RequiresSqlServer]
    public async Task MoveToDeadLetterAsync_IncrementsFinalAttemptCount()
    {
        await EnsureSchemaAsync();

        var message = CreateTestMessage();
        await InsertMessageAsync(message);
        var claim = await _store.ClaimBatchAsync(
            DateTime.UtcNow, "test-worker", 1, TimeSpan.FromMinutes(2));
        Assert.Single(claim.Messages);

        Assert.True(await _store.MoveToDeadLetterAsync(
            message.MessageId, claim.ClaimToken, "PERMANENT", "terminal failure"));
        Assert.Equal(1, await GetAttemptCountAsync(message.MessageId));
    }

    private static OutboxMessage CreateTestMessage(DateTime? nextAttemptAt = null, string? messageId = null) => new()
    {
        MessageId = messageId ?? Guid.NewGuid().ToString("N"),
        MessageType = "test.event",
        MessageVersion = "1",
        Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
        ContentType = "application/json",
        CorrelationId = Guid.NewGuid().ToString("N"),
        CausationId = Guid.NewGuid().ToString("N"),
        State = OutboxState.Pending,
        AttemptCount = 0,
        NextAttemptAt = nextAttemptAt,
        OccurredAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow
    };

    private async Task ExpireLeaseAsync(string messageId)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var command = new SqlCommand(
            "UPDATE [dbo].[TransactionalOutbox] SET [ClaimedUntil] = @ExpiredAt WHERE [MessageId] = @MessageId",
            connection);
        command.Parameters.AddWithValue("@ExpiredAt", DateTime.UtcNow.AddMinutes(-1));
        command.Parameters.AddWithValue("@MessageId", messageId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task InsertMessageAsync(OutboxMessage message)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await _store.WriteAsync(message, transaction);
        await transaction.CommitAsync();
    }

    private async Task<bool> MessageExistsAsync(string messageId)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var command = new SqlCommand(
            "SELECT COUNT(1) FROM [dbo].[TransactionalOutbox] WHERE [MessageId] = @MessageId",
            connection);
        command.Parameters.AddWithValue("@MessageId", messageId);
        var count = (int)(await command.ExecuteScalarAsync() ?? 0);
        return count > 0;
    }

    private async Task<int> GetAttemptCountAsync(string messageId)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using var command = new SqlCommand(
            "SELECT [AttemptCount] FROM [dbo].[TransactionalOutbox] WHERE [MessageId] = @MessageId",
            connection);
        command.Parameters.AddWithValue("@MessageId", messageId);
        return (int)(await command.ExecuteScalarAsync() ?? -1);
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

        // Drop and recreate table for clean test state
        using var dropCmd = new SqlCommand(
            "IF OBJECT_ID('[dbo].[TransactionalOutbox]', 'U') IS NOT NULL DROP TABLE [dbo].[TransactionalOutbox]",
            connection);
        await dropCmd.ExecuteNonQueryAsync();

        // Read and execute schema script
        var schemaPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "TransactionalMessaging.SqlServer", "Schema", "Outbox.sql");

        if (File.Exists(schemaPath))
        {
            var schema = await File.ReadAllTextAsync(schemaPath);
            using var createCmd = new SqlCommand(schema, connection);
            await createCmd.ExecuteNonQueryAsync();
        }
        else
        {
            throw new InvalidOperationException($"Schema file not found: {schemaPath}");
        }

        _schemaCreated = true;
    }

    public void Dispose()
    {
        var connectionStringBuilder = new SqlConnectionStringBuilder(_connectionString);
        var databaseName = connectionStringBuilder.InitialCatalog;
        connectionStringBuilder.InitialCatalog = "master";

        using var connection = new SqlConnection(connectionStringBuilder.ConnectionString);
        connection.Open();

        using var cmd = new SqlCommand(
            @"IF DB_ID(@DatabaseName) IS NOT NULL
              BEGIN
                  DECLARE @DropDatabase nvarchar(max) =
                      N'ALTER DATABASE ' + QUOTENAME(@DatabaseName) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@DatabaseName);
                  EXEC sp_executesql @DropDatabase;
              END",
            connection);
        cmd.Parameters.AddWithValue("@DatabaseName", databaseName);
        cmd.ExecuteNonQuery();
    }
}
