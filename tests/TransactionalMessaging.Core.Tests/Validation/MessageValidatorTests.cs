using TransactionalMessaging.Core.Exceptions;
using TransactionalMessaging.Core.Models;
using TransactionalMessaging.Core.Options;
using TransactionalMessaging.Core.Validation;
using Xunit;

namespace TransactionalMessaging.Core.Tests.Validation;

public class MessageValidatorTests
{
    private readonly MessageValidator _validator;
    private readonly MessageOptions _options;

    public MessageValidatorTests()
    {
        _options = new MessageOptions();
        _validator = new MessageValidator(_options);
    }

    [Fact]
    public void Validate_ValidMessage_DoesNotThrow()
    {
        var message = CreateValidMessage();

        var exception = Record.Exception(() => _validator.Validate(message));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_NullMessageId_ThrowsValidationException()
    {
        var message = new OutboxMessage
        {
            MessageId = null!,
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("MessageId", exception.Message);
    }

    [Fact]
    public void Validate_EmptyMessageId_ThrowsValidationException()
    {
        var message = new OutboxMessage
        {
            MessageId = "",
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("MessageId", exception.Message);
    }

    [Fact]
    public void Validate_MessageIdTooLong_ThrowsValidationException()
    {
        var message = new OutboxMessage
        {
            MessageId = new string('a', 129),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("MessageId", exception.Message);
        Assert.Contains("maximum length", exception.Message);
    }

    [Fact]
    public void Validate_PayloadExceedsMaxSize_ThrowsValidationException()
    {
        var largePayload = new byte[_options.DefaultMaxPayloadSize + 1];
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = largePayload,
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("Payload", exception.Message);
        Assert.Contains("configured default maximum", exception.Message);
    }

    [Fact]
    public void Validate_HeadersExceedSerializedUtf8ByteLimit_ThrowsValidationException()
    {
        var headers = new Dictionary<string, string> { ["key"] = "é" };
        var serializedSize = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(headers).Length;
        var options = new MessageOptions { MaxHeadersSize = serializedSize - 1 };
        var validator = new MessageValidator(options);
        var message = CreateValidMessage(headers);

        var exception = Assert.Throws<MessageValidationException>(() => validator.Validate(message));

        Assert.Equal(nameof(message.Headers), exception.FieldName);
    }

    [Fact]
    public void Constructor_MaxPayloadSizeAboveHardLimit_Throws()
    {
        var options = new MessageOptions { MaxPayloadSize = 1024 * 1024 + 1 };

        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageValidator(options));
    }

    [Fact]
    public void Validate_OrderingKeyWithoutSequence_ThrowsValidationException()
    {
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            OrderingKey = "wallet:123",
            OrderingSequence = null
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("OrderingSequence", exception.Message);
    }

    [Fact]
    public void Validate_OrderingSequenceWithoutKey_ThrowsValidationException()
    {
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            OrderingKey = null,
            OrderingSequence = 1
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Contains("OrderingKey", exception.Message);
    }

    [Fact]
    public void Validate_BothOrderingKeyAndSequence_DoesNotThrow()
    {
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            OrderingKey = "wallet:123",
            OrderingSequence = 42
        };

        var exception = Record.Exception(() => _validator.Validate(message));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData(OutboxState.Claimed)]
    [InlineData(OutboxState.Published)]
    [InlineData(OutboxState.DeadLettered)]
    public void Validate_NonPendingState_ThrowsValidationException(OutboxState state)
    {
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = state,
            AttemptCount = 0,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Equal(nameof(message.State), exception.FieldName);
        Assert.Contains("Pending", exception.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(100)]
    public void Validate_NonZeroAttemptCount_ThrowsValidationException(int attemptCount)
    {
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            MessageType = "test.event",
            MessageVersion = "1",
            Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/json",
            State = OutboxState.Pending,
            AttemptCount = attemptCount,
            OccurredAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        var exception = Assert.Throws<MessageValidationException>(() => _validator.Validate(message));

        Assert.Equal(nameof(message.AttemptCount), exception.FieldName);
        Assert.Contains("0", exception.Message);
    }

    private static OutboxMessage CreateValidMessage(
        IReadOnlyDictionary<string, string>? headers = null) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        MessageType = "test.event",
        MessageVersion = "1",
        Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
        ContentType = "application/json",
        Headers = headers,
        State = OutboxState.Pending,
        AttemptCount = 0,
        OccurredAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow
    };
}
