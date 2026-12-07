using System.Collections.Concurrent;
using System.Globalization;

namespace SnatIpOperator.Firewall.Fake;

/// <summary>
/// Provider ohne Firewall, für Tests und für einen Trockenlauf im Cluster.
/// Regeln leben nur im Speicher und gehen beim Neustart verloren.
/// </summary>
public sealed class InMemorySnatProvider : ISnatProvider
{
    private readonly ConcurrentDictionary<string, SnatRule> rules = new();
    private int nextId;

    public IReadOnlyCollection<SnatRule> AllRules => rules.Values.ToList();

    public Task<IReadOnlyList<SnatRule>> ListManagedRulesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SnatRule> result = rules.Values.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        return Task.FromResult(result);
    }

    public Task<SnatRule> CreateRuleAsync(SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var id = Interlocked.Increment(ref nextId).ToString("D4", CultureInfo.InvariantCulture);
        var rule = new SnatRule(id, spec.Marker, spec.SourceCidr, spec.Target, spec.TranslatedIp, true);
        rules[id] = rule;
        return Task.FromResult(rule);
    }

    public Task<SnatRule> UpdateRuleAsync(string id, SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (!rules.ContainsKey(id))
        {
            throw new SnatProviderException($"Regel {id} existiert nicht.");
        }

        var rule = new SnatRule(id, spec.Marker, spec.SourceCidr, spec.Target, spec.TranslatedIp, true);
        rules[id] = rule;
        return Task.FromResult(rule);
    }

    public Task DeleteRuleAsync(string id, CancellationToken cancellationToken)
    {
        rules.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    /// <summary>Simuliert eine Regel, die jemand von Hand auf der Firewall angelegt hat.</summary>
    internal void Seed(SnatRule rule)
    {
        rules[rule.Id] = rule;
    }
}
