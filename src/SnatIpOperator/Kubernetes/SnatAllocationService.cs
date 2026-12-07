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
/// Kernlogik: IP vergeben, Regeln abgleichen, IP freigeben, Pool-Status pflegen.
///
/// Alle Schreibzugriffe auf Allocations und Pool-Status laufen unter einem prozessweiten Lock.
/// Das reicht, weil per Leader Election genau eine Instanz arbeitet.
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
    /// Sorgt dafür, dass der Namespace eine SNAT-IP aus <paramref name="snatPoolName"/> hat
    /// und die Firewall-Regeln stimmen. Gibt false zurück, wenn ein Retry nötig ist.
    /// </summary>
    public async Task<bool> EnsureAsync(V2Alpha1CiliumPodIpPool podPool, string snatPoolName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(podPool);

        var namespaceName = podPool.Name();
        await finalizers.AddAsync(podPool, cancellationToken);

        var allocation = await client.GetAsync<V1Alpha1SnatIpAllocation>(namespaceName, cancellationToken: cancellationToken);
        if (allocation is not null && allocation.Spec.SnatIPPoolRef != snatPoolName)
        {
            logger.LogInformation("{Namespace}: SNATIPPool wechselt von {Old} zu {New}", namespaceName, allocation.Spec.SnatIPPoolRef, snatPoolName);
            await ReleaseAsync(namespaceName, cancellationToken);
            allocation = null;
        }

        var snatPool = await client.GetAsync<V1Alpha1SnatIpPool>(snatPoolName, cancellationToken: cancellationToken);
        if (snatPool is null)
        {
            await events(podPool, Constants.Conditions.PoolNotFound, $"SNATIPPool '{snatPoolName}' existiert nicht.", EventType.Warning, cancellationToken);
            if (allocation is not null)
            {
                await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.PoolNotFound, $"SNATIPPool '{snatPoolName}' existiert nicht.", cancellationToken);
            }

            return false;
        }

        allocation ??= await AllocateAsync(podPool, snatPool, cancellationToken);
        if (allocation is null)
        {
            return false;
        }

        if (!providers.TryGet(snatPool.Spec.ProviderRef, out var provider))
        {
            await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.FirewallError, $"Provider '{snatPool.Spec.ProviderRef}' ist nicht konfiguriert oder nicht startbar (siehe Operator-Log).", cancellationToken);
            return false;
        }

        var sources = podPool.Spec.Ipv4?.Cidrs ?? [];
        if (sources.Count == 0)
        {
            await SetAllocationConditionsAsync(allocation, false, "NoIpv4Cidrs", "Der CiliumPodIPPool hat keine IPv4-CIDRs.", cancellationToken);
            return false;
        }

        try
        {
            var desired = new SnatRuleSynchronizer.DesiredAllocation(
                MarkerFor(allocation),
                sources,
                snatPool.Spec.Targets,
                allocation.Spec.Ip);
            var result = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, cancellationToken);

            if (result.Created + result.Updated + result.Deleted > 0)
            {
                logger.LogInformation(
                    "{Namespace}: Regeln abgeglichen ({Created} neu, {Updated} geändert, {Deleted} gelöscht)",
                    namespaceName,
                    result.Created,
                    result.Updated,
                    result.Deleted);
            }

            var newSources = sources.Order(StringComparer.Ordinal).ToList();
            var newRules = result.Rules
                .Select(r => new V1Alpha1SnatIpAllocation.AppliedRule { Id = r.Id, SourceCidr = r.SourceCidr, Target = r.Target })
                .ToList();
            var statusChanged = !allocation.Status.SourceCidrs.SequenceEqual(newSources)
                || !allocation.Status.Rules.Select(r => (r.Id, r.SourceCidr, r.Target)).SequenceEqual(newRules.Select(r => (r.Id, r.SourceCidr, r.Target)));

            allocation.Status.SourceCidrs = newSources;
            allocation.Status.Rules = newRules;
            statusChanged |= allocation.Status.Conditions.Remove(Constants.Conditions.FirewallError);
            statusChanged |= allocation.Status.Conditions.Remove(Constants.Conditions.PoolNotFound);
            await SetAllocationConditionsAsync(allocation, true, "RuleApplied", $"{result.Rules.Count} Regel(n) aktiv.", cancellationToken, forceWrite: statusChanged);
            return true;
        }
        catch (Exception exception) when (exception is SnatProviderException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "{Namespace}: Firewall-Abgleich fehlgeschlagen", namespaceName);
            await SetAllocationConditionsAsync(allocation, false, Constants.Conditions.FirewallError, exception.Message, cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// Löscht die Regeln, legt die IP in Quarantäne und entfernt die Allocation.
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
            logger.LogInformation("{Namespace}: {Count} Regel(n) gelöscht", namespaceName, deleted);
        }
        else
        {
            logger.LogWarning(
                "{Namespace}: SNATIPPool oder Provider fehlt, Regeln werden beim nächsten Orphan-Abgleich entfernt",
                namespaceName);
        }

        await AllocationLock.WaitAsync(cancellationToken);
        try
        {
            if (snatPool is not null)
            {
                var fresh = await client.GetAsync<V1Alpha1SnatIpPool>(snatPool.Name(), cancellationToken: cancellationToken) ?? snatPool;
                var now = time.GetUtcNow().UtcDateTime;
                fresh.Status.Quarantined.RemoveAll(q => q.Ip == allocation.Spec.Ip);
                fresh.Status.Quarantined.Add(new V1Alpha1SnatIpPool.QuarantinedIp
                {
                    Ip = allocation.Spec.Ip,
                    FormerNamespace = namespaceName,
                    ReleasedAt = now,
                    Until = now + GoDuration.Parse(fresh.Spec.Quarantine.Duration),
                });
                await RefreshPoolStatusLockedAsync(fresh, forceWrite: true, cancellationToken);
            }

            await client.DeleteAsync(allocation, cancellationToken);
        }
        finally
        {
            AllocationLock.Release();
        }

        // Dauerhafte Historie für Log-Auswertung (z. B. Splunk)
        logger.LogInformation(
            "snat-release namespace={Namespace} ip={Ip} pool={Pool} uid={Uid}",
            namespaceName,
            allocation.Spec.Ip,
            allocation.Spec.SnatIPPoolRef,
            allocation.Uid());
    }

    /// <summary>
    /// Pool-Status aktualisieren, abgelaufene Quarantäne entfernen und verwaiste Regeln löschen.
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
                logger.LogInformation("{Provider}: {Count} verwaiste Regel(n) gelöscht", pool.Spec.ProviderRef, deleted);
            }
        }
        catch (Exception exception) when (exception is SnatProviderException or HttpRequestException)
        {
            logger.LogWarning(exception, "{Provider}: Orphan-Abgleich fehlgeschlagen", pool.Spec.ProviderRef);
        }
    }

    private async Task<V1Alpha1SnatIpAllocation?> AllocateAsync(V2Alpha1CiliumPodIpPool podPool, V1Alpha1SnatIpPool snatPool, CancellationToken cancellationToken)
    {
        await AllocationLock.WaitAsync(cancellationToken);
        try
        {
            var namespaceName = podPool.Name();
            var existing = await client.GetAsync<V1Alpha1SnatIpAllocation>(namespaceName, cancellationToken: cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var fresh = await client.GetAsync<V1Alpha1SnatIpPool>(snatPool.Name(), cancellationToken: cancellationToken) ?? snatPool;
            if (!TryParsePool(fresh, out var cidrs, out var reserved, out var error))
            {
                await events(podPool, "InvalidSnatPool", error, EventType.Warning, cancellationToken);
                return null;
            }

            var now = time.GetUtcNow().UtcDateTime;
            var allocations = await ListPoolAllocationsAsync(fresh.Name(), cancellationToken);
            var blocked = allocations
                .Select(a => a.Spec.Ip)
                .Concat(fresh.Status.Quarantined.Where(q => q.Until > now).Select(q => q.Ip))
                .Select(ip => Ipv4Address.TryParse(ip, out var address) ? address : (Ipv4Address?)null)
                .OfType<Ipv4Address>()
                .ToHashSet();

            var next = IpAllocator.NextFree(cidrs, reserved, blocked);
            if (next is null)
            {
                await events(podPool, Constants.Conditions.PoolExhausted, $"SNATIPPool '{fresh.Name()}' hat keine freie IP.", EventType.Warning, cancellationToken);
                await RefreshPoolStatusLockedAsync(fresh, forceWrite: false, cancellationToken);
                return null;
            }

            // blockOwnerDeletion=false: sonst bräuchte der Operator update-Rechte auf ciliumpodippools/finalizers.
            var owner = podPool.MakeControllerReference();
            owner.BlockOwnerDeletion = false;

            var allocation = new V1Alpha1SnatIpAllocation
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
                    Ip = next.Value.ToString(),
                },
            };

            allocation = await client.CreateAsync(allocation, cancellationToken);
            logger.LogInformation(
                "snat-allocate namespace={Namespace} ip={Ip} pool={Pool} uid={Uid}",
                namespaceName,
                allocation.Spec.Ip,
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

        if (TryParsePool(pool, out var cidrs, out var reserved, out var error))
        {
            var capacity = IpAllocator.Capacity(cidrs, reserved);
            var allocated = (await ListPoolAllocationsAsync(pool.Name(), cancellationToken)).Count;
            var free = capacity - allocated - pool.Status.Quarantined.Count;

            changed |= pool.Status.Capacity != capacity || pool.Status.Allocated != allocated;
            pool.Status.Capacity = capacity;
            pool.Status.Allocated = allocated;
            changed |= pool.Status.Conditions.Set(Constants.Conditions.Ready, true, "Valid", string.Empty, time);
            changed |= pool.Status.Conditions.Set(
                Constants.Conditions.PoolExhausted,
                free <= 0,
                free <= 0 ? "NoFreeIp" : "FreeIpAvailable",
                $"{Math.Max(free, 0)} von {capacity} IPs frei.",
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

    internal static bool TryParsePool(V1Alpha1SnatIpPool pool, out List<Ipv4Cidr> cidrs, out HashSet<Ipv4Address> reserved, out string error)
    {
        cidrs = [];
        reserved = [];
        error = string.Empty;

        foreach (var text in pool.Spec.Cidrs)
        {
            if (!Ipv4Cidr.TryParse(text, out var cidr, out error))
            {
                return false;
            }

            cidrs.Add(cidr);
        }

        foreach (var text in pool.Spec.Reserved)
        {
            if (!Ipv4Address.TryParse(text, out var address))
            {
                error = $"Reservierte Adresse '{text}' ist ungültig.";
                return false;
            }

            reserved.Add(address);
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
