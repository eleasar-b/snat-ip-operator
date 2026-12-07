using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

using SnatIpOperator.Configuration;

namespace SnatIpOperator.Firewall.UniFi;

/// <summary>
/// SNAT-Regeln über die private v2-API der UniFi-Konsole (<c>/proxy/network/v2/api/site/{site}/nat</c>).
/// Die offizielle Integration API kennt keine NAT-Regeln.
///
/// Eigenheiten der API:
/// - Es gibt kein GET pro ID; Lesen geht nur über die Liste.
/// - PUT ersetzt das ganze Dokument, darum wird immer das aktuelle Dokument verändert und zurückgeschickt.
/// - rule_index muss eindeutig sein.
/// - SNAT braucht out_interface (Netzwerk-_id) und ip_address.
/// </summary>
public sealed class UniFiSnatProvider : ISnatProvider, IDisposable
{
    private readonly string name;
    private readonly UniFiOptions options;
    private readonly ILogger<UniFiSnatProvider> logger;
    private readonly HttpClient http;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private Dictionary<string, string> networkIdsByName = new(StringComparer.Ordinal);
    private Dictionary<string, string> networkNamesById = new(StringComparer.Ordinal);

    public UniFiSnatProvider(string name, UniFiOptions options, ILogger<UniFiSnatProvider> logger)
        : this(name, options, logger, CreateHandler(options))
    {
    }

    internal UniFiSnatProvider(string name, UniFiOptions options, ILogger<UniFiSnatProvider> logger, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(options);

        this.name = name;
        this.options = options;
        this.logger = logger;
        http = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/"),
            Timeout = options.Timeout,
        };
        http.DefaultRequestHeaders.Add("X-API-KEY", ReadApiKey(options));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    private string NatPath => $"proxy/network/v2/api/site/{options.Site}/nat";

    private string NetworkPath => $"proxy/network/api/s/{options.Site}/rest/networkconf";

    public async Task<IReadOnlyList<SnatRule>> ListManagedRulesAsync(CancellationToken cancellationToken)
    {
        var documents = await ListNatDocumentsAsync(cancellationToken);
        if (documents.Any(d => RuleMarker.TryParse(d["description"].AsString(), out _)))
        {
            await EnsureNetworksAsync(refresh: false, cancellationToken);
        }

        var rules = new List<SnatRule>();
        foreach (var document in documents)
        {
            if (TryMapRule(document, out var rule))
            {
                rules.Add(rule);
            }
        }

        return rules;
    }

