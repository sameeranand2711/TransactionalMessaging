using System.Data.Common;
using Npgsql;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Models;

namespace TransactionalMessaging.PostgreSql.Inbox;

/// <summary>
/// PostgreSQL implementation of IInboxStore for message deduplication.
/// SPEC.md section 18 inbox/deduplication.
/// </summary>
public sealed class PostgreSqlInboxStore : IInboxStore
{
    private readonly string _connectionString;

    public PostgreSqlInboxStore(string connectionString)
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
    }

    public async Task<bool> TryReserveAsync(
        InboxMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(transaction);

        var npgsqlTransaction = transaction as NpgsqlTransaction
            ?? throw new ArgumentException("Transaction must be a NpgsqlTransaction.", nameof(transaction));

        // Try to insert the message as Reserved
        // If duplicate key constraint fails, this is a duplicate delivery
        // PostgreSQL ON CONFLICT provides clean duplicate detection
        const string sql = @"
            INSERT INTO transactional_inbox
            (
                consumer_scope, message_id, payload_fingerprint,
                state, received_at, attempt_count
            )
            VALUES
            (
                @consumer_scope, @message_id, @payload_fingerprint,
                @state, @received_at, @attempt_count
            )
            ON CONFLICT (consumer_scope, message_id) DO NOTHING
            RETURNING consumer_scope";

        using var command = new NpgsqlCommand(sql, npgsqlTransaction.Connection, npgsqlTransaction);
        command.Parameters.AddWithValue("consumer_scope", message.ConsumerScope);
        command.Parameters.AddWithValue("message_id", message.MessageId);
        command.Parameters.AddWithValue("payload_fingerprint", (object?)message.PayloadFingerprint ?? DBNull.Value);
        command.Parameters.AddWithValue("state", (int)InboxState.Reserved);
        command.Parameters.AddWithValue("received_at", message.ReceivedAt);
        command.Parameters.AddWithValue("attempt_count", message.AttemptCount);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result != null)
            return true;

        // Use a separate statement so READ COMMITTED sees a competing insert
        // that committed while ON CONFLICT was waiting for it.
        const string fingerprintSql = @"
            SELECT payload_fingerprint
            FROM transactional_inbox
            WHERE consumer_scope = @consumer_scope AND message_id = @message_id
            FOR SHARE";
        using var fingerprintCommand = new NpgsqlCommand(
            fingerprintSql, npgsqlTransaction.Connection, npgsqlTransaction);
        fingerprintCommand.Parameters.AddWithValue("consumer_scope", message.ConsumerScope);
        fingerprintCommand.Parameters.AddWithValue("message_id", message.MessageId);
        var existingFingerprint = await fingerprintCommand.ExecuteScalarAsync(cancellationToken);
        if (existingFingerprint == null)
            throw new InvalidOperationException("The conflicting inbox reservation no longer exists. Retry the transaction.");

        if (message.PayloadFingerprint != null && existingFingerprint is string fingerprint
            && !string.Equals(message.PayloadFingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The message ID is already reserved in this consumer scope with a different payload fingerprint.");
        }

        return false;
    }

    public async Task MarkCompletedAsync(
        string consumerScope,
        string messageId,
        DbTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        var npgsqlTransaction = transaction as NpgsqlTransaction
            ?? throw new ArgumentException("Transaction must be a NpgsqlTransaction.", nameof(transaction));

        const string sql = @"
            UPDATE transactional_inbox
            SET
                state = @state,
                completed_at = @completed_at
            WHERE
                consumer_scope = @consumer_scope
                AND message_id = @message_id";

        using var command = new NpgsqlCommand(sql, npgsqlTransaction.Connection, npgsqlTransaction);
        command.Parameters.AddWithValue("consumer_scope", consumerScope);
        command.Parameters.AddWithValue("message_id", messageId);
        command.Parameters.AddWithValue("state", (int)InboxState.Completed);
        command.Parameters.AddWithValue("completed_at", DateTime.UtcNow);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(
        string consumerScope,
        string messageId,
        string errorSummary,
        DbTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        var npgsqlTransaction = transaction as NpgsqlTransaction
            ?? throw new ArgumentException("Transaction must be a NpgsqlTransaction.", nameof(transaction));

        // Truncate error summary to match schema limit, avoiding splitting surrogate pairs
        const int MaxErrorLength = 2000;
        var truncatedError = BoundStoredValue(errorSummary, MaxErrorLength);

        const string sql = @"
            UPDATE transactional_inbox
            SET
                state = @state,
                last_error = @last_error,
                attempt_count = attempt_count + 1
            WHERE
                consumer_scope = @consumer_scope
                AND message_id = @message_id";

        using var command = new NpgsqlCommand(sql, npgsqlTransaction.Connection, npgsqlTransaction);
        command.Parameters.AddWithValue("consumer_scope", consumerScope);
        command.Parameters.AddWithValue("message_id", messageId);
        command.Parameters.AddWithValue("state", (int)InboxState.Failed);
        command.Parameters.AddWithValue("last_error", truncatedError);

        await command.ExecuteNonQueryAsync(cancellationToken);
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

    public async Task<int> CleanupCompletedAsync(
        DateTime olderThan,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        // SPEC.md section 22 - only delete Completed messages
        const string sql = @"
            DELETE FROM transactional_inbox
            WHERE (consumer_scope, message_id) IN (
                SELECT consumer_scope, message_id
                FROM transactional_inbox
                WHERE
                    state = 1 -- Completed only
                    AND completed_at < @older_than
                LIMIT @batch_size
            )";

        using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("batch_size", batchSize);
        command.Parameters.AddWithValue("older_than", olderThan);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
