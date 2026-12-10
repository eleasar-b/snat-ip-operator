using SnatIpOperator.Allocation;
using SnatIpOperator.Entities;
using SnatIpOperator.Kubernetes;

namespace SnatIpOperator.Tests;

public class Ipv4Tests
{
    [Theory]
    [InlineData("10.64.0.0/24", "10.64.0.0", "10.64.0.255", 256)]
    [InlineData("10.64.0.8/29", "10.64.0.8", "10.64.0.15", 8)]
    [InlineData("10.64.0.5/32", "10.64.0.5", "10.64.0.5", 1)]
    public void Parses_cidr(string text, string first, string last, long size)
    {
        var cidr = Ipv4Cidr.Parse(text);

        Assert.Equal(first, cidr.First.ToString());
        Assert.Equal(last, cidr.Last.ToString());
        Assert.Equal(size, cidr.Size);
        Assert.Equal(text, cidr.ToString());
    }

    [Theory]
    [InlineData("10.64.0.1/24")]
    [InlineData("10.64.0.0/33")]
    [InlineData("10.64.0.0")]
    [InlineData("fd00::/64")]
    [InlineData("10.64.0/24")]
    public void Rejects_invalid_cidr(string text)
    {
        Assert.False(Ipv4Cidr.TryParse(text, out _, out var error));
        Assert.NotEmpty(error);
    }
}

public class Ipv6Tests
{
    [Theory]
    [InlineData("2001:db8:64::/120", "2001:db8:64::", "2001:db8:64::ff")]
    [InlineData("fd00:eb00:62:120::/64", "fd00:eb00:62:120::", "fd00:eb00:62:120:ffff:ffff:ffff:ffff")]
    [InlineData("2001:db8::5/128", "2001:db8::5", "2001:db8::5")]
    public void Parses_cidr(string text, string first, string last)
    {
        var cidr = Ipv6Cidr.Parse(text);

        Assert.Equal(first, cidr.First.ToString());
        Assert.Equal(last, cidr.Last.ToString());
        Assert.Equal(text, cidr.ToString());
    }

    [Fact]
    public void Writes_canonical_form()
    {
        Assert.Equal("2001:db8::1", Ipv6Address.Parse("2001:0DB8:0000:0000:0000:0000:0000:0001").ToString());
        Assert.Equal("2001:db8:64::/120", Ipv6Cidr.Parse("2001:DB8:64:0::/120").ToString());
    }

