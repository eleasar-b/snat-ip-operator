using System.Globalization;
using System.Text.RegularExpressions;

namespace SnatIpOperator.Allocation;

/// <summary>
/// Parses a subset of the Go duration format (h, m, s), e.g. "720h" or "1h30m".
/// </summary>
public static partial class GoDuration
{
    public static TimeSpan Parse(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var matches = Part().Matches(text);
        if (matches.Count == 0 || string.Concat(matches.Select(m => m.Value)) != text)
        {
            throw new FormatException($"'{text}' is not a valid duration (allowed units: h, m, s).");
        }

        var total = TimeSpan.Zero;
        foreach (Match match in matches)
        {
            var value = double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);
            total += match.Groups["unit"].Value switch
            {
                "h" => TimeSpan.FromHours(value),
                "m" => TimeSpan.FromMinutes(value),
                _ => TimeSpan.FromSeconds(value),
            };
        }

        return total;
    }

    [GeneratedRegex(@"(?<value>[0-9]+(\.[0-9]+)?)(?<unit>h|m|s)")]
    private static partial Regex Part();
}
