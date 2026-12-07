namespace SnatIpOperator.Firewall;

/// <summary>
/// Desired SNAT rule: traffic from <see cref="SourceCidr"/> towards <see cref="Target"/>
/// is translated to <see cref="TranslatedIp"/>.
/// </summary>
public sealed record SnatRuleSpec(RuleMarker Marker, string SourceCidr, string Target, string TranslatedIp);

/// <summary>
/// A rule managed by the operator, as it exists on the firewall.
/// </summary>
public sealed record SnatRule(string Id, RuleMarker Marker, string SourceCidr, string Target, string TranslatedIp, bool Enabled);

/// <summary>
/// Firewall abstraction. Implementations must be thread-safe.
/// </summary>
public interface ISnatProvider
{
    /// <summary>All rules whose description carries a valid <see cref="RuleMarker"/>.</summary>
    Task<IReadOnlyList<SnatRule>> ListManagedRulesAsync(CancellationToken cancellationToken);

    Task<SnatRule> CreateRuleAsync(SnatRuleSpec spec, CancellationToken cancellationToken);

    Task<SnatRule> UpdateRuleAsync(string id, SnatRuleSpec spec, CancellationToken cancellationToken);

    Task DeleteRuleAsync(string id, CancellationToken cancellationToken);
}
