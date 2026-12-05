namespace TransactionalMessaging.Core.Options;

/// <summary>
/// Configuration options for message size limits and validation.
/// Defaults follow SPEC.md section 10 safety limits.
/// </summary>
public sealed class MessageOptions
{
    /// <summary>
    /// Maximum payload size accepted by the validator by default.
    /// May be configured up to MaxPayloadSize. Default: 256 KiB.
    /// </summary>
    public int DefaultMaxPayloadSize { get; set; } = 256 * 1024;

    /// <summary>
    /// Hard library ceiling for payload size in bytes. Must be between
    /// DefaultMaxPayloadSize and 1 MiB. Default: 1 MiB.
    /// </summary>
    public int MaxPayloadSize { get; set; } = 1024 * 1024;

    /// <summary>
    /// Maximum size of headers after JSON serialization as UTF-8 bytes.
    /// Default: 16 KiB
    /// </summary>
    public int MaxHeadersSize { get; set; } = 16 * 1024;

    /// <summary>
    /// Maximum length for MessageId.
    /// Default: 128 characters
    /// </summary>
    public int MaxMessageIdLength { get; set; } = 128;

    /// <summary>
    /// Maximum length for MessageType.
    /// Default: 256 characters
    /// </summary>
    public int MaxMessageTypeLength { get; set; } = 256;
}
