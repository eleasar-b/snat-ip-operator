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
    /// <summary>UniFi, VyOS or InMemory.</summary>
    [Required]
    public string Type { get; set; } = string.Empty;

    public UniFiOptions UniFi { get; set; } = new();

    public VyOSOptions VyOS { get; set; } = new();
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

public sealed class VyOSOptions
{
    /// <summary>Base URL of the VyOS HTTP API (<c>service https api</c>), e.g. https://10.60.0.2</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Path to a file containing the API key (secret mount).</summary>
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>Optional: CA used to validate the router certificate (PEM).</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>Testing only. Disables certificate validation.</summary>
    public bool InsecureSkipTlsVerify { get; set; }

    /// <summary>Commits can take several seconds on VyOS, so the default is higher than for UniFi.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// First rule number reserved for the operator (<c>nat source rule</c> and <c>nat66 source rule</c>).
    /// New rules get the lowest free number in the range. Nobody else may use numbers in the range.
    /// </summary>
    public int RuleNumberFrom { get; set; } = 5000;

    /// <summary>Last rule number reserved for the operator (inclusive, at most 999999).</summary>
    public int RuleNumberTo { get; set; } = 5999;

    /// <summary>Save the running configuration to the boot configuration after every change.</summary>
    public bool SaveConfig { get; set; } = true;
}
