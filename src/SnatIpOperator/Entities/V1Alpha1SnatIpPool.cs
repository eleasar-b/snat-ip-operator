using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// Range of SNAT IPs from which the operator assigns one IP per address family and namespace.
/// </summary>
[KubernetesEntity(Group = Constants.Group, ApiVersion = "v1alpha1", Kind = "SNATIPPool", PluralName = "snatippools")]
[EntityScope(EntityScope.Cluster)]
[KubernetesEntityShortNames("snatpool")]
[GenericAdditionalPrinterColumn(".status.allocated", "Allocated", "integer")]
[GenericAdditionalPrinterColumn(".status.capacity", "Capacity", "integer")]
[GenericAdditionalPrinterColumn(".spec.providerRef", "Provider", "string")]
public sealed class V1Alpha1SnatIpPool : CustomKubernetesEntity<V1Alpha1SnatIpPool.EntitySpec, V1Alpha1SnatIpPool.EntityStatus>
{
    public sealed class EntitySpec
    {
        [Required]
        [Description("IPv4 and/or IPv6 CIDRs from which SNAT IPs are allocated. Each namespace gets one IP per address family present.")]
        [Items(minItems: 1)]
        public List<string> Cidrs { get; set; } = [];

        [Description("Individual IPv4 or IPv6 addresses within the CIDRs that are never allocated.")]
        public List<string> Reserved { get; set; } = [];

        [Required]
        [Description("Provider-specific targets of the SNAT rules. For UniFi: names of the outbound networks. For VyOS: outbound interface names, or group:<name> for an interface group (IPv4 only).")]
        [Items(minItems: 1)]
        public List<string> Targets { get; set; } = [];

        [Description("Quarantine of released IPs.")]
        public QuarantineSpec Quarantine { get; set; } = new();

        [Required]
        [Description("Name of the firewall provider in the operator configuration.")]
        public string ProviderRef { get; set; } = string.Empty;
    }

    public sealed class QuarantineSpec
    {
        [Description("Duration in Go format, e.g. 720h. Defaults to 720h (30 days).")]
        [Pattern(@"^([0-9]+(\.[0-9]+)?(h|m|s))+$")]
        public string Duration { get; set; } = "720h";
    }

    public sealed class EntityStatus
    {
        /// <summary>Number of namespaces the pool can serve: the smallest capacity of its address families.</summary>
        public int Capacity { get; set; }

        public int Allocated { get; set; }

        public List<QuarantinedIp> Quarantined { get; set; } = [];

        public List<Condition> Conditions { get; set; } = [];
    }

    public sealed class QuarantinedIp
    {
        public string Ip { get; set; } = string.Empty;

        public string FormerNamespace { get; set; } = string.Empty;

        public DateTime ReleasedAt { get; set; }

        public DateTime Until { get; set; }
    }
}
