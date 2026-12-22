using System.Globalization;
using System.Text.RegularExpressions;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.Flywheel.Dashboard;

internal static partial class LogMessageTimestamps
{
    // Require a complete date, time, and explicit offset. Never guess the meaning of
    // unqualified dates, epoch-looking numbers, or identifiers inside message text.
    [GeneratedRegex(@"(?<![\w.+-])\d{4}-\d{2}-\d{2}[Tt ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?[ ]*(?:Z|UTC(?:[+-]\d{2}:?\d{2})?|[+-]\d{2}:?\d{2})(?![\w:+-]|\.\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex TimestampPattern();

    public static string Convert(string message, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(message, "input");
        if (message.Length < 20)
            return message;

        var output = new PooledStringBuilder(stackalloc char[256]);
        try
        {
            int copied = 0;
            Span<char> buffer = stackalloc char[33];
            foreach (ValueMatch match in TimestampPattern().EnumerateMatches(message))
            {
                ReadOnlySpan<char> stamp = message.AsSpan(match.Index, match.Length);
                if (!TryConvert(stamp, zone, buffer, out int precision, out bool utcLabel))
                    continue;

                output.Append(message.AsSpan(copied, match.Index - copied));
                output.Append(buffer[..precision]);
                if (utcLabel)
                    output.Append(" UTC");
                output.Append(buffer[27..]);
                copied = match.Index + match.Length;
            }

            if (copied == 0)
                return message;

            output.Append(message.AsSpan(copied));
            return output.ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return message;
        }
        finally
        {
            output.Dispose(clear: true);
        }
    }

    private static bool TryConvert(ReadOnlySpan<char> stamp, TimeZoneInfo zone, Span<char> buffer, out int precision, out bool utcLabel)
    {
        // Normalize only the separator and offset for the invariant parser.
        precision = 19;
        if (stamp[precision] == '.')
        {
            precision++;
            while (char.IsDigit(stamp[precision]))
                precision++;
        }

        stamp[..precision].CopyTo(buffer);
        buffer[10] = 'T';
        ReadOnlySpan<char> offset = stamp[precision..].TrimStart();
        utcLabel = offset.StartsWith("UTC", StringComparison.OrdinalIgnoreCase);
        if (utcLabel)
            offset = offset[3..];

        Span<char> target = buffer.Slice(precision, 6);
        if (offset.Length <= 1)
            "+00:00".CopyTo(target);
        else if (offset.Length == 5)
        {
            offset[..3].CopyTo(target);
            target[3] = ':';
            offset[3..].CopyTo(target[4..]);
        }
        else
            offset.CopyTo(target);

        if (!DateTimeOffset.TryParse(buffer[..(precision + 6)], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset instant))
            return false;

        // Round-trip format always includes seven fractional digits followed by the six-character offset.
        DateTimeOffset local = TimeZoneInfo.ConvertTime(instant, zone);
        if (!local.TryFormat(buffer, out _, "O", CultureInfo.InvariantCulture))
            return false;

        buffer[10] = stamp[10];
        return true;
    }
}
