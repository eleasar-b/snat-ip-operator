namespace SnatIpOperator.Allocation;

/// <summary>
/// Reine Vergabelogik ohne Kubernetes-Abhängigkeit.
/// </summary>
public static class IpAllocator
{
    /// <summary>
    /// Alle vergebbaren Adressen der CIDRs in aufsteigender Reihenfolge, ohne reservierte Adressen.
    /// Bei Präfixen kürzer als /31 werden Netz- und Broadcast-Adresse übersprungen.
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
    /// Niedrigste Adresse, die weder belegt noch in Quarantäne ist. null, wenn der Pool erschöpft ist.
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
}
