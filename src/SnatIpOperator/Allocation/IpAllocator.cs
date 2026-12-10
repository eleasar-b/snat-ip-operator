namespace SnatIpOperator.Allocation;

/// <summary>
/// Pure allocation logic without Kubernetes dependencies. Addresses are handed out lowest first.
/// </summary>
public static class IpAllocator
{
    /// <summary>
    /// All assignable addresses of the CIDRs in ascending order, excluding reserved addresses.
    /// For prefixes shorter than /31 the network and broadcast addresses are skipped.
    /// </summary>
    public static IEnumerable<Ipv4Address> Candidates(IEnumerable<Ipv4Cidr> cidrs, IReadOnlySet<Ipv4Address> reserved)
    {
        ArgumentNullException.ThrowIfNull(cidrs);
        ArgumentNullException.ThrowIfNull(reserved);

        var seen = new HashSet<Ipv4Address>();
        foreach (var cidr in cidrs.OrderBy(c => c.Network))
        {
            var first = cidr.First.Value;
            var last = cidr.Last.Value;
            if (cidr.PrefixLength < 31)
            {
                first++;
                last--;
            }

            for (var value = (long)first; value <= last; value++)
            {
                var address = new Ipv4Address((uint)value);
                if (!reserved.Contains(address) && seen.Add(address))
                {
                    yield return address;
                }
            }
        }
    }

    public static int Capacity(IEnumerable<Ipv4Cidr> cidrs, IReadOnlySet<Ipv4Address> reserved)
    {
        return Candidates(cidrs, reserved).Count();
    }

    /// <summary>
    /// Lowest address that is neither allocated nor quarantined. null if the pool is exhausted.
    /// </summary>
    public static Ipv4Address? NextFree(
        IEnumerable<Ipv4Cidr> cidrs,
        IReadOnlySet<Ipv4Address> reserved,
        IReadOnlySet<Ipv4Address> blocked)
    {
        ArgumentNullException.ThrowIfNull(blocked);

        foreach (var candidate in Candidates(cidrs, reserved))
        {
            if (!blocked.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// All assignable IPv6 addresses of the CIDRs in ascending order, excluding reserved addresses.
    /// For prefixes shorter than /127 the subnet-router anycast address (all host bits zero) is skipped.
    /// IPv6 has no broadcast address, so the last address is assignable.
    /// </summary>
    public static IEnumerable<Ipv6Address> Candidates(IEnumerable<Ipv6Cidr> cidrs, IReadOnlySet<Ipv6Address> reserved)
    {
        ArgumentNullException.ThrowIfNull(cidrs);
        ArgumentNullException.ThrowIfNull(reserved);

        return CandidatesIterator(Merge(cidrs), reserved);
    }

    /// <summary>
    /// Number of assignable IPv6 addresses. Computed arithmetically because IPv6 ranges are too large to enumerate.
    /// </summary>
    public static UInt128 Capacity(IEnumerable<Ipv6Cidr> cidrs, IReadOnlySet<Ipv6Address> reserved)
    {
        ArgumentNullException.ThrowIfNull(cidrs);
        ArgumentNullException.ThrowIfNull(reserved);

        var merged = Merge(cidrs);
        var total = UInt128.Zero;
        foreach (var cidr in merged)
        {
            var size = cidr.Size;
            if (cidr.PrefixLength < 127)
            {
                size--;
            }

            total = UInt128.MaxValue - total < size ? UInt128.MaxValue : total + size;
        }

        var excluded = reserved.Count(address => merged.Any(cidr => IsCandidate(cidr, address)));
        return total < (UInt128)excluded ? UInt128.Zero : total - (UInt128)excluded;
    }

    /// <summary>
    /// Lowest IPv6 address that is neither allocated nor quarantined. null if the pool is exhausted.
    /// </summary>
    public static Ipv6Address? NextFree(
        IEnumerable<Ipv6Cidr> cidrs,
        IReadOnlySet<Ipv6Address> reserved,
        IReadOnlySet<Ipv6Address> blocked)
    {
        ArgumentNullException.ThrowIfNull(blocked);

        foreach (var candidate in Candidates(cidrs, reserved))
        {
            if (!blocked.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<Ipv6Address> CandidatesIterator(List<Ipv6Cidr> merged, IReadOnlySet<Ipv6Address> reserved)
    {
        foreach (var cidr in merged)
        {
            var value = cidr.First.Value;
            var last = cidr.Last.Value;
            if (cidr.PrefixLength < 127)
            {
                value++;
            }

            while (true)
            {
                var address = new Ipv6Address(value);
                if (!reserved.Contains(address))
                {
                    yield return address;
                }

                // Explicit end check instead of value <= last: last can be UInt128.MaxValue.
                if (value == last)
                {
                    break;
                }

                value++;
            }
        }
    }

    /// <summary>
    /// Sorts the CIDRs and drops CIDRs contained in another one. Two CIDRs are either nested or disjoint.
    /// </summary>
    private static List<Ipv6Cidr> Merge(IEnumerable<Ipv6Cidr> cidrs)
    {
        var merged = new List<Ipv6Cidr>();
        foreach (var cidr in cidrs.OrderBy(c => c.Network).ThenBy(c => c.PrefixLength))
        {
            if (merged.Count == 0 || !merged[^1].Contains(cidr.First))
            {
                merged.Add(cidr);
            }
        }

        return merged;
    }

    private static bool IsCandidate(Ipv6Cidr cidr, Ipv6Address address)
    {
        return cidr.Contains(address) && (cidr.PrefixLength >= 127 || address != cidr.First);
    }
}