    [Theory]
    [InlineData("2001:db8::1/64")]
    [InlineData("2001:db8::/129")]
    [InlineData("2001:db8::")]
    [InlineData("10.64.0.0/24")]
    [InlineData("fe80::%eth0/64")]
    public void Rejects_invalid_cidr(string text)
    {
        Assert.False(Ipv6Cidr.TryParse(text, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("10.64.0.0/24", "10.64.0.0/24")]
    [InlineData("10.64.0.5", "10.64.0.5")]
    [InlineData("FD00:EB00:0062:0120::/64", "fd00:eb00:62:120::/64")]
    [InlineData("2001:db8:0:0::5", "2001:db8::5")]
    [InlineData("not-an-ip", "not-an-ip")]
    public void Normalizes_text(string text, string expected)
    {
        Assert.Equal(expected, IpText.Normalize(text));
    }

    [Theory]
    [InlineData("10.64.0.0/24", IpFamily.Ipv4)]
    [InlineData("10.64.0.5", IpFamily.Ipv4)]
    [InlineData("fd00::/64", IpFamily.Ipv6)]
    [InlineData("2001:db8::5", IpFamily.Ipv6)]
    [InlineData("General", null)]
    public void Detects_family(string text, IpFamily? expected)
    {
        Assert.Equal(expected, IpText.FamilyOf(text));
    }
}

public class IpAllocatorTests
{
    private static readonly HashSet<Ipv4Address> None = [];

    [Fact]
    public void Skips_network_and_broadcast_address()
    {
        var cidrs = new[] { Ipv4Cidr.Parse("10.64.0.0/30") };

        var candidates = IpAllocator.Candidates(cidrs, None).Select(a => a.ToString()).ToList();

        Assert.Equal(["10.64.0.1", "10.64.0.2"], candidates);
    }

    [Fact]
    public void Uses_all_addresses_of_slash_32()
    {
        var cidrs = new[] { Ipv4Cidr.Parse("10.64.0.9/32") };

        Assert.Equal("10.64.0.9", IpAllocator.NextFree(cidrs, None, None)?.ToString());
    }

    [Fact]
    public void Returns_lowest_free_address_and_respects_reserved_and_blocked()
    {
        var cidrs = new[] { Ipv4Cidr.Parse("10.64.0.0/29") };
        var reserved = new HashSet<Ipv4Address> { Ipv4Address.Parse("10.64.0.1") };
        var blocked = new HashSet<Ipv4Address> { Ipv4Address.Parse("10.64.0.2"), Ipv4Address.Parse("10.64.0.4") };

        Assert.Equal("10.64.0.3", IpAllocator.NextFree(cidrs, reserved, blocked)?.ToString());
        Assert.Equal(5, IpAllocator.Capacity(cidrs, reserved));
    }

    [Fact]
    public void Returns_null_when_exhausted()
    {
        var cidrs = new[] { Ipv4Cidr.Parse("10.64.0.0/30") };
        var blocked = new HashSet<Ipv4Address> { Ipv4Address.Parse("10.64.0.1"), Ipv4Address.Parse("10.64.0.2") };

        Assert.Null(IpAllocator.NextFree(cidrs, None, blocked));
    }

    [Fact]
    public void Walks_multiple_cidrs_in_order_without_duplicates()
    {
        var cidrs = new[] { Ipv4Cidr.Parse("10.65.0.0/30"), Ipv4Cidr.Parse("10.64.0.0/30"), Ipv4Cidr.Parse("10.64.0.0/30") };

        var candidates = IpAllocator.Candidates(cidrs, None).Select(a => a.ToString()).ToList();

        Assert.Equal(["10.64.0.1", "10.64.0.2", "10.65.0.1", "10.65.0.2"], candidates);
    }
}

public class Ipv6AllocatorTests
{
    private static readonly HashSet<Ipv6Address> None = [];

    [Fact]
    public void Skips_subnet_router_anycast_address_but_not_the_last_address()
    {
        var cidrs = new[] { Ipv6Cidr.Parse("2001:db8:64::/126") };

        var candidates = IpAllocator.Candidates(cidrs, None).Select(a => a.ToString()).ToList();

        Assert.Equal(["2001:db8:64::1", "2001:db8:64::2", "2001:db8:64::3"], candidates);
        Assert.Equal((UInt128)3, IpAllocator.Capacity(cidrs, None));
    }

    [Fact]
    public void Uses_all_addresses_of_slash_127_and_slash_128()
    {
        var cidrs = new[] { Ipv6Cidr.Parse("2001:db8:64::10/127"), Ipv6Cidr.Parse("2001:db8:64::20/128") };

        var candidates = IpAllocator.Candidates(cidrs, None).Select(a => a.ToString()).ToList();

        Assert.Equal(["2001:db8:64::10", "2001:db8:64::11", "2001:db8:64::20"], candidates);
        Assert.Equal((UInt128)3, IpAllocator.Capacity(cidrs, None));
    }

    [Fact]
    public void Returns_lowest_free_address_and_respects_reserved_and_blocked()
    {
        var cidrs = new[] { Ipv6Cidr.Parse("2001:db8:64::/64") };
        var reserved = new HashSet<Ipv6Address> { Ipv6Address.Parse("2001:db8:64::1") };
        var blocked = new HashSet<Ipv6Address> { Ipv6Address.Parse("2001:db8:64::2"), Ipv6Address.Parse("2001:db8:64::4") };

        Assert.Equal("2001:db8:64::3", IpAllocator.NextFree(cidrs, reserved, blocked)?.ToString());
    }

    [Fact]
    public void Computes_capacity_of_large_and_nested_prefixes()
    {
        var cidrs = new[] { Ipv6Cidr.Parse("2001:db8:64::/64"), Ipv6Cidr.Parse("2001:db8:64::/120") };
        var reserved = new HashSet<Ipv6Address>
        {
            Ipv6Address.Parse("2001:db8:64::1"),
            Ipv6Address.Parse("2001:db8:64::"),
            Ipv6Address.Parse("2001:db8:99::1"),
        };

        Assert.Equal((UInt128.One << 64) - 2, IpAllocator.Capacity(cidrs, reserved));
    }

    [Fact]
    public void Returns_null_when_exhausted()
    {
        var cidrs = new[] { Ipv6Cidr.Parse("2001:db8:64::/127") };
        var blocked = new HashSet<Ipv6Address> { Ipv6Address.Parse("2001:db8:64::"), Ipv6Address.Parse("2001:db8:64::1") };

        Assert.Null(IpAllocator.NextFree(cidrs, None, blocked));
    }
}

public class GoDurationTests
{
    [Theory]
    [InlineData("720h", 720 * 60)]
    [InlineData("1h30m", 90)]
    [InlineData("90s", 1.5)]
    public void Parses_durations(string text, double minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), GoDuration.Parse(text));
    }

    [Theory]
    [InlineData("30d")]
    [InlineData("h")]
    [InlineData("10h x")]
    public void Rejects_invalid_durations(string text)
    {
        Assert.Throws<FormatException>(() => GoDuration.Parse(text));
    }
}

public class PoolValidationTests
{
    [Fact]
    public void Accepts_valid_pool()
    {
        var pool = new V1Alpha1SnatIpPool
        {
            Spec = new V1Alpha1SnatIpPool.EntitySpec
            {
                Cidrs = ["10.64.0.0/24"],
                Reserved = ["10.64.0.1"],
                Targets = ["General"],
                ProviderRef = "unifi",
            },
        };

        Assert.True(SnatAllocationService.TryParsePool(pool, out var parsed, out _));
        Assert.Single(parsed.Ipv4Cidrs);
        Assert.Single(parsed.Ipv4Reserved);
        Assert.False(parsed.HasIpv6);
    }

