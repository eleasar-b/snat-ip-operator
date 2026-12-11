using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using SnatIpOperator.Configuration;
using SnatIpOperator.Firewall;
using SnatIpOperator.Firewall.VyOS;

namespace SnatIpOperator.Tests;

/// <summary>
/// Verifies requests against an emulated VyOS HTTP API that keeps the NAT configuration as a JSON tree.
/// </summary>
public sealed class VyOSSnatProviderTests : IDisposable
{
    private readonly FakeVyOSApi api = new();
    private readonly string keyFile = Path.GetTempFileName();
    private readonly CancellationToken token = TestContext.Current.CancellationToken;
    private VyOSSnatProvider provider;

    public VyOSSnatProviderTests()
    {
        File.WriteAllText(keyFile, "secret-key\n");
        provider = CreateProvider(5000, 5999);
    }

    [Fact]
    public async Task Creates_ipv4_rule_with_lowest_free_number_in_range()
    {
        api.Seed("nat", 5000, """{"description":"manual rule in the range","outbound-interface":{"name":"eth0"}}""");
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "10.62.20.0/26", "eth0", "10.64.0.5"), token);

        Assert.Equal("nat:5001", rule.Id);
        var created = api.Rule("nat", 5001)!;
        Assert.Equal(marker.ToString(), created["description"]!.GetValue<string>());
        Assert.Equal("10.62.20.0/26", created["source"]!["address"]!.GetValue<string>());
        Assert.Equal("eth0", created["outbound-interface"]!["name"]!.GetValue<string>());
        Assert.Equal("10.64.0.5", created["translation"]!["address"]!.GetValue<string>());
        Assert.Equal(1, api.ConfigureRequests);
        Assert.Equal(1, api.Saves);
        Assert.All(api.Keys, key => Assert.Equal("secret-key", key));
    }

    [Fact]
    public async Task Creates_ipv6_rule_in_nat66_with_source_prefix()
    {
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "fd00:eb00:62:120::/64", "eth0", "2001:db8:64::5"), token);

        Assert.Equal("nat66:5000", rule.Id);
        var created = api.Rule("nat66", 5000)!;
        Assert.Equal("fd00:eb00:62:120::/64", created["source"]!["prefix"]!.GetValue<string>());
        Assert.Equal("2001:db8:64::5", created["translation"]!["address"]!.GetValue<string>());
        Assert.Null(api.Rule("nat", 5000));
    }

    [Fact]
    public async Task Uses_interface_group_for_group_targets()
    {
        await provider.CreateRuleAsync(new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "group:WAN", "10.64.0.5"), token);

        Assert.Equal("WAN", api.Rule("nat", 5000)!["outbound-interface"]!["group"]!.GetValue<string>());
        var rule = Assert.Single(await provider.ListManagedRulesAsync(token));
        Assert.Equal("group:WAN", rule.Target);
    }

    [Fact]
    public async Task Rejects_interface_groups_for_ipv6()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "fd00:eb00:62:120::/64", "group:WAN", "2001:db8:64::5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));
        Assert.Equal(0, api.ConfigureRequests);
    }

    [Fact]
    public async Task Rejects_rules_that_mix_address_families()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "fd00:eb00:62:120::/64", "eth0", "10.64.0.5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));
        Assert.Equal(0, api.ConfigureRequests);
    }

    [Fact]
    public async Task Fails_clearly_when_the_range_is_full()
    {
        provider.Dispose();
        provider = CreateProvider(10, 11);
        api.Seed("nat", 10, """{"description":"manual"}""");
        api.Seed("nat", 11, """{"description":"manual"}""");

        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "eth0", "10.64.0.5");

        var error = await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));
        Assert.Contains("10-11", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lists_only_marked_rules_of_both_trees()
    {
        api.Seed("nat", 100, """{"description":"masquerade","outbound-interface":{"name":"eth0"},"translation":{"address":"masquerade"}}""");
        api.Seed("nat", 7000, """{"description":"k8s-snat:silv:team-b:uid-b","source":{"address":"10.62.21.0/26"},"outbound-interface":{"name":"eth1"},"translation":{"address":"10.64.0.6"},"disable":{}}""");
        await provider.CreateRuleAsync(new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "fd00:eb00:62:120::/64", "eth0", "2001:db8:64::5"), token);

        var rules = await provider.ListManagedRulesAsync(token);

        Assert.Equal(2, rules.Count);
        var outsideRange = Assert.Single(rules, r => r.Id == "nat:7000");
        Assert.Equal(("team-b", "10.62.21.0/26", "eth1", "10.64.0.6", false), (outsideRange.Marker.Namespace, outsideRange.SourceCidr, outsideRange.Target, outsideRange.TranslatedIp, outsideRange.Enabled));
        var ipv6 = Assert.Single(rules, r => r.Id == "nat66:5000");
        Assert.True(ipv6.Enabled);
        Assert.Equal("fd00:eb00:62:120::/64", ipv6.SourceCidr);
    }

    [Fact]
    public async Task Lists_nothing_when_there_is_no_nat_configuration()
    {
        Assert.Empty(await provider.ListManagedRulesAsync(token));
        Assert.Equal(0, api.ShowConfigRequests);
    }

    [Fact]
    public async Task Reads_plain_outbound_interface_of_older_releases()
    {
        api.Seed("nat", 5000, """{"description":"k8s-snat:silv:team-a:uid-a","source":{"address":"10.62.20.0/26"},"outbound-interface":"eth0","translation":{"address":"10.64.0.5"}}""");

        var rule = Assert.Single(await provider.ListManagedRulesAsync(token));

        Assert.Equal("eth0", rule.Target);
    }

    [Fact]
    public async Task Update_replaces_the_rule_in_one_commit()
    {
        api.Seed("nat", 5000, """{"description":"k8s-snat:silv:team-a:uid-a","source":{"address":"10.62.20.0/26"},"outbound-interface":{"name":"eth0"},"translation":{"address":"10.64.0.5"},"disable":{}}""");
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.UpdateRuleAsync("nat:5000", new SnatRuleSpec(marker, "10.62.20.0/26", "eth1", "10.64.0.7"), token);

        Assert.Equal(("nat:5000", true), (rule.Id, rule.Enabled));
        var updated = api.Rule("nat", 5000)!;
        Assert.False(updated.ContainsKey("disable"));
        Assert.Equal("eth1", updated["outbound-interface"]!["name"]!.GetValue<string>());
        Assert.Equal("10.64.0.7", updated["translation"]!["address"]!.GetValue<string>());
        Assert.Equal(1, api.ConfigureRequests);
        Assert.Equal("delete", api.LastOperations![0]!["op"]!.GetValue<string>());
    }

    [Fact]
    public async Task Update_of_missing_rule_fails()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "eth0", "10.64.0.5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.UpdateRuleAsync("nat:5000", spec, token));
    }

    [Fact]
    public async Task Update_cannot_change_the_address_family()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "fd00:eb00:62:120::/64", "eth0", "2001:db8:64::5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.UpdateRuleAsync("nat:5000", spec, token));
    }

    [Fact]
    public async Task Delete_removes_the_rule_and_saves()
    {
        api.Seed("nat66", 5003, """{"description":"k8s-snat:silv:team-a:uid-a","source":{"prefix":"fd00::/64"}}""");

        await provider.DeleteRuleAsync("nat66:5003", token);

        Assert.Null(api.Rule("nat66", 5003));
        Assert.Equal(1, api.Saves);
    }

    [Fact]
    public async Task Delete_of_missing_rule_is_ignored()
    {
        await provider.DeleteRuleAsync("nat:5000", token);

        Assert.Equal(0, api.ConfigureRequests);
    }

    [Fact]
    public async Task Never_touches_unmarked_rules()
    {
        api.Seed("nat", 5000, """{"description":"manual"}""");
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "eth0", "10.64.0.5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.DeleteRuleAsync("nat:5000", token));
        await Assert.ThrowsAsync<SnatProviderException>(() => provider.UpdateRuleAsync("nat:5000", spec, token));
        Assert.Equal(0, api.ConfigureRequests);
        Assert.NotNull(api.Rule("nat", 5000));
    }

    [Fact]
    public async Task Does_not_save_when_disabled()
    {
        provider.Dispose();
        provider = CreateProvider(5000, 5999, saveConfig: false);

        await provider.CreateRuleAsync(new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "eth0", "10.64.0.5"), token);

        Assert.Equal(0, api.Saves);
    }

    [Fact]
    public async Task Reports_api_errors()
    {
        api.FailConfigure = "Commit failed: configuration is locked";
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "eth0", "10.64.0.5");

        var error = await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));

        Assert.Contains("configuration is locked", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, api.Saves);
    }

    [Fact]
    public async Task Works_with_the_synchronizer()
    {
        var marker = new RuleMarker("silv", "team-a", "uid-a");
        var desired = new SnatRuleSynchronizer.DesiredAllocation(
            marker,
            [new("10.62.20.0/26", "10.64.0.5"), new("fd00:eb00:62:120::/64", "2001:db8:64::5")],
            ["eth0"]);

        var first = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);
        var second = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);
        var deleted = await SnatRuleSynchronizer.DeleteAllocationRulesAsync(provider, marker, token);

        Assert.Equal(2, first.Created);
        Assert.Equal((0, 0, 0), (second.Created, second.Updated, second.Deleted));
        Assert.Equal(2, deleted);
        Assert.Null(api.Rule("nat", 5000));
        Assert.Null(api.Rule("nat66", 5000));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 9)]
    [InlineData(1, 1000000)]
    public void Rejects_invalid_rule_number_ranges(int from, int to)
    {
        Assert.Throws<InvalidOperationException>(() => CreateProvider(from, to));
    }

    [Theory]
    [InlineData("nat:5000", "nat", 5000)]
    [InlineData("nat66:1", "nat66", 1)]
    public void Parses_rule_ids(string id, string tree, int number)
    {
        Assert.Equal((tree, number), VyOSSnatProvider.ParseId(id));
    }

    [Theory]
    [InlineData("5000")]
    [InlineData("nat:")]
    [InlineData("nat:-1")]
    [InlineData("nat:0")]
    [InlineData("firewall:10")]
    [InlineData("nat:10:1")]
    public void Rejects_invalid_rule_ids(string id)
    {
        Assert.Throws<SnatProviderException>(() => VyOSSnatProvider.ParseId(id));
    }

    public void Dispose()
    {
        provider.Dispose();
        api.Dispose();
        File.Delete(keyFile);
    }

    private VyOSSnatProvider CreateProvider(int from, int to, bool saveConfig = true)
    {
        var options = new VyOSOptions
        {
            BaseUrl = "https://vyos.test",
            ApiKeyFile = keyFile,
            RuleNumberFrom = from,
            RuleNumberTo = to,
            SaveConfig = saveConfig,
        };
        return new VyOSSnatProvider("vyos", options, NullLogger<VyOSSnatProvider>.Instance, api);
    }

    /// <summary>
    /// Emulates /retrieve (exists, showConfig), /configure (set, delete as one transaction) and /config-file (save).
    /// </summary>
    private sealed class FakeVyOSApi : HttpMessageHandler
    {
        private JsonObject config = new();

        public List<string> Keys { get; } = [];

        public int ConfigureRequests { get; private set; }

        public int ShowConfigRequests { get; private set; }

        public int Saves { get; private set; }

        public JsonArray? LastOperations { get; private set; }

        /// <summary>If set, /configure fails with this error.</summary>
        public string? FailConfigure { get; set; }

        public void Seed(string tree, int number, string json)
        {
            Set([tree, "source", "rule", number.ToString(System.Globalization.CultureInfo.InvariantCulture)], null);
            var rules = (JsonObject)config[tree]!["source"]!["rule"]!;
            rules[number.ToString(System.Globalization.CultureInfo.InvariantCulture)] = JsonNode.Parse(json);
        }

        public JsonObject? Rule(string tree, int number)
        {
            return Find([tree, "source", "rule", number.ToString(System.Globalization.CultureInfo.InvariantCulture)]) as JsonObject;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);

            var form = ParseForm(await request.Content.ReadAsStringAsync(cancellationToken));
            Keys.Add(form["key"]);
            var data = JsonNode.Parse(form["data"])!;

            switch (request.RequestUri!.AbsolutePath)
            {
                case "/retrieve":
                {
                    var path = ToPath(data["path"]!);
                    var op = data["op"]!.GetValue<string>();
                    if (op == "exists")
                    {
                        return Success(JsonValue.Create(Find(path) is not null));
                    }

                    ShowConfigRequests++;
                    var node = Find(path);
                    return node is null
                        ? Failure(HttpStatusCode.BadRequest, "Configuration under specified path is empty")
                        : Success(node.DeepClone());
                }

                case "/configure":
                {
                    ConfigureRequests++;
                    LastOperations = data.AsArray();
                    if (FailConfigure is not null)
                    {
                        return Failure(HttpStatusCode.BadRequest, FailConfigure);
                    }

                    var candidate = config.DeepClone().AsObject();
                    var running = config;
                    config = candidate;
                    foreach (var operation in LastOperations)
                    {
                        var path = ToPath(operation!["path"]!);
                        var value = operation["value"]?.GetValue<string>();
                        switch (operation["op"]!.GetValue<string>())
                        {
                            case "set":
                                Set(path, value);
                                break;
                            case "delete":
                                Delete(path);
                                break;
                            default:
                                config = running;
                                return Failure(HttpStatusCode.BadRequest, "invalid operation");
                        }
                    }

                    return Success(null);
                }

                case "/config-file":
                    Assert.Equal("save", data["op"]!.GetValue<string>());
                    Saves++;
                    return Success(JsonValue.Create("Saving configuration to '/config/config.boot'..."));

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private JsonNode? Find(string[] path)
        {
            JsonNode? node = config;
            foreach (var element in path)
            {
                node = (node as JsonObject)?[element];
            }

            return node;
        }

        private void Set(string[] path, string? value)
        {
            var node = config;
            var last = value is null ? path.Length : path.Length - 1;
            for (var i = 0; i < last; i++)
            {
                if (node[path[i]] is not JsonObject child)
                {
                    child = new JsonObject();
                    node[path[i]] = child;
                }

                node = child;
            }

            if (value is not null)
            {
                node[path[^1]] = value;
            }
        }

        private void Delete(string[] path)
        {
            if (Find(path[..^1]) is JsonObject parent)
            {
                parent.Remove(path[^1]);
            }
        }

        private static string[] ToPath(JsonNode path)
        {
            return path.AsArray().Select(e => e!.GetValue<string>()).ToArray();
        }

        private static Dictionary<string, string> ParseForm(string body)
        {
            return body.Split('&')
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
        }

        private static HttpResponseMessage Success(JsonNode? data)
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["success"] = true, ["data"] = data, ["error"] = null });
        }

        private static HttpResponseMessage Failure(HttpStatusCode status, string error)
        {
            return Json(status, new JsonObject { ["success"] = false, ["data"] = null, ["error"] = error });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
        {
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
