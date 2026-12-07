using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// An allocated SNAT IP. Name = namespace = name of the CiliumPodIPPool.
/// </summary>
[KubernetesEntity(Group = Constants.Group, ApiVersion = "v1alpha1", Kind = "SNATIPAllocation", PluralName = "snatipallocations")]
[EntityScope(EntityScope.Cluster)]
[KubernetesEntityShortNames("snatalloc")]
[GenericAdditionalPrinterColumn(".spec.ip", "IP", "string")]
[GenericAdditionalPrinterColumn(".spec.snatIPPoolRef", "Pool", "string")]
[GenericAdditionalPrinterColumn(".status.conditions[?(@.type==\"Ready\")].status", "Ready", "string")]
public sealed class V1Alpha1SnatIpAllocation : CustomKubernetesEntity<V1Alpha1SnatIpAllocation.EntitySpec, V1Alpha1SnatIpAllocation.EntityStatus>
{
    public sealed class EntitySpec
    {
        [Required]
        [Description("Name of the SNATIPPool the IP was taken from.")]
        [ValidationRule("self == oldSelf", message: "snatIPPoolRef is immutable")]
        public string SnatIPPoolRef { get; set; } = string.Empty;

        [Required]
        [Description("Name of the CiliumPodIPPool (= namespace).")]
        [ValidationRule("self == oldSelf", message: "podIPPoolRef is immutable")]
        public string PodIPPoolRef { get; set; } = string.Empty;

        [Required]
        [Description("Allocated SNAT IP.")]
        [ValidationRule("self == oldSelf", message: "ip is immutable")]
        public string Ip { get; set; } = string.Empty;
    }

    public sealed class EntityStatus
    {
        public List<string> SourceCidrs { get; set; } = [];

        public List<AppliedRule> Rules { get; set; } = [];

        public List<Condition> Conditions { get; set; } = [];
    }

    public sealed class AppliedRule
    {
        public string Id { get; set; } = string.Empty;

        public string SourceCidr { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;
    }
}
