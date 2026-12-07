using System.ComponentModel.DataAnnotations;

namespace SnatIpOperator.Configuration;

public sealed class SnatOperatorOptions
{
    public const string Section = "SnatOperator";

    /// <summary>Kennung des Clusters in der Regelbeschreibung. Muss pro Firewall eindeutig sein.</summary>
    [Required]
    [RegularExpression("^[a-z0-9]([-a-z0-9]{0,30}[a-z0-9])?$")]
    public string ClusterName { get; set; } = string.Empty;

    /// <summary>Intervall für Drift-Korrektur, Orphan-Bereinigung und Ablauf der Quarantäne.</summary>
    public TimeSpan ResyncInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Firewall-Provider, referenziert über <c>SNATIPPool.spec.providerRef</c>.</summary>
    public Dictionary<string, ProviderOptions> Providers { get; set; } = [];
}

public sealed class ProviderOptions
{
    /// <summary>UniFi oder InMemory.</summary>
    [Required]
    public string Type { get; set; } = string.Empty;

    public UniFiOptions UniFi { get; set; } = new();
}

public sealed class UniFiOptions
{
    /// <summary>Basis-URL der UniFi-Konsole, z. B. https://10.60.0.1</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string Site { get; set; } = "default";

    /// <summary>Pfad zu einer Datei mit dem API-Key (Secret-Mount).</summary>
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>Optional: CA, gegen die das Zertifikat der Konsole geprüft wird (PEM).</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>Nur für Tests. Schaltet die Zertifikatsprüfung ab.</summary>
    public bool InsecureSkipTlsVerify { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}
