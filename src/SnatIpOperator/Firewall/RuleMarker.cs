using System.Diagnostics.CodeAnalysis;

namespace SnatIpOperator.Firewall;

/// <summary>
/// Kennzeichnung einer Regel in ihrem Beschreibungsfeld:
/// <c>k8s-snat:&lt;cluster&gt;:&lt;namespace&gt;:&lt;allocation-uid&gt;</c>.
/// Nur Regeln mit dieser Markierung fasst der Operator an.
/// </summary>
public sealed record RuleMarker(string Cluster, string Namespace, string AllocationUid)
{
    public const string Prefix = "k8s-snat:";

    public static bool TryParse([NotNullWhen(true)] string? description, [NotNullWhen(true)] out RuleMarker? marker)
    {
        marker = null;
        if (description is null || !description.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = description[Prefix.Length..].Split(':');
        if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
        {
            return false;
        }

        marker = new RuleMarker(parts[0], parts[1], parts[2]);
        return true;
    }

    public override string ToString()
    {
        return $"{Prefix}{Cluster}:{Namespace}:{AllocationUid}";
    }
}
