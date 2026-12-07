using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SnatIpOperator.Entities;

/// <summary>
/// Range von SNAT-IPs, aus dem der Operator pro Namespace eine IP vergibt.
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
        [Description("IPv4-CIDRs, aus denen SNAT-IPs vergeben werden.")]
        [Items(minItems: 1)]
        public List<string> Cidrs { get; set; } = [];

        [Description("Einzelne IPs innerhalb der CIDRs, die nie vergeben werden.")]
        public List<string> Reserved { get; set; } = [];

        [Required]
        [Description("Provider-spezifische Ziele der SNAT-Regel. Bei UniFi: Namen der ausgehenden Netzwerke.")]
        [Items(minItems: 1)]
        public List<string> Targets { get; set; } = [];

        [Description("Quarantäne freigegebener IPs.")]
        public QuarantineSpec Quarantine { get; set; } = new();

        [Required]
        [Description("Name des Firewall-Providers aus der Operator-Konfiguration.")]
        public string ProviderRef { get; set; } = string.Empty;
    }

    public sealed class QuarantineSpec
    {
        [Description("Dauer als Go-Duration, z. B. 720h. Default 720h (30 Tage).")]
        [Pattern(@"^([0-9]+(\.[0-9]+)?(h|m|s))+$")]
        public string Duration { get; set; } = "720h";
    }

    public sealed class EntityStatus
    {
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
