namespace SnatIpOperator.Firewall;

/// <summary>
/// Reconciles the rules of an allocation with the desired state. Stateless: the firewall is the source of truth,
/// rules are identified by the allocation UID in their description.
/// </summary>
public static class SnatRuleSynchronizer
{
    public sealed record DesiredAllocation(RuleMarker Marker, IReadOnlyList<string> SourceCidrs, IReadOnlyList<string> Targets, string TranslatedIp);

    public sealed record SyncResult(IReadOnlyList<SnatRule> Rules, int Created, int Updated, int Deleted);

    /// <summary>
    /// Ensures exactly one enabled rule exists for every combination of source CIDR and target.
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

                // Remove duplicate rules for the same combination
                foreach (var duplicate in matches.Skip(1))
                {
                    await provider.DeleteRuleAsync(duplicate.Id, cancellationToken);
                    deleted++;
                }
            }
        }

        // Rules for sources or targets that are no longer desired
        foreach (var stale in existing)
        {
            await provider.DeleteRuleAsync(stale.Id, cancellationToken);
            deleted++;
        }

        return new SyncResult(result, created, updated, deleted);
    }

    /// <summary>Deletes all rules of an allocation.</summary>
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
    /// Deletes rules of this cluster whose allocation no longer exists.
    /// Rules of other clusters are left untouched.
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
