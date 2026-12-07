using k8s.Models;

using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;

using SnatIpOperator.Entities;
using SnatIpOperator.Kubernetes;

namespace SnatIpOperator.Finalizers;

/// <summary>
/// Läuft, wenn ein CiliumPodIPPool mit unserem Finalizer gelöscht wird.
/// Den Finalizer entfernen wir selbst per JSON-Patch (AutoDetach ist aus).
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
