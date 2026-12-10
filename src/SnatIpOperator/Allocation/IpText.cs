using System.Globalization;

namespace SnatIpOperator.Allocation;

public enum IpFamily
{
    Ipv4,
    Ipv6,
}

/// <summary>
/// Helpers for addresses and CIDRs given as text, e.g. from Kubernetes objects or the firewall API.
/// </summary>
public static class IpText
{
    /// <summary>Address family of an address or CIDR. null if the text is neither.</summary>
    public static IpFamily? FamilyOf(string? text)
    {
        var address = text?.Split('/')[0];
        if (Ipv4Address.TryParse(address, out _))
        {
            return IpFamily.Ipv4;
        }

        if (Ipv6Address.TryParse(address, out _))
        {
            return IpFamily.Ipv6;
        }

        return null;
    }

    /// <summary>
    /// Canonical form of an address or CIDR, so that <c>FD00:0::1/64</c> and <c>fd00::1/64</c> compare equal.
    /// Text that is neither is returned unchanged.
    /// </summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var parts = text.Trim().Split('/');
        if (parts.Length > 2)
        {
            return text;
        }

        string address;
        if (Ipv4Address.TryParse(parts[0], out var ipv4))
        {
            address = ipv4.ToString();
        }
        else if (Ipv6Address.TryParse(parts[0], out var ipv6))
        {
            address = ipv6.ToString();
        }
        else
        {
            return text;
        }

        if (parts.Length == 1)
        {
            return address;
        }

        return int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            ? string.Create(CultureInfo.InvariantCulture, $"{address}/{prefix}")
            : text;
    }
}
