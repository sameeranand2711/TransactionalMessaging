using System.Text.Json;
using TransactionalMessaging.Core.Exceptions;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.Core.Options;

namespace TransactionalMessaging.Core.Validation;

/// <summary>
/// Validates outbox messages against configured size and content limits.
/// </summary>
public sealed class MessageValidator
{
    private readonly MessageOptions _options;

    public MessageValidator(MessageOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));

        if (_options.DefaultMaxPayloadSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DefaultMaxPayloadSize must be positive.");

        if (_options.MaxPayloadSize < _options.DefaultMaxPayloadSize || _options.MaxPayloadSize > 1024 * 1024)
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaxPayloadSize must be at least DefaultMaxPayloadSize and no greater than 1 MiB.");

        if (_options.MaxHeadersSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxHeadersSize must be positive.");
    }

    public void Validate(OutboxMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrWhiteSpace(message.MessageId))
            throw new MessageValidationException("MessageId cannot be null or empty.", nameof(message.MessageId));

        if (message.MessageId.Length > _options.MaxMessageIdLength)
            throw new MessageValidationException(
                $"MessageId exceeds maximum length of {_options.MaxMessageIdLength} characters.",
                nameof(message.MessageId));

        if (string.IsNullOrWhiteSpace(message.MessageType))
            throw new MessageValidationException("MessageType cannot be null or empty.", nameof(message.MessageType));

        if (message.MessageType.Length > _options.MaxMessageTypeLength)
            throw new MessageValidationException(
                $"MessageType exceeds maximum length of {_options.MaxMessageTypeLength} characters.",
                nameof(message.MessageType));

        if (string.IsNullOrWhiteSpace(message.MessageVersion))
            throw new MessageValidationException("MessageVersion cannot be null or empty.", nameof(message.MessageVersion));

        if (message.Payload == null || message.Payload.Length == 0)
            throw new MessageValidationException("Payload cannot be null or empty.", nameof(message.Payload));

        if (message.Payload.Length > _options.DefaultMaxPayloadSize)
            throw new MessageValidationException(
                $"Payload size {message.Payload.Length} bytes exceeds configured default maximum of {_options.DefaultMaxPayloadSize} bytes.",
                nameof(message.Payload));

        if (message.Payload.Length > _options.MaxPayloadSize)
            throw new MessageValidationException(
                $"Payload size {message.Payload.Length} bytes exceeds hard maximum of {_options.MaxPayloadSize} bytes.",
                nameof(message.Payload));

        if (string.IsNullOrWhiteSpace(message.ContentType))
            throw new MessageValidationException("ContentType cannot be null or empty.", nameof(message.ContentType));

        // Validate headers size if present
        if (message.Headers != null)
        {
            var headersSize = JsonSerializer.SerializeToUtf8Bytes(message.Headers).Length;

            if (headersSize > _options.MaxHeadersSize)
                throw new MessageValidationException(
                    $"Total headers size {headersSize} bytes exceeds maximum of {_options.MaxHeadersSize} bytes.",
                    nameof(message.Headers));
        }

        // Validate ordering consistency
        if (message.OrderingKey != null && message.OrderingSequence == null)
            throw new MessageValidationException(
                "OrderingSequence must be provided when OrderingKey is set.",
                nameof(message.OrderingSequence));

        if (message.OrderingSequence != null && string.IsNullOrWhiteSpace(message.OrderingKey))
            throw new MessageValidationException(
                "OrderingKey must be provided when OrderingSequence is set.",
                nameof(message.OrderingKey));

        // Validate lifecycle state for new messages
        if (message.State != OutboxState.Pending)
            throw new MessageValidationException(
                "New outbox messages must be in Pending state. Other states are managed by the dispatcher.",
                nameof(message.State));

        if (message.AttemptCount != 0)
            throw new MessageValidationException(
                "New outbox messages must have AttemptCount of 0. Attempt tracking is managed by the dispatcher.",
                nameof(message.AttemptCount));
    }
}
