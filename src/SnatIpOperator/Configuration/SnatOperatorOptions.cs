using System.ComponentModel.DataAnnotations;

namespace SnatIpOperator.Configuration;

public sealed class SnatOperatorOptions
{
    public const string Section = "SnatOperator";

    /// <summary>Cluster identifier written into the rule description. Must be unique per firewall.</summary>
    [Required]
    [RegularExpression("^[a-z0-9]([-a-z0-9]{0,30}[a-z0-9])?$")]
    public string ClusterName { get; set; } = string.Empty;

    /// <summary>Interval for drift correction, orphan cleanup and quarantine expiry.</summary>
    public TimeSpan ResyncInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Firewall providers, referenced by <c>SNATIPPool.spec.providerRef</c>.</summary>
    public Dictionary<string, ProviderOptions> Providers { get; set; } = [];
}

public sealed class ProviderOptions
{
    /// <summary>UniFi or InMemory.</summary>
    [Required]
    public string Type { get; set; } = string.Empty;

    public UniFiOptions UniFi { get; set; } = new();
}

public sealed class UniFiOptions
{
    /// <summary>Base URL of the UniFi console, e.g. https://10.60.0.1</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string Site { get; set; } = "default";

    /// <summary>Path to a file containing the API key (secret mount).</summary>
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>Optional: CA used to validate the console certificate (PEM).</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>Testing only. Disables certificate validation.</summary>
    public bool InsecureSkipTlsVerify { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}
