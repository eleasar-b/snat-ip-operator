using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// Read-only view of Cilium's CiliumPodIPPool. The operator never writes this resource as a whole,
/// only via JSON patch on metadata.finalizers, so fields not modelled here are never lost.
/// </summary>
[Ignore]
[KubernetesEntity(Group = "cilium.io", ApiVersion = "v2alpha1", Kind = "CiliumPodIPPool", PluralName = "ciliumpodippools")]
[EntityScope(EntityScope.Cluster)]
public sealed class V2Alpha1CiliumPodIpPool : CustomKubernetesEntity<V2Alpha1CiliumPodIpPool.EntitySpec>
{
    public sealed class EntitySpec
    {
        public PoolSpec? Ipv4 { get; set; }

        public PoolSpec? Ipv6 { get; set; }
    }

    public sealed class PoolSpec
    {
        public List<string> Cidrs { get; set; } = [];

        public int? MaskSize { get; set; }
    }
}
