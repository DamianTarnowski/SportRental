using System.Globalization;
using System.Text;
using SportRental.Shared.Time;

namespace SportRental.Shared.Formatting;

/// <summary>RFC 5545 formatting shared by shop feeds and individual rental downloads.</summary>
public static class CalendarText
{
    public static string Timestamp(DateTime date) =>
        PolishRentalTime.NormalizeUtc(date).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    public static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace(";", "\\;", StringComparison.Ordinal)
             .Replace(",", "\\,", StringComparison.Ordinal)
             .Replace("\r\n", "\\n", StringComparison.Ordinal)
             .Replace("\r", "\\n", StringComparison.Ordinal)
             .Replace("\n", "\\n", StringComparison.Ordinal);

    public static void AppendLine(StringBuilder target, string line)
    {
        // A continuation space is part of the 75-byte limit. Slice once per
        // physical line, always at a Unicode scalar boundary.
        var start = 0;
        var index = 0;
        var bytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 75)
            {
                target.Append(line.AsSpan(start, index - start)).Append("\r\n ");
                start = index;
                bytes = 1;
            }
            bytes += rune.Utf8SequenceLength;
            index += rune.Utf16SequenceLength;
        }
        target.Append(line.AsSpan(start)).Append("\r\n");
    }
}
