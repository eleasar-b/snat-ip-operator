using k8s.Models;

using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;

using Microsoft.Extensions.Options;

using SnatIpOperator.Configuration;
using SnatIpOperator.Entities;
using SnatIpOperator.Kubernetes;

namespace SnatIpOperator.Controllers;

/// <summary>
/// Reconciles CiliumPodIPPools carrying the <c>ipam.ebyte.ch/snat-ip-pool</c> annotation.
/// Pools without the annotation and without our finalizer are ignored.
/// </summary>
[EntityRbac(typeof(V2Alpha1CiliumPodIpPool), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch | RbacVerb.Patch)]
[EntityRbac(typeof(V1Alpha1SnatIpAllocation), Verbs = RbacVerb.All)]
[EntityRbac(typeof(V1Alpha1SnatIpPool), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch | RbacVerb.Patch)]
[GenericRbac(Groups = [Constants.Group], Resources = ["snatipallocations/status", "snatippools/status"], Verbs = RbacVerb.Get | RbacVerb.Patch | RbacVerb.Update)]
[GenericRbac(Groups = [""], Resources = ["events"], Verbs = RbacVerb.Create | RbacVerb.Patch)]
[GenericRbac(Groups = ["coordination.k8s.io"], Resources = ["leases"], Verbs = RbacVerb.All)]
public sealed class CiliumPodIpPoolController(
    SnatAllocationService allocations,
    FinalizerPatcher finalizers,
    IOptions<SnatOperatorOptions> options) : IEntityController<V2Alpha1CiliumPodIpPool>
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    public async Task<ReconciliationResult<V2Alpha1CiliumPodIpPool>> ReconcileAsync(V2Alpha1CiliumPodIpPool entity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var annotations = entity.Metadata.Annotations ?? new Dictionary<string, string>();
        if (annotations.TryGetValue(Constants.SnatPoolAnnotation, out var snatPoolName) && !string.IsNullOrWhiteSpace(snatPoolName))
        {
            var ok = await allocations.EnsureAsync(entity, snatPoolName, cancellationToken);
            return ReconciliationResult<V2Alpha1CiliumPodIpPool>.Success(entity, ok ? options.Value.ResyncInterval : RetryDelay);
        }

        // Annotation removed: release the allocation and drop the finalizer
        if (entity.Metadata.Finalizers?.Contains(Constants.Finalizer) == true)
        {
            await allocations.ReleaseAsync(entity.Name(), cancellationToken);
            await finalizers.RemoveAsync(entity, cancellationToken);
        }

        return ReconciliationResult<V2Alpha1CiliumPodIpPool>.Success(entity);
    }

    public Task<ReconciliationResult<V2Alpha1CiliumPodIpPool>> DeletedAsync(V2Alpha1CiliumPodIpPool entity, CancellationToken cancellationToken)
    {
        // Cleanup happens in the finalizer while the object still exists.
        return Task.FromResult(ReconciliationResult<V2Alpha1CiliumPodIpPool>.Success(entity));
    }
}
