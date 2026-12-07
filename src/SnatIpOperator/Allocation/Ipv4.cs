using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SnatIpOperator.Allocation;

/// <summary>
/// IPv4 address as an unsigned 32-bit integer, so ranges can be iterated easily.
/// </summary>
public readonly record struct Ipv4Address(uint Value) : IComparable<Ipv4Address>
{
    public static Ipv4Address Parse(string text)
    {
        if (!TryParse(text, out var address))
        {
            throw new FormatException($"'{text}' is not a valid IPv4 address.");
        }

        return address;
    }

    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4Address address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)
            || text.Count(c => c == '.') != 3
            || !IPAddress.TryParse(text, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = ip.GetAddressBytes();
        address = new Ipv4Address(((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3]);
        return true;
    }

    public int CompareTo(Ipv4Address other)
    {
        return Value.CompareTo(other.Value);
    }

    public override string ToString()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(Value >> 24) & 0xFF}.{(Value >> 16) & 0xFF}.{(Value >> 8) & 0xFF}.{Value & 0xFF}");
    }

    public static bool operator <(Ipv4Address left, Ipv4Address right)
    {
        return left.Value < right.Value;
    }

    public static bool operator >(Ipv4Address left, Ipv4Address right)
    {
        return left.Value > right.Value;
    }

    public static bool operator <=(Ipv4Address left, Ipv4Address right)
    {
        return left.Value <= right.Value;
    }

    public static bool operator >=(Ipv4Address left, Ipv4Address right)
    {
        return left.Value >= right.Value;
    }
}

/// <summary>
/// IPv4 CIDR. The host bits of the network address must be zero.
/// </summary>
public readonly record struct Ipv4Cidr(Ipv4Address Network, int PrefixLength)
{
    public Ipv4Address First => Network;

    public Ipv4Address Last => new(Network.Value | HostMask);

    public long Size => 1L << (32 - PrefixLength);

    private uint HostMask => PrefixLength == 0 ? uint.MaxValue : (1u << (32 - PrefixLength)) - 1;

    public static Ipv4Cidr Parse(string text)
    {
        if (!TryParse(text, out var cidr, out var error))
        {
            throw new FormatException(error);
        }

        return cidr;
    }

    public static bool TryParse(string? text, out Ipv4Cidr cidr, out string error)
    {
        cidr = default;
        error = string.Empty;
        var parts = text?.Split('/');
        if (parts is not { Length: 2 }
            || !Ipv4Address.TryParse(parts[0], out var network)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix is < 0 or > 32)
        {
            error = $"'{text}' is not a valid IPv4 CIDR.";
            return false;
        }

        var candidate = new Ipv4Cidr(network, prefix);
        if ((network.Value & candidate.HostMask) != 0)
        {
            error = $"'{text}' has host bits set.";
            return false;
        }

        cidr = candidate;
        return true;
    }

    public bool Contains(Ipv4Address address)
    {
        return address >= First && address <= Last;
    }

    public override string ToString()
    {
        return string.Create(CultureInfo.InvariantCulture, $"{Network}/{PrefixLength}");
    }
}
