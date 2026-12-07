namespace SnatIpOperator.Firewall;

/// <summary>
/// Gleicht die Regeln einer Allocation mit dem Soll-Zustand ab. Zustandslos: Wahrheit ist die Firewall,
/// identifiziert über die Allocation-UID in der Regelbeschreibung.
/// </summary>
public static class SnatRuleSynchronizer
{
    public sealed record DesiredAllocation(RuleMarker Marker, IReadOnlyList<string> SourceCidrs, IReadOnlyList<string> Targets, string TranslatedIp);

    public sealed record SyncResult(IReadOnlyList<SnatRule> Rules, int Created, int Updated, int Deleted);

    /// <summary>
    /// Stellt sicher, dass für jede Kombination aus Quell-CIDR und Ziel genau eine aktive Regel existiert.
    /// </summary>
    public static async Task<SyncResult> SyncAllocationAsync(ISnatProvider provider, DesiredAllocation desired, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(desired);

        var existing = (await provider.ListManagedRulesAsync(cancellationToken))
            .Where(r => r.Marker == desired.Marker)
            .ToList();

        var result = new List<SnatRule>();
        int created = 0, updated = 0, deleted = 0;

        foreach (var source in desired.SourceCidrs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            foreach (var target in desired.Targets.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var spec = new SnatRuleSpec(desired.Marker, source, target, desired.TranslatedIp);
                var matches = existing.Where(r => r.SourceCidr == source && r.Target == target).ToList();
                var keep = matches.FirstOrDefault();

                if (keep is null)
                {
                    result.Add(await provider.CreateRuleAsync(spec, cancellationToken));
                    created++;
                }
                else if (keep.TranslatedIp != desired.TranslatedIp || !keep.Enabled)
                {
                    result.Add(await provider.UpdateRuleAsync(keep.Id, spec, cancellationToken));
                    updated++;
                }
                else
                {
                    result.Add(keep);
                }

                foreach (var rule in matches)
                {
                    existing.Remove(rule);
                }

                // Doppelte Regeln für dieselbe Kombination entfernen
                foreach (var duplicate in matches.Skip(1))
                {
                    await provider.DeleteRuleAsync(duplicate.Id, cancellationToken);
                    deleted++;
                }
            }
        }

        // Regeln für Quellen oder Ziele, die nicht mehr gewünscht sind
        foreach (var stale in existing)
        {
            await provider.DeleteRuleAsync(stale.Id, cancellationToken);
            deleted++;
        }

        return new SyncResult(result, created, updated, deleted);
    }

    /// <summary>Entfernt alle Regeln einer Allocation.</summary>
    public static async Task<int> DeleteAllocationRulesAsync(ISnatProvider provider, RuleMarker marker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var rules = (await provider.ListManagedRulesAsync(cancellationToken)).Where(r => r.Marker == marker).ToList();
        foreach (var rule in rules)
        {
            await provider.DeleteRuleAsync(rule.Id, cancellationToken);
        }

        return rules.Count;
    }

    /// <summary>
    /// Entfernt Regeln dieses Clusters, zu denen keine Allocation mehr existiert.
    /// Regeln anderer Cluster bleiben unberührt.
    /// </summary>
    public static async Task<int> DeleteOrphansAsync(
        ISnatProvider provider,
        string cluster,
        IReadOnlySet<string> liveAllocationUids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(liveAllocationUids);

        var orphans = (await provider.ListManagedRulesAsync(cancellationToken))
            .Where(r => r.Marker.Cluster == cluster && !liveAllocationUids.Contains(r.Marker.AllocationUid))
            .ToList();

        foreach (var orphan in orphans)
        {
            await provider.DeleteRuleAsync(orphan.Id, cancellationToken);
        }

        return orphans.Count;
    }
}