    [Fact]
    public void Splits_dual_stack_pool_by_family()
    {
        var pool = new V1Alpha1SnatIpPool
        {
            Spec = new V1Alpha1SnatIpPool.EntitySpec
            {
                Cidrs = ["10.64.0.0/24", "2001:db8:64::/120"],
                Reserved = ["10.64.0.1", "2001:db8:64::1"],
                Targets = ["General"],
                ProviderRef = "unifi",
            },
        };

        Assert.True(SnatAllocationService.TryParsePool(pool, out var parsed, out _));
        Assert.Equal("10.64.0.0/24", Assert.Single(parsed.Ipv4Cidrs).ToString());
        Assert.Equal("2001:db8:64::/120", Assert.Single(parsed.Ipv6Cidrs).ToString());
        Assert.Equal("10.64.0.1", Assert.Single(parsed.Ipv4Reserved).ToString());
        Assert.Equal("2001:db8:64::1", Assert.Single(parsed.Ipv6Reserved).ToString());
    }

    [Fact]
    public void Accepts_ipv6_only_pool()
    {
        var pool = new V1Alpha1SnatIpPool
        {
            Spec = new V1Alpha1SnatIpPool.EntitySpec
            {
                Cidrs = ["2001:db8:64::/120"],
                Targets = ["General"],
                ProviderRef = "unifi",
            },
        };

        Assert.True(SnatAllocationService.TryParsePool(pool, out var parsed, out _));
        Assert.False(parsed.HasIpv4);
        Assert.True(parsed.HasIpv6);
    }

    [Theory]
    [InlineData("10.64.0.1/24", "10.64.0.1", "720h")]
    [InlineData("10.64.0.0/24", "broken", "720h")]
    [InlineData("10.64.0.0/24", "10.64.0.1", "30d")]
    [InlineData("2001:db8:64::1/120", "10.64.0.1", "720h")]
    [InlineData("General", "10.64.0.1", "720h")]
    [InlineData("2001:db8:64::/120", "2001:db8:64::zz", "720h")]
    public void Rejects_invalid_pool(string cidr, string reserved, string quarantine)
    {
        var pool = new V1Alpha1SnatIpPool
        {
            Spec = new V1Alpha1SnatIpPool.EntitySpec
            {
                Cidrs = [cidr],
                Reserved = [reserved],
                Quarantine = new V1Alpha1SnatIpPool.QuarantineSpec { Duration = quarantine },
            },
        };

        Assert.False(SnatAllocationService.TryParsePool(pool, out _, out var error));
        Assert.NotEmpty(error);
    }
}

public class DesiredSourcesTests
{
    [Fact]
    public void Translates_each_pod_cidr_with_the_address_of_its_family()
    {
        var podPool = PodPool(["10.62.20.0/26"], ["fd00:eb00:62:120::/64"]);
        var allocation = Allocation("10.64.0.5", "2001:db8:64::5");

        var (sources, notes) = SnatAllocationService.DesiredSources(podPool, allocation);

        Assert.Equal(
            [("10.62.20.0/26", "10.64.0.5"), ("fd00:eb00:62:120::/64", "2001:db8:64::5")],
            sources.Select(s => (s.SourceCidr, s.TranslatedIp)));
        Assert.Empty(notes);
    }

    [Fact]
    public void Leaves_pod_cidrs_of_a_family_without_snat_address_untranslated()
    {
        var podPool = PodPool(["10.62.20.0/26"], ["fd00:eb00:62:120::/64"]);
        var allocation = Allocation("10.64.0.5", null);

        var (sources, notes) = SnatAllocationService.DesiredSources(podPool, allocation);

        Assert.Equal("10.62.20.0/26", Assert.Single(sources).SourceCidr);
        Assert.Contains("IPv6", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void Ignores_unused_snat_addresses()
    {
        var podPool = PodPool(["10.62.20.0/26"], []);
        var allocation = Allocation("10.64.0.5", "2001:db8:64::5");

        var (sources, notes) = SnatAllocationService.DesiredSources(podPool, allocation);

        Assert.Single(sources);
        Assert.Empty(notes);
    }

    private static V2Alpha1CiliumPodIpPool PodPool(List<string> ipv4, List<string> ipv6)
    {
        return new V2Alpha1CiliumPodIpPool
        {
            Spec = new V2Alpha1CiliumPodIpPool.EntitySpec
            {
                Ipv4 = ipv4.Count > 0 ? new V2Alpha1CiliumPodIpPool.PoolSpec { Cidrs = ipv4 } : null,
                Ipv6 = ipv6.Count > 0 ? new V2Alpha1CiliumPodIpPool.PoolSpec { Cidrs = ipv6 } : null,
            },
        };
    }

    private static V1Alpha1SnatIpAllocation Allocation(string? ipv4, string? ipv6)
    {
        return new V1Alpha1SnatIpAllocation
        {
            Spec = new V1Alpha1SnatIpAllocation.EntitySpec { Ip = ipv4, Ipv6 = ipv6 },
        };
    }
}
