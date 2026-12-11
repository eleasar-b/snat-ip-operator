using System.Globalization;
using System.Text.Json.Nodes;

namespace SnatIpOperator.Firewall;

internal static class JsonNodeExtensions
{
    public static string? AsString(this JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public static bool? AsBool(this JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
    }

    public static int? AsInt(this JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<string>(out var text) && int.TryParse(text, CultureInfo.InvariantCulture, out number) ? number : null;
    }
}
