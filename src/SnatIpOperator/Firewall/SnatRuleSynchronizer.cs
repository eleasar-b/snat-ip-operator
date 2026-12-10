using SnatIpOperator.Allocation;

namespace SnatIpOperator.Firewall;

/// <summary>
/// Reconciles the rules of an allocation with the desired state. Stateless: the firewall is the source of truth,
/// rules are identified by the allocation UID in their description.
/// </summary>
public static class SnatRuleSynchronizer
{
    /// <summary>Traffic from <paramref name="SourceCidr"/> is translated to <paramref name="TranslatedIp"/>.</summary>
    public sealed record DesiredSource(string SourceCidr, string TranslatedIp);

    public sealed record DesiredAllocation(RuleMarker Marker, IReadOnlyList<DesiredSource> Sources, IReadOnlyList<string> Targets);

    public sealed record SyncResult(IReadOnlyList<SnatRule> Rules, int Created, int Updated, int Deleted);

    /// <summary>
    /// Ensures exactly one enabled rule exists for every combination of source CIDR and target.
    /// Addresses are compared in canonical form, so a firewall that rewrites IPv6 notation causes no drift.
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

        var sources = desired.Sources
            .DistinctBy(s => IpText.Normalize(s.SourceCidr), StringComparer.Ordinal)
            .OrderBy(s => IpText.Normalize(s.SourceCidr), StringComparer.Ordinal);

        foreach (var source in sources)
        {
            var sourceKey = IpText.Normalize(source.SourceCidr);
            var translatedKey = IpText.Normalize(source.TranslatedIp);
            foreach (var target in desired.Targets.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var spec = new SnatRuleSpec(desired.Marker, source.SourceCidr, target, source.TranslatedIp);
                var matches = existing.Where(r => IpText.Normalize(r.SourceCidr) == sourceKey && r.Target == target).ToList();
                var keep = matches.FirstOrDefault();

                if (keep is null)
                {
                    result.Add(await provider.CreateRuleAsync(spec, cancellationToken));
                    created++;
                }
                else if (IpText.Normalize(keep.TranslatedIp) != translatedKey || !keep.Enabled)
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
