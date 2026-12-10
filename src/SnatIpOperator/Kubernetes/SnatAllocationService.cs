using System.Globalization;

using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Events;
using KubeOps.KubernetesClient;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SnatIpOperator.Allocation;
using SnatIpOperator.Configuration;
using SnatIpOperator.Entities;
using SnatIpOperator.Firewall;

namespace SnatIpOperator.Kubernetes;

/// <summary>
/// Core logic: allocate IPs, reconcile rules, release IPs, maintain pool status.
///
/// All writes to allocations and pool status run under a process-wide lock.
/// That is sufficient because leader election guarantees a single active instance.
/// </summary>
public sealed class SnatAllocationService(
    IKubernetesClient client,
    ISnatProviderRegistry providers,
    FinalizerPatcher finalizers,
    EventPublisher events,
    IOptions<SnatOperatorOptions> options,
    TimeProvider time,
    ILogger<SnatAllocationService> logger)
{
    private static readonly SemaphoreSlim AllocationLock = new(1, 1);

    private string ClusterName => options.Value.ClusterName;

    /// <summary>
    /// Ensures the namespace has a SNAT IP from <paramref name="snatPoolName"/>
    /// and the firewall rules match. Returns false if a retry is required.
    /// </summary>
    public async Task<bool> EnsureAsync(V2Alpha1CiliumPodIpPool podPool, string snatPoolName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(podPool);

        var namespaceName = podPool.Name();
        await finalizers.AddAsync(podPool, cancellationToken);

        var allocation = await client.GetAsync<V1Alpha1SnatIpAllocation>(namespaceName, cancellationToken: cancellationToken);
        if (allocation is not null && allocation.Spec.SnatIPPoolRef != snatPoolName)
        {
            logger.LogInformation("{Namespace}: SNATIPPool changes from {Old} to {New}", namespaceName, allocation.Spec.SnatIPPoolRef, snatPoolName);
            await ReleaseAsync(namespaceName, cancellationToken);
            allocation = null;
        }

        var snatPool = await client.GetAsync<V1Alpha1SnatIpPool>(snatPoolName, cancellationToken: cancellationToken);
        if (snatPool is null)
        {
            await events(podPool, Constants.Conditions.PoolNotFound, $"SNATIPPool '{snatPoolName}' does not exist.", EventType.Warning, cancellationToken);
            if (allocation is not null)
            {
                await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.PoolNotFound, $"SNATIPPool '{snatPoolName}' does not exist.", cancellationToken);
            }

            return false;
        }

        // Creates the allocation, or adds the address of a family the SNATIPPool gained since.
        allocation = await AllocateAsync(podPool, snatPool, cancellationToken);
        if (allocation is null)
        {
            return false;
        }

        if (!providers.TryGet(snatPool.Spec.ProviderRef, out var provider))
        {
            await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.FirewallError, $"Provider '{snatPool.Spec.ProviderRef}' is not configured or failed to start (see operator log).", cancellationToken);
            return false;
        }

        var (sources, notes) = DesiredSources(podPool, allocation);
        if (sources.Count == 0)
        {
            var message = notes.Count > 0
                ? string.Join(" ", notes)
                : "The CiliumPodIPPool has no CIDRs.";
            await SetAllocationConditionsAsync(allocation, false, "NoMatchingCidrs", message, cancellationToken);
            return false;
        }

        try
        {
            var desired = new SnatRuleSynchronizer.DesiredAllocation(
                MarkerFor(allocation),
                sources,
                snatPool.Spec.Targets);
            var result = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, cancellationToken);

            if (result.Created + result.Updated + result.Deleted > 0)
            {
                logger.LogInformation(
                    "{Namespace}: rules reconciled ({Created} created, {Updated} updated, {Deleted} deleted)",
                    namespaceName,
                    result.Created,
                    result.Updated,
                    result.Deleted);
            }

            var newSources = sources.Select(s => s.SourceCidr).Order(StringComparer.Ordinal).ToList();
            var newRules = result.Rules
                .Select(r => new V1Alpha1SnatIpAllocation.AppliedRule
                {
                    Id = r.Id,
                    SourceCidr = r.SourceCidr,
                    Target = r.Target,
                    TranslatedIp = r.TranslatedIp,
                })
                .ToList();
            var statusChanged = !allocation.Status.SourceCidrs.SequenceEqual(newSources)
                || !allocation.Status.Rules
                    .Select(r => (r.Id, r.SourceCidr, r.Target, r.TranslatedIp))
                    .SequenceEqual(newRules.Select(r => (r.Id, r.SourceCidr, r.Target, r.TranslatedIp)));

            allocation.Status.SourceCidrs = newSources;
            allocation.Status.Rules = newRules;
            statusChanged |= allocation.Status.Conditions.Remove(Constants.Conditions.FirewallError);
            statusChanged |= allocation.Status.Conditions.Remove(Constants.Conditions.PoolNotFound);
            var readyMessage = string.Join(" ", notes.Prepend($"{result.Rules.Count} rule(s) active."));
            await SetAllocationConditionsAsync(allocation, true, "RuleApplied", readyMessage, cancellationToken, forceWrite: statusChanged);
            return true;
        }
        catch (Exception exception) when (exception is SnatProviderException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "{Namespace}: firewall reconciliation failed", namespaceName);
            await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.FirewallError, exception.Message, cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// Deletes the rules, quarantines the IPs and removes the allocation.
    /// </summary>
    public async Task ReleaseAsync(string namespaceName, CancellationToken cancellationToken)
    {
        var allocation = await client.GetAsync<V1Alpha1SnatIpAllocation>(namespaceName, cancellationToken: cancellationToken);
        if (allocation is null)
        {
            return;
        }

        var snatPool = await client.GetAsync<V1Alpha1SnatIpPool>(allocation.Spec.SnatIPPoolRef, cancellationToken: cancellationToken);
        if (snatPool is not null && providers.TryGet(snatPool.Spec.ProviderRef, out var provider))
        {
            var deleted = await SnatRuleSynchronizer.DeleteAllocationRulesAsync(provider, MarkerFor(allocation), cancellationToken);
            logger.LogInformation("{Namespace}: deleted {Count} rule(s)", namespaceName, deleted);
        }
        else
        {
            logger.LogWarning(
                "{Namespace}: SNATIPPool or provider missing, rules will be removed by the next orphan cleanup",
                namespaceName);
        }

        await AllocationLock.WaitAsync(cancellationToken);
        try
        {
            if (snatPool is not null)
            {
                var fresh = await client.GetAsync<V1Alpha1SnatIpPool>(snatPool.Name(), cancellationToken: cancellationToken) ?? snatPool;
                var now = time.GetUtcNow().UtcDateTime;
                foreach (var ip in AddressesOf(allocation))
                {
                    fresh.Status.Quarantined.RemoveAll(q => q.Ip == ip);
                    fresh.Status.Quarantined.Add(new V1Alpha1SnatIpPool.QuarantinedIp
                    {
                        Ip = ip,
                        FormerNamespace = namespaceName,
                        ReleasedAt = now,
                        Until = now + GoDuration.Parse(fresh.Spec.Quarantine.Duration),
                    });
                }

                await RefreshPoolStatusLockedAsync(fresh, forceWrite: true, cancellationToken);
            }

            await client.DeleteAsync(allocation, cancellationToken);
        }
        finally
        {
            AllocationLock.Release();
        }

        // Durable history for log analysis (e.g. Splunk)
        logger.LogInformation(
            "snat-release namespace={Namespace} ip={Ip} ipv6={Ipv6} pool={Pool} uid={Uid}",
            namespaceName,
            allocation.Spec.Ip ?? string.Empty,
            allocation.Spec.Ipv6 ?? string.Empty,
            allocation.Spec.SnatIPPoolRef,
            allocation.Uid());
    }

    /// <summary>
    /// Updates the pool status, drops expired quarantine entries and deletes orphaned rules.
    /// </summary>
    public async Task ResyncPoolAsync(V1Alpha1SnatIpPool pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);

        await AllocationLock.WaitAsync(cancellationToken);
        try
        {
            var fresh = await client.GetAsync<V1Alpha1SnatIpPool>(pool.Name(), cancellationToken: cancellationToken);
            if (fresh is null)
            {
                return;
            }

            await RefreshPoolStatusLockedAsync(fresh, forceWrite: false, cancellationToken);
        }
        finally
        {
            AllocationLock.Release();
        }

        if (!providers.TryGet(pool.Spec.ProviderRef, out var provider))
        {
            return;
        }

        try
        {
            var liveUids = (await client.ListAsync<V1Alpha1SnatIpAllocation>(cancellationToken: cancellationToken))
                .Select(a => a.Uid())
                .ToHashSet(StringComparer.Ordinal);
            var deleted = await SnatRuleSynchronizer.DeleteOrphansAsync(provider, ClusterName, liveUids, cancellationToken);
            if (deleted > 0)
            {
                logger.LogInformation("{Provider}: deleted {Count} orphaned rule(s)", pool.Spec.ProviderRef, deleted);
            }
        }
        catch (Exception exception) when (exception is SnatProviderException or HttpRequestException)
        {
            logger.LogWarning(exception, "{Provider}: orphan cleanup failed", pool.Spec.ProviderRef);
        }
    }

    /// <summary>
    /// Returns the allocation of the namespace and makes sure it has an address for every address family of the pool.
    /// Creates the allocation if it does not exist. null if no allocation could be created.
    /// </summary>
    private async Task<V1Alpha1SnatIpAllocation?> AllocateAsync(V2Alpha1CiliumPodIpPool podPool, V1Alpha1SnatIpPool snatPool, CancellationToken cancellationToken)
    {
        await AllocationLock.WaitAsync(cancellationToken);
        try
        {
            var namespaceName = podPool.Name();
            var existing = await client.GetAsync<V1Alpha1SnatIpAllocation>(namespaceName, cancellationToken: cancellationToken);

            var fresh = await client.GetAsync<V1Alpha1SnatIpPool>(snatPool.Name(), cancellationToken: cancellationToken) ?? snatPool;
            if (!TryParsePool(fresh, out var parsed, out var error))
            {
                await events(podPool, "InvalidSnatPool", error, EventType.Warning, cancellationToken);
                return existing;
            }

            var needIpv4 = parsed.HasIpv4 && string.IsNullOrEmpty(existing?.Spec.Ip);
            var needIpv6 = parsed.HasIpv6 && string.IsNullOrEmpty(existing?.Spec.Ipv6);
            if (!needIpv4 && !needIpv6)
            {
                return existing;
            }

            var now = time.GetUtcNow().UtcDateTime;
            var allocations = await ListPoolAllocationsAsync(fresh.Name(), cancellationToken);
            var blocked = allocations
                .SelectMany(AddressesOf)
                .Concat(fresh.Status.Quarantined.Where(q => q.Until > now).Select(q => q.Ip))
                .ToList();

            string? ipv4 = null;
            string? ipv6 = null;
            var exhausted = new List<string>();
            if (needIpv4)
            {
                var blockedIpv4 = blocked
                    .Select(ip => Ipv4Address.TryParse(ip, out var address) ? address : (Ipv4Address?)null)
                    .OfType<Ipv4Address>()
                    .ToHashSet();
                ipv4 = IpAllocator.NextFree(parsed.Ipv4Cidrs, parsed.Ipv4Reserved, blockedIpv4)?.ToString();
                if (ipv4 is null)
                {
                    exhausted.Add("IPv4");
                }
            }

            if (needIpv6)
            {
                var blockedIpv6 = blocked
                    .Select(ip => Ipv6Address.TryParse(ip, out var address) ? address : (Ipv6Address?)null)
                    .OfType<Ipv6Address>()
                    .ToHashSet();
                ipv6 = IpAllocator.NextFree(parsed.Ipv6Cidrs, parsed.Ipv6Reserved, blockedIpv6)?.ToString();
                if (ipv6 is null)
                {
                    exhausted.Add("IPv6");
                }
            }

            if (exhausted.Count > 0)
            {
                await events(
                    podPool,
                    Constants.Conditions.PoolExhausted,
                    $"SNATIPPool '{fresh.Name()}' has no free {string.Join(" and ", exhausted)} address.",
                    EventType.Warning,
                    cancellationToken);
                await RefreshPoolStatusLockedAsync(fresh, forceWrite: false, cancellationToken);

                // A new allocation is all or nothing. An existing one keeps working with the addresses it has.
                if (existing is null || (ipv4 is null && ipv6 is null))
                {
                    return existing;
                }
            }

            V1Alpha1SnatIpAllocation allocation;
            if (existing is null)
            {
                // blockOwnerDeletion=false: otherwise the operator would need update rights on ciliumpodippools/finalizers.
                var owner = podPool.MakeControllerReference();
                owner.BlockOwnerDeletion = false;

                allocation = await client.CreateAsync(
                    new V1Alpha1SnatIpAllocation
                    {
                        ApiVersion = $"{Constants.Group}/v1alpha1",
                        Kind = "SNATIPAllocation",
                        Metadata = new V1ObjectMeta
                        {
                            Name = namespaceName,
                            Labels = new Dictionary<string, string> { [Constants.PoolLabel] = fresh.Name() },
                            OwnerReferences = [owner],
                        },
                        Spec = new V1Alpha1SnatIpAllocation.EntitySpec
                        {
                            SnatIPPoolRef = fresh.Name(),
                            PodIPPoolRef = podPool.Name(),
                            Ip = ipv4,
                            Ipv6 = ipv6,
                        },
                    },
                    cancellationToken);
            }
            else
            {
                // The pool gained an address family: add the missing address. Set addresses are immutable.
                if (string.IsNullOrEmpty(existing.Spec.Ip))
                {
                    existing.Spec.Ip = ipv4;
                }

                if (string.IsNullOrEmpty(existing.Spec.Ipv6))
                {
                    existing.Spec.Ipv6 = ipv6;
                }

                allocation = await client.UpdateAsync(existing, cancellationToken);
            }

            // Durable history for log analysis (e.g. Splunk)
            logger.LogInformation(
                "snat-allocate namespace={Namespace} ip={Ip} ipv6={Ipv6} pool={Pool} uid={Uid}",
                namespaceName,
                ipv4 ?? string.Empty,
                ipv6 ?? string.Empty,
                fresh.Name(),
                allocation.Uid());

            await RefreshPoolStatusLockedAsync(fresh, forceWrite: false, cancellationToken);
            return allocation;
        }
        finally
        {
            AllocationLock.Release();
        }
    }

    private async Task RefreshPoolStatusLockedAsync(V1Alpha1SnatIpPool pool, bool forceWrite, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var changed = forceWrite;

        changed |= pool.Status.Quarantined.RemoveAll(q => q.Until <= now) > 0;

        if (TryParsePool(pool, out var parsed, out var error))
        {
            var allocations = await ListPoolAllocationsAsync(pool.Name(), cancellationToken);
            var families = new List<FamilyUsage>();
            if (parsed.HasIpv4)
            {
                families.Add(Usage(
                    "IPv4",
                    IpAllocator.Capacity(parsed.Ipv4Cidrs, parsed.Ipv4Reserved),
                    allocations.Select(a => a.Spec.Ip),
                    pool.Status.Quarantined,
                    IpFamily.Ipv4));
            }

            if (parsed.HasIpv6)
            {
                var capacity = IpAllocator.Capacity(parsed.Ipv6Cidrs, parsed.Ipv6Reserved);
                families.Add(Usage(
                    "IPv6",
                    capacity > (UInt128)long.MaxValue ? long.MaxValue : (long)capacity,
                    allocations.Select(a => a.Spec.Ipv6),
                    pool.Status.Quarantined,
                    IpFamily.Ipv6));
            }

            var poolCapacity = (int)Math.Min(families.Min(f => f.Capacity), int.MaxValue);
            var free = families.Min(f => f.Free);

            changed |= pool.Status.Capacity != poolCapacity || pool.Status.Allocated != allocations.Count;
            pool.Status.Capacity = poolCapacity;
            pool.Status.Allocated = allocations.Count;
            changed |= pool.Status.Conditions.Set(Constants.Conditions.Ready, true, "Valid", string.Empty, time);
            changed |= pool.Status.Conditions.Set(
                Constants.Conditions.PoolExhausted,
                free <= 0,
                free <= 0 ? "NoFreeIp" : "FreeIpAvailable",
                string.Join(" ", families.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Name}: {Math.Max(f.Free, 0)} of {f.Capacity} IPs free."))),
                time);
        }
        else
        {
            changed |= pool.Status.Conditions.Set(Constants.Conditions.Ready, false, "InvalidSpec", error, time);
        }

        if (changed)
        {
            await client.UpdateStatusAsync(pool, cancellationToken);
        }
    }

    private static FamilyUsage Usage(
        string name,
        long capacity,
        IEnumerable<string?> allocated,
        IEnumerable<V1Alpha1SnatIpPool.QuarantinedIp> quarantined,
        IpFamily family)
    {
        var used = allocated.Count(ip => !string.IsNullOrEmpty(ip))
            + quarantined.Count(q => IpText.FamilyOf(q.Ip) == family);
        return new FamilyUsage(name, capacity, capacity - used);
    }

    private sealed record FamilyUsage(string Name, long Capacity, long Free);

    /// <summary>
    /// Rule sources for the pod CIDRs. A pod CIDR is only translated if the allocation has an address of its family.
    /// The notes explain pod CIDRs that are not translated.
    /// </summary>
    internal static (List<SnatRuleSynchronizer.DesiredSource> Sources, List<string> Notes) DesiredSources(
        V2Alpha1CiliumPodIpPool podPool,
        V1Alpha1SnatIpAllocation allocation)
    {
        var sources = new List<SnatRuleSynchronizer.DesiredSource>();
        var notes = new List<string>();
        Add("IPv4", podPool.Spec.Ipv4?.Cidrs ?? [], allocation.Spec.Ip);
        Add("IPv6", podPool.Spec.Ipv6?.Cidrs ?? [], allocation.Spec.Ipv6);
        return (sources, notes);

        void Add(string family, List<string> cidrs, string? translatedIp)
        {
            if (cidrs.Count == 0)
            {
                return;
            }

            if (string.IsNullOrEmpty(translatedIp))
            {
                notes.Add($"{family} pod CIDRs are not translated: the allocation has no {family} SNAT address.");
                return;
            }

            string ip = translatedIp;
            sources.AddRange(cidrs.Select(cidr => new SnatRuleSynchronizer.DesiredSource(cidr, ip)));
        }
    }

    private static IEnumerable<string> AddressesOf(V1Alpha1SnatIpAllocation allocation)
    {
        return new[] { allocation.Spec.Ip, allocation.Spec.Ipv6 }.OfType<string>().Where(ip => ip.Length > 0);
    }

    private async Task SetAllocationConditionsAsync(
        V1Alpha1SnatIpAllocation allocation,
        bool ready,
        string reason,
        string message,
        CancellationToken cancellationToken,
        bool forceWrite = false)
    {
        var changed = forceWrite;
        changed |= allocation.Status.Conditions.Set(Constants.Conditions.Ready, ready, reason, message, time);
        if (!ready && reason is Constants.Conditions.PoolNotFound or Constants.Conditions.FirewallError)
        {
            changed |= allocation.Status.Conditions.Set(reason, true, reason, message, time);
        }

        if (changed)
        {
            await client.UpdateStatusAsync(allocation, cancellationToken);
        }
    }

    private async Task<IList<V1Alpha1SnatIpAllocation>> ListPoolAllocationsAsync(string poolName, CancellationToken cancellationToken)
    {
        return await client.ListAsync<V1Alpha1SnatIpAllocation>(
            labelSelector: $"{Constants.PoolLabel}={poolName}",
            cancellationToken: cancellationToken);
    }

    private RuleMarker MarkerFor(V1Alpha1SnatIpAllocation allocation)
    {
        return new RuleMarker(ClusterName, allocation.Name(), allocation.Uid());
    }

    /// <summary>A SNATIPPool spec split by address family.</summary>
    internal sealed class ParsedPool
    {
        public List<Ipv4Cidr> Ipv4Cidrs { get; } = [];

        public HashSet<Ipv4Address> Ipv4Reserved { get; } = [];

        public List<Ipv6Cidr> Ipv6Cidrs { get; } = [];

        public HashSet<Ipv6Address> Ipv6Reserved { get; } = [];

        public bool HasIpv4 => Ipv4Cidrs.Count > 0;

        public bool HasIpv6 => Ipv6Cidrs.Count > 0;
    }

    internal static bool TryParsePool(V1Alpha1SnatIpPool pool, out ParsedPool parsed, out string error)
    {
        parsed = new ParsedPool();
        error = string.Empty;

        foreach (var text in pool.Spec.Cidrs)
        {
            switch (IpText.FamilyOf(text))
            {
                case IpFamily.Ipv4:
                    if (!Ipv4Cidr.TryParse(text, out var ipv4, out error))
                    {
                        return false;
                    }

                    parsed.Ipv4Cidrs.Add(ipv4);
                    break;
                case IpFamily.Ipv6:
                    if (!Ipv6Cidr.TryParse(text, out var ipv6, out error))
                    {
                        return false;
                    }

                    parsed.Ipv6Cidrs.Add(ipv6);
                    break;
                default:
                    error = $"'{text}' is not a valid IPv4 or IPv6 CIDR.";
                    return false;
            }
        }

        if (!parsed.HasIpv4 && !parsed.HasIpv6)
        {
            error = "The SNATIPPool has no CIDRs.";
            return false;
        }

        foreach (var text in pool.Spec.Reserved)
        {
            if (Ipv4Address.TryParse(text, out var ipv4))
            {
                parsed.Ipv4Reserved.Add(ipv4);
            }
            else if (Ipv6Address.TryParse(text, out var ipv6))
            {
                parsed.Ipv6Reserved.Add(ipv6);
            }
            else
            {
                error = $"Reserved address '{text}' is invalid.";
                return false;
            }
        }

        try
        {
            GoDuration.Parse(pool.Spec.Quarantine.Duration);
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }

        return true;
    }
}
