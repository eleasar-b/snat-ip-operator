using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

using SnatIpOperator.Allocation;
using SnatIpOperator.Configuration;

namespace SnatIpOperator.Firewall.VyOS;

/// <summary>
/// SNAT rules via the VyOS HTTP API (<c>service https api</c>): <c>/retrieve</c>, <c>/configure</c> and <c>/config-file</c>.
///
/// Model:
/// - IPv4 rules live in <c>nat source rule N</c>, IPv6 rules in <c>nat66 source rule N</c>.
/// - VyOS rules have no object IDs. The rule number is the ID (<c>nat:5000</c>, <c>nat66:5000</c>).
/// - Ownership is detected by the <see cref="RuleMarker"/> in the rule description, as for UniFi.
///   New rules get the lowest free number in the configured range, which nobody else may use.
/// - A list of operations sent to <c>/configure</c> is committed as one transaction.
/// - Commits only change the running configuration; <c>/config-file save</c> persists it.
/// </summary>
public sealed class VyOSSnatProvider : ISnatProvider, IDisposable
{
    internal const string Nat44 = "nat";
    internal const string Nat66 = "nat66";

    /// <summary>Targets starting with this prefix are interface groups (IPv4 only), all others interface names.</summary>
    internal const string GroupPrefix = "group:";

    private const int MaxRuleNumber = 999999;

    private readonly string name;
    private readonly VyOSOptions options;
    private readonly ILogger<VyOSSnatProvider> logger;
    private readonly HttpClient http;
    private readonly string apiKey;
    private readonly SemaphoreSlim writeLock = new(1, 1);

    public VyOSSnatProvider(string name, VyOSOptions options, ILogger<VyOSSnatProvider> logger)
        : this(name, options, logger, FirewallHttp.CreateHandler(options?.CaCertificatePath, options?.InsecureSkipTlsVerify ?? false))
    {
    }

    internal VyOSSnatProvider(string name, VyOSOptions options, ILogger<VyOSSnatProvider> logger, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.RuleNumberFrom < 1 || options.RuleNumberTo > MaxRuleNumber || options.RuleNumberFrom > options.RuleNumberTo)
        {
            throw new InvalidOperationException(
                $"Invalid rule number range {options.RuleNumberFrom}-{options.RuleNumberTo} for provider '{name}': "
                + $"RuleNumberFrom and RuleNumberTo must satisfy 1 <= from <= to <= {MaxRuleNumber}.");
        }

