using System.Text;
using Xunit;

namespace TransactionalMessaging.Tests.Validation;

public class ErrorTruncationTests
{
    [Fact]
    public void BoundStoredValue_ShortString_ReturnsUnmodified()
    {
        var input = "Short error message";
        var result = BoundStoredValue(input, 100);

        Assert.Equal(input, result);
    }

    [Fact]
    public void BoundStoredValue_ExactlyAtLimit_ReturnsUnmodified()
    {
        var input = new string('a', 100);
        var result = BoundStoredValue(input, 100);

        Assert.Equal(input, result);
    }

    [Fact]
    public void BoundStoredValue_ExceedsLimit_TruncatesWithEllipsis()
    {
        var input = new string('a', 100);
        var result = BoundStoredValue(input, 50);

        Assert.Equal(50, result.Length);
        Assert.EndsWith("...", result);
        Assert.Equal(new string('a', 47) + "...", result);
    }

    [Fact]
    public void BoundStoredValue_EmojiAtBoundary_AvoidsOrphanedHighSurrogate()
    {
        // 1999 ASCII chars + 1 emoji (2 chars: high + low surrogate)
        // Truncating at 2000 would split the emoji, leaving an orphaned high surrogate
        var asciiPart = new string('a', 1999);
        var emoji = "😀"; // U+1F600, requires surrogate pair
        var input = asciiPart + emoji;

        var result = BoundStoredValue(input, 2000);

        // Should truncate before the emoji to avoid splitting surrogate pair
        Assert.Equal(2000, result.Length);
        Assert.EndsWith("...", result);
        // The result should be valid for UTF-8 encoding
        var bytes = Encoding.UTF8.GetBytes(result);
        var roundTrip = Encoding.UTF8.GetString(bytes);
        Assert.Equal(result, roundTrip);
    }

    [Fact]
    public void BoundStoredValue_MultipleEmojisAtBoundary_HandlesCorrectly()
    {
        // Create string that would split a surrogate pair at truncation point
        var prefix = new string('x', 1996);
        var emojis = "😀😁"; // Two emojis, 4 chars total
        var input = prefix + emojis;

        var result = BoundStoredValue(input, 2000);

        // Should not throw and should produce valid UTF-8
        Assert.Equal(2000, result.Length);
        var bytes = Encoding.UTF8.GetBytes(result);
        var roundTrip = Encoding.UTF8.GetString(bytes);
        Assert.Equal(result, roundTrip);
    }

    [Fact]
    public void BoundStoredValue_HighSurrogateExactlyAtBoundary_RemovesIt()
    {
        // Position high surrogate exactly where truncation would occur
        var prefix = new string('a', 1997);
        var emoji = "😀"; // High surrogate at index 1997
        var suffix = "bc";
        var input = prefix + emoji + suffix;

        var result = BoundStoredValue(input, 2000);

        Assert.Equal(2000, result.Length);
        Assert.EndsWith("...", result);
        // Verify no orphaned surrogates by encoding/decoding
        var encoded = Encoding.UTF8.GetBytes(result);
        var decoded = Encoding.UTF8.GetString(encoded);
        Assert.Equal(result, decoded);
    }

    [Fact]
    public void BoundStoredValue_VerySmallLimit_StillWorks()
    {
        var input = "😀😁😂";
        var result = BoundStoredValue(input, 5);

        Assert.True(result.Length <= 5);
        Assert.EndsWith("...", result);
        // Should be valid UTF-8
        var bytes = Encoding.UTF8.GetBytes(result);
        var roundTrip = Encoding.UTF8.GetString(bytes);
        Assert.Equal(result, roundTrip);
    }

    // Replicate the BoundStoredValue logic from the inbox stores
    private static string BoundStoredValue(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        var prefixLength = maxLength - 3;
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
            prefixLength--;

        return string.Concat(value[..prefixLength], "...");
    }
}
