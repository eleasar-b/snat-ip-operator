using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// Read-only-Abbild von Ciliums CiliumPodIPPool. Der Operator schreibt diese Ressource nie als Ganzes,
/// sondern nur per JSON-Patch auf metadata.finalizers. So gehen Felder, die hier nicht modelliert sind,
/// nicht verloren.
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
