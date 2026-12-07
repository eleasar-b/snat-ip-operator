using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;

using Microsoft.Extensions.Options;

using SnatIpOperator.Configuration;
using SnatIpOperator.Entities;
using SnatIpOperator.Kubernetes;

namespace SnatIpOperator.Controllers;

/// <summary>
/// Maintains capacity, quarantine and conditions of a SNATIPPool and periodically removes orphaned rules.
/// </summary>
public sealed class SnatIpPoolController(
    SnatAllocationService allocations,
    IOptions<SnatOperatorOptions> options) : IEntityController<V1Alpha1SnatIpPool>
{
    public async Task<ReconciliationResult<V1Alpha1SnatIpPool>> ReconcileAsync(V1Alpha1SnatIpPool entity, CancellationToken cancellationToken)
    {
        await allocations.ResyncPoolAsync(entity, cancellationToken);
        return ReconciliationResult<V1Alpha1SnatIpPool>.Success(entity, options.Value.ResyncInterval);
    }

    public Task<ReconciliationResult<V1Alpha1SnatIpPool>> DeletedAsync(V1Alpha1SnatIpPool entity, CancellationToken cancellationToken)
    {
        return Task.FromResult(ReconciliationResult<V1Alpha1SnatIpPool>.Success(entity));
    }
}
