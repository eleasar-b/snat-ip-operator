using k8s.Models;

using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;

using SnatIpOperator.Entities;
using SnatIpOperator.Kubernetes;

namespace SnatIpOperator.Finalizers;

/// <summary>
/// Runs when a CiliumPodIPPool carrying our finalizer is deleted.
/// The finalizer is removed by us via JSON patch (auto-detach is disabled).
/// </summary>
public sealed class CiliumPodIpPoolFinalizer(
    SnatAllocationService allocations,
    FinalizerPatcher finalizers) : IEntityFinalizer<V2Alpha1CiliumPodIpPool>
{
    public async Task<ReconciliationResult<V2Alpha1CiliumPodIpPool>> FinalizeAsync(V2Alpha1CiliumPodIpPool entity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);

        await allocations.ReleaseAsync(entity.Name(), cancellationToken);
        await finalizers.RemoveAsync(entity, cancellationToken);
        return ReconciliationResult<V2Alpha1CiliumPodIpPool>.Success(entity);
    }
}
