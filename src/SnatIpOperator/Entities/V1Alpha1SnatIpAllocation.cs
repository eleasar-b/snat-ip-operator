using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// Eine vergebene SNAT-IP. Name = Namespace = Name des CiliumPodIPPool.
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
        [Description("Name des SNATIPPool, aus dem die IP stammt.")]
        [ValidationRule("self == oldSelf", message: "snatIPPoolRef ist unveränderlich")]
        public string SnatIPPoolRef { get; set; } = string.Empty;

        [Required]
        [Description("Name des CiliumPodIPPool (= Namespace).")]
        [ValidationRule("self == oldSelf", message: "podIPPoolRef ist unveränderlich")]
        public string PodIPPoolRef { get; set; } = string.Empty;

        [Required]
        [Description("Vergebene SNAT-IP.")]
        [ValidationRule("self == oldSelf", message: "ip ist unveränderlich")]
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