    public async Task<SnatRule> CreateRuleAsync(SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var networkId = await ResolveNetworkIdAsync(spec.Target, cancellationToken);
            var documents = await ListNatDocumentsAsync(cancellationToken);
            var nextIndex = documents
                .Where(d => d["is_predefined"].AsBool() != true)
                .Select(d => d["rule_index"].AsInt() ?? 0)
                .DefaultIfEmpty(0)
                .Max() + 1;

            var payload = new JsonObject
            {
                ["type"] = "SNAT",
                ["description"] = spec.Marker.ToString(),
                ["enabled"] = true,
                ["exclude"] = false,
                ["logging"] = false,
                ["protocol"] = "all",
                ["ip_version"] = "IPV4",
                ["ip_address"] = spec.TranslatedIp,
                ["out_interface"] = networkId,
                ["rule_index"] = nextIndex,
                ["setting_preference"] = "manual",
                ["is_predefined"] = false,
                ["source_filter"] = new JsonObject
                {
                    ["filter_type"] = "ADDRESS_AND_PORT",
                    ["address"] = spec.SourceCidr,
                    ["invert_address"] = false,
                    ["invert_port"] = false,
                },
                ["destination_filter"] = new JsonObject
                {
                    ["filter_type"] = "NONE",
                    ["invert_address"] = false,
                    ["invert_port"] = false,
                },
            };

            using var response = await http.PostAsJsonAsync(NatPath, payload, cancellationToken);
            await EnsureSuccessAsync(response, "anlegen", cancellationToken);

            // Die Antwort ist je nach Version ein Objekt, ein Array oder {data: [...]}; darum neu lesen.
            var created = (await ListNatDocumentsAsync(cancellationToken))
                .Where(d => d["description"].AsString() == spec.Marker.ToString())
                .Select(d => TryMapRule(d, out var rule) ? rule : null)
                .FirstOrDefault(r => r is not null && r.SourceCidr == spec.SourceCidr && r.Target == spec.Target);

            logger.LogInformation("{Provider}: SNAT-Regel {Source} -> {Target} als {Ip} angelegt", name, spec.SourceCidr, spec.Target, spec.TranslatedIp);
            return created ?? throw new SnatProviderException("Regel wurde angelegt, ist aber in der Liste nicht auffindbar.");
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task<SnatRule> UpdateRuleAsync(string id, SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var document = (await ListNatDocumentsAsync(cancellationToken)).FirstOrDefault(d => d["_id"].AsString() == id)
                ?? throw new SnatProviderException($"Regel {id} existiert nicht.");

            document["description"] = spec.Marker.ToString();
            document["enabled"] = true;
            document["ip_address"] = spec.TranslatedIp;
            document["out_interface"] = await ResolveNetworkIdAsync(spec.Target, cancellationToken);
            var source = document["source_filter"] as JsonObject ?? new JsonObject();
            source["filter_type"] = "ADDRESS_AND_PORT";
            source["address"] = spec.SourceCidr;
            document["source_filter"] = source;

            using var response = await http.PutAsJsonAsync($"{NatPath}/{Uri.EscapeDataString(id)}", document, cancellationToken);
            await EnsureSuccessAsync(response, "ändern", cancellationToken);

            logger.LogInformation("{Provider}: SNAT-Regel {Id} aktualisiert", name, id);
            return new SnatRule(id, spec.Marker, spec.SourceCidr, spec.Target, spec.TranslatedIp, true);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task DeleteRuleAsync(string id, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            using var response = await http.DeleteAsync($"{NatPath}/{Uri.EscapeDataString(id)}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            await EnsureSuccessAsync(response, "löschen", cancellationToken);
            logger.LogInformation("{Provider}: SNAT-Regel {Id} gelöscht", name, id);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public void Dispose()
    {
        http.Dispose();
        writeLock.Dispose();
    }

    private bool TryMapRule(JsonObject document, out SnatRule rule)
    {
        rule = null!;
        if (document["type"].AsString() != "SNAT"
            || !RuleMarker.TryParse(document["description"].AsString(), out var marker))
        {
            return false;
        }

        var id = document["_id"].AsString() ?? string.Empty;
        var networkId = document["out_interface"].AsString() ?? string.Empty;
        var target = networkNamesById.GetValueOrDefault(networkId, $"id:{networkId}");
        var source = document["source_filter"]?["address"].AsString() ?? string.Empty;
        var translated = document["ip_address"].AsString() ?? string.Empty;
        var enabled = document["enabled"].AsBool() ?? false;

        rule = new SnatRule(id, marker, source, target, translated, enabled);
        return true;
    }

    private async Task<List<JsonObject>> ListNatDocumentsAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(NatPath, cancellationToken);
        await EnsureSuccessAsync(response, "lesen", cancellationToken);
        var node = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);
        return UnwrapList(node);
    }

    private async Task<string> ResolveNetworkIdAsync(string networkName, CancellationToken cancellationToken)
    {
        await EnsureNetworksAsync(refresh: false, cancellationToken);
        if (networkIdsByName.TryGetValue(networkName, out var id))
        {
            return id;
        }

        await EnsureNetworksAsync(refresh: true, cancellationToken);
        return networkIdsByName.TryGetValue(networkName, out id)
            ? id
            : throw new SnatProviderException($"Netzwerk '{networkName}' existiert auf der UniFi-Konsole nicht.");
    }

    private async Task EnsureNetworksAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (!refresh && networkIdsByName.Count > 0)
        {
            return;
        }

        using var response = await http.GetAsync(NetworkPath, cancellationToken);
        await EnsureSuccessAsync(response, "Netzwerke lesen", cancellationToken);
        var node = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);

        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var network in UnwrapList(node))
        {
            var networkId = network["_id"].AsString();
            var networkName = network["name"].AsString();
            if (networkId is not null && networkName is not null)
            {
                byName[networkName] = networkId;
                byId[networkId] = networkName;
            }
        }

        networkIdsByName = byName;
        networkNamesById = byId;
    }

    internal static List<JsonObject> UnwrapList(JsonNode? node)
    {
        var array = node switch
        {
            JsonArray a => a,
            JsonObject o when o["data"] is JsonArray data => data,
            JsonObject o => new JsonArray(o.DeepClone()),
            _ => [],
        };

        return array.OfType<JsonObject>().ToList();
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 500)
        {
            body = body[..500];
        }

        throw new SnatProviderException($"{name}: NAT-Regel {action} fehlgeschlagen: HTTP {(int)response.StatusCode} {body}");
    }

    private static string ReadApiKey(UniFiOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKeyFile) || !File.Exists(options.ApiKeyFile))
        {
            throw new InvalidOperationException($"API-Key-Datei '{options.ApiKeyFile}' fehlt.");
        }

        return File.ReadAllText(options.ApiKeyFile).Trim();
    }

    private static SocketsHttpHandler CreateHandler(UniFiOptions options)
    {
        var handler = new SocketsHttpHandler();
        if (options.InsecureSkipTlsVerify)
        {
            // Bewusst nur per Konfiguration aktivierbar, für den ersten Test gegen ein selbstsigniertes Zertifikat.
#pragma warning disable CA5359
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
            return handler;
        }

        if (string.IsNullOrWhiteSpace(options.CaCertificatePath))
        {
            return handler;
        }

        var ca = X509CertificateLoader.LoadCertificateFromFile(options.CaCertificatePath);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null)
            {
                return false;
            }

            if (errors == SslPolicyErrors.None)
            {
                return true;
            }

            // Nur Kettenfehler tolerieren; Namensfehler bleiben Fehler.
            if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return chain.Build(leaf);
        };

        return handler;
    }
}

internal static class JsonNodeExtensions
{
    public static string? AsString(this JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public static bool? AsBool(this JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
    }

    public static int? AsInt(this JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<string>(out var text) && int.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out number) ? number : null;
    }
}
