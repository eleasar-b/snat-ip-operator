using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using SnatIpOperator.Configuration;
using SnatIpOperator.Firewall;
using SnatIpOperator.Firewall.UniFi;

namespace SnatIpOperator.Tests;

/// <summary>
/// Verifies paths and payloads against an emulated v2 NAT API.
/// The real console behaviour is verified by the spike in spike/unifi-nat-spike.sh.
/// </summary>
public sealed class UniFiSnatProviderTests : IDisposable
{
    private readonly FakeUniFiApi api = new();
    private readonly string keyFile = Path.GetTempFileName();
    private readonly UniFiSnatProvider provider;
    private readonly CancellationToken token = TestContext.Current.CancellationToken;

    public UniFiSnatProviderTests()
    {
        File.WriteAllText(keyFile, "secret-key\n");
        var options = new UniFiOptions { BaseUrl = "https://unifi.test", Site = "default", ApiKeyFile = keyFile };
        provider = new UniFiSnatProvider("unifi", options, NullLogger<UniFiSnatProvider>.Instance, api);
    }

    [Fact]
    public async Task Creates_snat_rule_with_expected_payload()
    {
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "10.62.20.0/26", "General", "10.64.0.5"), token);

        var posted = Assert.Single(api.Posted);
        Assert.Equal("SNAT", posted["type"]!.GetValue<string>());
        Assert.Equal("net-general", posted["out_interface"]!.GetValue<string>());
        Assert.Equal("10.64.0.5", posted["ip_address"]!.GetValue<string>());
        Assert.Equal("10.62.20.0/26", posted["source_filter"]!["address"]!.GetValue<string>());
        Assert.Equal(marker.ToString(), posted["description"]!.GetValue<string>());
        Assert.Equal(8, posted["rule_index"]!.GetValue<int>());
        Assert.Equal(("General", "10.64.0.5"), (rule.Target, rule.TranslatedIp));
        Assert.All(api.Requests, r => Assert.Equal("secret-key", r.Headers.GetValues("X-API-KEY").Single()));
    }

    [Fact]
    public async Task Creates_ipv4_rules_with_ip_version_ipv4()
    {
        await provider.CreateRuleAsync(new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "General", "10.64.0.5"), token);

        Assert.Equal("IPV4", Assert.Single(api.Posted)["ip_version"]!.GetValue<string>());
    }

    [Fact]
    public async Task Creates_ipv6_rules_with_ip_version_ipv6()
    {
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "fd00:eb00:62:120::/64", "General", "2001:db8:64::5"), token);

        var posted = Assert.Single(api.Posted);
        Assert.Equal("IPV6", posted["ip_version"]!.GetValue<string>());
        Assert.Equal("2001:db8:64::5", posted["ip_address"]!.GetValue<string>());
        Assert.Equal("fd00:eb00:62:120::/64", posted["source_filter"]!["address"]!.GetValue<string>());
        Assert.Equal(("fd00:eb00:62:120::/64", "2001:db8:64::5"), (rule.SourceCidr, rule.TranslatedIp));
    }

    [Fact]
    public async Task Finds_created_rule_when_the_console_rewrites_ipv6_notation()
    {
        api.UppercaseAddresses = true;
        var marker = new RuleMarker("silv", "team-a", "uid-a");

        var rule = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "fd00:eb00:62:120::/64", "General", "2001:db8:64::5"), token);

        Assert.Equal("FD00:EB00:62:120::/64", rule.SourceCidr);
    }

    [Fact]
    public async Task Rejects_rules_that_mix_address_families()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "fd00:eb00:62:120::/64", "General", "10.64.0.5");

        await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));
        Assert.Empty(api.Posted);
    }

    [Fact]
    public async Task Lists_only_marked_snat_rules()
    {
        await provider.CreateRuleAsync(new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "General", "10.64.0.5"), token);

        var rules = await provider.ListManagedRulesAsync(token);

        var rule = Assert.Single(rules);
        Assert.Equal("team-a", rule.Marker.Namespace);
    }

    [Fact]
    public async Task Update_sends_full_document_back()
    {
        var marker = new RuleMarker("silv", "team-a", "uid-a");
        var created = await provider.CreateRuleAsync(new SnatRuleSpec(marker, "10.62.20.0/26", "General", "10.64.0.5"), token);

        await provider.UpdateRuleAsync(created.Id, new SnatRuleSpec(marker, "10.62.20.0/26", "Sensitive", "10.64.0.7"), token);

        var put = Assert.Single(api.Put);
        Assert.Equal("net-sensitive", put["out_interface"]!.GetValue<string>());
        Assert.Equal("10.64.0.7", put["ip_address"]!.GetValue<string>());
        Assert.Equal("all", put["protocol"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_network_fails_clearly()
    {
        var spec = new SnatRuleSpec(new RuleMarker("silv", "team-a", "uid-a"), "10.62.20.0/26", "DoesNotExist", "10.64.0.5");

        var error = await Assert.ThrowsAsync<SnatProviderException>(() => provider.CreateRuleAsync(spec, token));
        Assert.Contains("DoesNotExist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_of_missing_rule_is_ignored()
    {
        await provider.DeleteRuleAsync("does-not-exist", token);
    }

    [Theory]
    [InlineData("[{\"_id\":\"a\"}]")]
    [InlineData("{\"data\":[{\"_id\":\"a\"}]}")]
    [InlineData("{\"_id\":\"a\"}")]
    public void Unwraps_all_response_shapes(string json)
    {
        var list = UniFiSnatProvider.UnwrapList(JsonNode.Parse(json));

        Assert.Equal("a", Assert.Single(list)["_id"]!.GetValue<string>());
    }

    public void Dispose()
    {
        provider.Dispose();
        api.Dispose();
        File.Delete(keyFile);
    }

    private sealed class FakeUniFiApi : HttpMessageHandler
    {
        private readonly List<JsonObject> rules =
        [
            JsonNode.Parse("""{"_id":"pre","type":"MASQUERADE","is_predefined":true,"rule_index":30000,"description":"Auto"}""")!.AsObject(),
            JsonNode.Parse("""{"_id":"man","type":"DNAT","is_predefined":false,"rule_index":7,"description":"Webserver"}""")!.AsObject(),
        ];

        private int nextId;

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<JsonObject> Posted { get; } = [];

        public List<JsonObject> Put { get; } = [];

        /// <summary>Stores addresses in upper case, like a console that rewrites the notation.</summary>
        public bool UppercaseAddresses { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))?.AsObject();

            if (path == "/proxy/network/api/s/default/rest/networkconf")
            {
                return Json("""{"meta":{"rc":"ok"},"data":[{"_id":"net-general","name":"General"},{"_id":"net-sensitive","name":"Sensitive"}]}""");
            }

            const string nat = "/proxy/network/v2/api/site/default/nat";
            if (path == nat && request.Method == HttpMethod.Get)
            {
                return Json(new JsonArray([.. rules.Select(r => r.DeepClone())]).ToJsonString());
            }

            if (path == nat && request.Method == HttpMethod.Post)
            {
                body!["_id"] = $"r{++nextId}";
                if (UppercaseAddresses && body["source_filter"] is JsonObject source)
                {
                    source["address"] = source["address"]!.GetValue<string>().ToUpperInvariant();
                }

                rules.Add(body);
                Posted.Add(body);
                return Json(body.ToJsonString());
            }

            if (path.StartsWith(nat + "/", StringComparison.Ordinal))
            {
                var id = path[(nat.Length + 1)..];
                var index = rules.FindIndex(r => r["_id"]!.GetValue<string>() == id);
                if (index < 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (request.Method == HttpMethod.Put)
                {
                    rules[index] = body!;
                    Put.Add(body!);
                    return Json(body!.ToJsonString());
                }

                rules.RemoveAt(index);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }
}
