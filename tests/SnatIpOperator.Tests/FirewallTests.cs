using Microsoft.Extensions.Time.Testing;

using SnatIpOperator.Entities;
using SnatIpOperator.Firewall;
using SnatIpOperator.Firewall.Fake;

namespace SnatIpOperator.Tests;

public class RuleMarkerTests
{
    [Fact]
    public void Round_trips()
    {
        var marker = new RuleMarker("silv", "team-a", "4b1f2c3d-0000-4000-8000-000000000001");

        Assert.True(RuleMarker.TryParse(marker.ToString(), out var parsed));
        Assert.Equal(marker, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("manual rule")]
    [InlineData("k8s-snat:silv:team-a")]
    [InlineData("k8s-snat:silv::uid")]
    public void Ignores_foreign_descriptions(string? description)
    {
        Assert.False(RuleMarker.TryParse(description, out _));
    }
}

public class SnatRuleSynchronizerTests
{
    private static readonly RuleMarker TeamA = new("silv", "team-a", "uid-a");
    private static readonly RuleMarker TeamB = new("silv", "team-b", "uid-b");

    private readonly InMemorySnatProvider provider = new();
    private readonly CancellationToken token = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Translates_each_address_family_to_its_own_ip()
    {
        var desired = new SnatRuleSynchronizer.DesiredAllocation(
            TeamA,
            [
                new SnatRuleSynchronizer.DesiredSource("10.62.20.0/26", "10.64.0.5"),
                new SnatRuleSynchronizer.DesiredSource("fd00:eb00:62:120::/64", "2001:db8:64::5"),
            ],
            ["General"]);

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);

        Assert.Equal(2, result.Created);
        Assert.Equal(
            [("10.62.20.0/26", "10.64.0.5"), ("fd00:eb00:62:120::/64", "2001:db8:64::5")],
            provider.AllRules.Select(r => (r.SourceCidr, r.TranslatedIp)).Order());
    }

    [Fact]
    public async Task Treats_differently_written_ipv6_addresses_as_equal()
    {
        provider.Seed(new SnatRule("x1", TeamA, "FD00:EB00:0062:0120:0000:0000:0000:0000/64", "General", "2001:DB8:64:0::5", true));

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("2001:db8:64::5", ["fd00:eb00:62:120::/64"]), ["General"]),
            token);

        Assert.Equal((0, 0, 0), (result.Created, result.Updated, result.Deleted));
        Assert.Equal("x1", Assert.Single(provider.AllRules).Id);
    }

    [Fact]
    public async Task Creates_one_rule_per_source_and_target()
    {
        var desired = new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26", "10.62.21.0/26"]), ["General", "Sensitive"]);

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);

        Assert.Equal(4, result.Created);
        Assert.Equal(4, provider.AllRules.Count);
        Assert.All(provider.AllRules, r => Assert.Equal("10.64.0.5", r.TranslatedIp));
    }

    [Fact]
    public async Task Is_idempotent()
    {
        var desired = new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26"]), ["General"]);
        await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);

        var second = await SnatRuleSynchronizer.SyncAllocationAsync(provider, desired, token);

        Assert.Equal((0, 0, 0), (second.Created, second.Updated, second.Deleted));
        Assert.Single(provider.AllRules);
    }

    [Fact]
    public async Task Follows_changed_pod_cidrs_and_targets()
    {
        await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26"]), ["General", "Sensitive"]),
            token);

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.30.0/26"]), ["General"]),
            token);

        Assert.Equal((1, 0, 2), (result.Created, result.Updated, result.Deleted));
        var rule = Assert.Single(provider.AllRules);
        Assert.Equal(("10.62.30.0/26", "General"), (rule.SourceCidr, rule.Target));
    }

    [Fact]
    public async Task Repairs_drift_on_translated_ip_and_disabled_rules()
    {
        provider.Seed(new SnatRule("x1", TeamA, "10.62.20.0/26", "General", "10.64.0.99", false));

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26"]), ["General"]),
            token);

        Assert.Equal(1, result.Updated);
        var rule = Assert.Single(provider.AllRules);
        Assert.Equal("10.64.0.5", rule.TranslatedIp);
        Assert.True(rule.Enabled);
    }

    [Fact]
    public async Task Removes_duplicates()
    {
        provider.Seed(new SnatRule("x1", TeamA, "10.62.20.0/26", "General", "10.64.0.5", true));
        provider.Seed(new SnatRule("x2", TeamA, "10.62.20.0/26", "General", "10.64.0.5", true));

        var result = await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26"]), ["General"]),
            token);

        Assert.Equal(1, result.Deleted);
        Assert.Single(provider.AllRules);
    }

    [Fact]
    public async Task Does_not_touch_rules_of_other_allocations()
    {
        provider.Seed(new SnatRule("b1", TeamB, "10.62.40.0/26", "General", "10.64.0.6", true));

        await SnatRuleSynchronizer.SyncAllocationAsync(
            provider,
            new SnatRuleSynchronizer.DesiredAllocation(TeamA, Sources("10.64.0.5", ["10.62.20.0/26"]), ["General"]),
            token);
        await SnatRuleSynchronizer.DeleteAllocationRulesAsync(provider, TeamA, token);

        var rule = Assert.Single(provider.AllRules);
        Assert.Equal("b1", rule.Id);
    }

    [Fact]
    public async Task Deletes_orphans_only_of_own_cluster()
    {
        provider.Seed(new SnatRule("a1", TeamA, "10.62.20.0/26", "General", "10.64.0.5", true));
        provider.Seed(new SnatRule("b1", TeamB, "10.62.40.0/26", "General", "10.64.0.6", true));
        provider.Seed(new SnatRule("p1", new RuleMarker("prod", "team-x", "uid-x"), "10.70.0.0/26", "General", "10.80.0.5", true));

        var deleted = await SnatRuleSynchronizer.DeleteOrphansAsync(provider, "silv", new HashSet<string> { "uid-a" }, token);

        Assert.Equal(1, deleted);
        Assert.Equal(["a1", "p1"], provider.AllRules.Select(r => r.Id).Order());
    }

    private static List<SnatRuleSynchronizer.DesiredSource> Sources(string translatedIp, IEnumerable<string> sourceCidrs)
    {
        return sourceCidrs.Select(cidr => new SnatRuleSynchronizer.DesiredSource(cidr, translatedIp)).ToList();
    }
}

public class ConditionTests
{
    [Fact]
    public void Only_changes_transition_time_when_status_changes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var conditions = new List<Condition>();

        Assert.True(conditions.Set("Ready", false, "Pending", "", time));
        var first = conditions[0].LastTransitionTime;

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(conditions.Set("Ready", false, "Pending", "", time));
        Assert.True(conditions.Set("Ready", false, "FirewallError", "x", time));
        Assert.Equal(first, conditions[0].LastTransitionTime);

        Assert.True(conditions.Set("Ready", true, "RuleApplied", "", time));
        Assert.Equal(time.GetUtcNow().UtcDateTime, conditions[0].LastTransitionTime);
    }
}
