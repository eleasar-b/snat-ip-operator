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

        Assert.True(SnatAllocationService.TryParsePool(pool, out var cidrs, out var reserved, out _));
        Assert.Single(cidrs);
        Assert.Single(reserved);
    }

    [Theory]
    [InlineData("10.64.0.1/24", "10.64.0.1", "720h")]
    [InlineData("10.64.0.0/24", "broken", "720h")]
    [InlineData("10.64.0.0/24", "10.64.0.1", "30d")]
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

        Assert.False(SnatAllocationService.TryParsePool(pool, out _, out _, out var error));
        Assert.NotEmpty(error);
    }
}
