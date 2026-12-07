namespace SnatIpOperator.Firewall;

/// <summary>
/// Gewünschte SNAT-Regel: Traffic aus <see cref="SourceCidr"/> Richtung <see cref="Target"/>
/// wird auf <see cref="TranslatedIp"/> übersetzt.
/// </summary>
public sealed record SnatRuleSpec(RuleMarker Marker, string SourceCidr, string Target, string TranslatedIp);

/// <summary>
/// Vom Operator verwaltete Regel, wie sie auf der Firewall existiert.
/// </summary>
public sealed record SnatRule(string Id, RuleMarker Marker, string SourceCidr, string Target, string TranslatedIp, bool Enabled);

/// <summary>
/// Abstraktion der Firewall. Implementierungen müssen thread-safe sein.
/// </summary>
public interface ISnatProvider
{
    /// <summary>Alle Regeln, deren Beschreibung eine gültige <see cref="RuleMarker"/> trägt.</summary>
    Task<IReadOnlyList<SnatRule>> ListManagedRulesAsync(CancellationToken cancellationToken);

    Task<SnatRule> CreateRuleAsync(SnatRuleSpec spec, CancellationToken cancellationToken);

    Task<SnatRule> UpdateRuleAsync(string id, SnatRuleSpec spec, CancellationToken cancellationToken);

    Task DeleteRuleAsync(string id, CancellationToken cancellationToken);
}
