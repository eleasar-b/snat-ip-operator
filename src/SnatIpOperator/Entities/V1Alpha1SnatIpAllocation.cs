using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// The SNAT IPs allocated to a namespace: one per address family of the SNATIPPool.
/// Name = namespace = name of the CiliumPodIPPool.
/// </summary>
[KubernetesEntity(Group = Constants.Group, ApiVersion = "v1alpha1", Kind = "SNATIPAllocation", PluralName = "snatipallocations")]
[EntityScope(EntityScope.Cluster)]
[KubernetesEntityShortNames("snatalloc")]
[GenericAdditionalPrinterColumn(".spec.ip", "IP", "string")]
[GenericAdditionalPrinterColumn(".spec.ipv6", "IPv6", "string")]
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

        [Description("Allocated IPv4 SNAT address. Not set if the SNATIPPool has no IPv4 CIDRs.")]
        [ValidationRule("self == oldSelf", message: "ip is immutable")]
        public string? Ip { get; set; }

        [Description("Allocated IPv6 SNAT address. Not set if the SNATIPPool has no IPv6 CIDRs.")]
        [ValidationRule("self == oldSelf", message: "ipv6 is immutable")]
        public string? Ipv6 { get; set; }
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

        public string TranslatedIp { get; set; } = string.Empty;
    }
}