        this.name = name;
        this.options = options;
        this.logger = logger;
        apiKey = FirewallHttp.ReadApiKey(options.ApiKeyFile);
        http = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/"),
            Timeout = options.Timeout,
        };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<IReadOnlyList<SnatRule>> ListManagedRulesAsync(CancellationToken cancellationToken)
    {
        var rules = new List<SnatRule>();
        foreach (var tree in new[] { Nat44, Nat66 })
        {
            foreach (var (number, node) in await ReadRulesAsync(tree, cancellationToken))
            {
                if (TryMapRule(tree, number, node, out var rule))
                {
                    rules.Add(rule);
                }
            }
        }

        return rules;
    }

    public async Task<SnatRule> CreateRuleAsync(SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var tree = TreeOf(spec);
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await ReadRulesAsync(tree, cancellationToken);
            var number = FindFreeNumber(existing.Keys)
                ?? throw new SnatProviderException(
                    $"{name}: no free rule number in {tree} source rule {options.RuleNumberFrom}-{options.RuleNumberTo}.");

            await ConfigureAsync(SetOperations(tree, number, spec), "create SNAT rule", cancellationToken);
            await SaveAsync(cancellationToken);

            logger.LogInformation(
                "{Provider}: created {Tree} source rule {Number} {Source} -> {Target} as {Ip}",
                name, tree, number, spec.SourceCidr, spec.Target, spec.TranslatedIp);
            return new SnatRule(FormatId(tree, number), spec.Marker, spec.SourceCidr, spec.Target, spec.TranslatedIp, true);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task<SnatRule> UpdateRuleAsync(string id, SnatRuleSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var (tree, number) = ParseId(id);
        if (TreeOf(spec) != tree)
        {
            throw new SnatProviderException($"{name}: rule {id} cannot change its address family.");
        }

        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await ReadRulesAsync(tree, cancellationToken);
            if (!existing.TryGetValue(number, out var node))
            {
                throw new SnatProviderException($"Rule {id} does not exist.");
            }

            EnsureManaged(id, node);

            // Replace the whole rule in one commit, so no stale options (e.g. disable) survive.
            JsonNode[] operations = [Operation("delete", RulePath(tree, number)), .. SetOperations(tree, number, spec)];

            await ConfigureAsync(operations, "update SNAT rule", cancellationToken);
            await SaveAsync(cancellationToken);

            logger.LogInformation("{Provider}: updated SNAT rule {Id}", name, id);
            return new SnatRule(id, spec.Marker, spec.SourceCidr, spec.Target, spec.TranslatedIp, true);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task DeleteRuleAsync(string id, CancellationToken cancellationToken)
    {
        var (tree, number) = ParseId(id);

        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await ReadRulesAsync(tree, cancellationToken);
            if (!existing.TryGetValue(number, out var node))
            {
                return;
            }

            EnsureManaged(id, node);

            await ConfigureAsync([Operation("delete", RulePath(tree, number))], "delete SNAT rule", cancellationToken);
            await SaveAsync(cancellationToken);
            logger.LogInformation("{Provider}: deleted SNAT rule {Id}", name, id);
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

    /// <summary>
    /// Configuration tree of a rule: <c>nat</c> for IPv4, <c>nat66</c> for IPv6.
    /// Source CIDR and translated IP must belong to the same family.
    /// </summary>
    internal static string TreeOf(SnatRuleSpec spec)
    {
        var source = IpText.FamilyOf(spec.SourceCidr);
        var translated = IpText.FamilyOf(spec.TranslatedIp);
        if (source is null || source != translated)
        {
            throw new SnatProviderException(
                $"Source '{spec.SourceCidr}' and translated IP '{spec.TranslatedIp}' must be addresses of the same family.");
        }

        if (string.IsNullOrWhiteSpace(spec.Target))
        {
            throw new SnatProviderException("Target (outbound interface) must not be empty.");
        }

        if (source == IpFamily.Ipv6 && spec.Target.StartsWith(GroupPrefix, StringComparison.Ordinal))
        {
            throw new SnatProviderException(
                $"Target '{spec.Target}': nat66 source rules do not support interface groups, use an interface name.");
        }

        return source == IpFamily.Ipv6 ? Nat66 : Nat44;
    }

    internal static string FormatId(string tree, int number)
    {
        return $"{tree}:{number.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static (string Tree, int Number) ParseId(string id)
    {
        var parts = id?.Split(':') ?? [];
        if (parts.Length == 2
            && parts[0] is Nat44 or Nat66
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= MaxRuleNumber)
        {
            return (parts[0], number);
        }

        throw new SnatProviderException($"'{id}' is not a VyOS rule ID (nat:<number> or nat66:<number>).");
    }

    /// <summary>Lowest number of the configured range that no rule (managed or not) uses.</summary>
    internal int? FindFreeNumber(IEnumerable<int> used)
    {
        var taken = used.ToHashSet();
        for (var number = options.RuleNumberFrom; number <= options.RuleNumberTo; number++)
        {
            if (!taken.Contains(number))
            {
                return number;
            }
        }

        return null;
    }

    internal static JsonObject[] SetOperations(string tree, int number, SnatRuleSpec spec)
    {
        var rule = RulePath(tree, number);
        var interfacePath = spec.Target.StartsWith(GroupPrefix, StringComparison.Ordinal)
            ? Append(rule, "outbound-interface", "group")
            : Append(rule, "outbound-interface", "name");
        var interfaceName = spec.Target.StartsWith(GroupPrefix, StringComparison.Ordinal)
            ? spec.Target[GroupPrefix.Length..]
            : spec.Target;

        return
        [
            Operation("set", Append(rule, "description"), spec.Marker.ToString()),
            Operation("set", Append(rule, "source", SourceKey(tree)), spec.SourceCidr),
            Operation("set", interfacePath, interfaceName),
            Operation("set", Append(rule, "translation", "address"), spec.TranslatedIp),
        ];
    }

    private static string[] RulePath(string tree, int number)
    {
        return [tree, "source", "rule", number.ToString(CultureInfo.InvariantCulture)];
    }

    private static string[] Append(string[] path, params string[] elements)
    {
        return [.. path, .. elements];
    }

    /// <summary>nat matches <c>source address</c>, nat66 matches <c>source prefix</c>.</summary>
    private static string SourceKey(string tree)
    {
        return tree == Nat66 ? "prefix" : "address";
    }

    private static JsonObject Operation(string op, string[] path, string? value = null)
    {
        var operation = new JsonObject
        {
            ["op"] = op,
            ["path"] = new JsonArray(path.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
        };
        if (value is not null)
        {
            operation["value"] = value;
        }

        return operation;
    }

    private void EnsureManaged(string id, JsonObject node)
    {
        if (!RuleMarker.TryParse(node["description"].AsString(), out _))
        {
            throw new SnatProviderException(
                $"{name}: rule {id} has no operator marker in its description and is not managed by the operator. "
                + "Was a rule created manually in the reserved range?");
        }
    }

    internal static bool TryMapRule(string tree, int number, JsonObject node, out SnatRule rule)
    {
        rule = null!;
        if (!RuleMarker.TryParse(node["description"].AsString(), out var marker))
        {
            return false;
        }

        var source = node["source"]?[SourceKey(tree)].AsString() ?? string.Empty;
        var translated = node["translation"]?["address"].AsString() ?? string.Empty;
        var target = node["outbound-interface"] switch
        {
            // VyOS 1.3 and older: outbound-interface is a plain value
            JsonValue value => value.AsString() ?? string.Empty,
            JsonObject o when o["name"].AsString() is { } interfaceName => interfaceName,
            JsonObject o when o["group"].AsString() is { } group => GroupPrefix + group,
            _ => string.Empty,
        };

        // Valueless nodes such as "disable" are returned as {}
        var enabled = !node.ContainsKey("disable");

        rule = new SnatRule(FormatId(tree, number), marker, source, target, translated, enabled);
        return true;
    }

    /// <summary>All rules of <c>&lt;tree&gt; source rule</c> by number, managed or not.</summary>
    private async Task<Dictionary<int, JsonObject>> ReadRulesAsync(string tree, CancellationToken cancellationToken)
    {
        var path = new[] { tree, "source", "rule" };
        var rules = new Dictionary<int, JsonObject>();

        // showConfig answers HTTP 400 for an empty path, so ask first whether there are rules at all.
        var exists = await PostAsync("retrieve", Operation("exists", path), "read NAT rules", cancellationToken);
        if (exists.AsBool() != true)
        {
            return rules;
        }

        var data = await PostAsync("retrieve", Operation("showConfig", path), "read NAT rules", cancellationToken);
        if (data is not JsonObject byNumber)
        {
            return rules;
        }

        foreach (var (key, value) in byNumber)
        {
            if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                rules[number] = value as JsonObject ?? new JsonObject();
            }
        }

        return rules;
    }

    /// <summary>Sends the operations in one request, which VyOS applies and commits as one transaction.</summary>
    private async Task ConfigureAsync(IEnumerable<JsonNode> operations, string action, CancellationToken cancellationToken)
    {
        await PostAsync("configure", new JsonArray(operations.ToArray<JsonNode?>()), action, cancellationToken);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (options.SaveConfig)
        {
            await PostAsync("config-file", new JsonObject { ["op"] = "save" }, "save the configuration", cancellationToken);
        }
    }

    /// <summary>
    /// Sends a request as form fields <c>data</c> (JSON) and <c>key</c>, which every API version accepts,
    /// and returns the <c>data</c> field of the response.
    /// </summary>
    private async Task<JsonNode?> PostAsync(string endpoint, JsonNode data, string action, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("data", data.ToJsonString()),
            new KeyValuePair<string, string>("key", apiKey),
        ]);
        using var response = await http.PostAsync(endpoint, content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        JsonNode? node = null;
        try
        {
            node = string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            // Not JSON, e.g. an error page of a proxy; reported below.
        }

        var result = node as JsonObject;
        if (response.IsSuccessStatusCode && result?["success"].AsBool() == true)
        {
            return result["data"];
        }

        var error = result?["error"].AsString() ?? body;
        if (error.Length > 500)
        {
            error = error[..500];
        }

        throw new SnatProviderException($"{name}: failed to {action}: HTTP {(int)response.StatusCode} {error}");
    }
}
