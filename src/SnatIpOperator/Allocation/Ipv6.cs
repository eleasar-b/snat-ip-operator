using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SnatIpOperator.Allocation;

/// <summary>
/// IPv6 address as an unsigned 128-bit integer, so ranges can be iterated easily.
/// </summary>
public readonly record struct Ipv6Address(UInt128 Value) : IComparable<Ipv6Address>
{
    public static Ipv6Address Parse(string text)
    {
        if (!TryParse(text, out var address))
        {
            throw new FormatException($"'{text}' is not a valid IPv6 address.");
        }

        return address;
    }

    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv6Address address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)
            || !text.Contains(':', StringComparison.Ordinal)
            || text.Contains('%', StringComparison.Ordinal)
            || !IPAddress.TryParse(text, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        address = new Ipv6Address(BinaryPrimitives.ReadUInt128BigEndian(ip.GetAddressBytes()));
        return true;
    }

    public int CompareTo(Ipv6Address other)
    {
        return Value.CompareTo(other.Value);
    }

    /// <summary>Canonical text form (RFC 5952), e.g. <c>2001:db8::1</c>.</summary>
    public override string ToString()
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, Value);
        return new IPAddress(bytes).ToString();
    }

    public static bool operator <(Ipv6Address left, Ipv6Address right)
    {
        return left.Value < right.Value;
    }

    public static bool operator >(Ipv6Address left, Ipv6Address right)
    {
        return left.Value > right.Value;
    }

    public static bool operator <=(Ipv6Address left, Ipv6Address right)
    {
        return left.Value <= right.Value;
    }

    public static bool operator >=(Ipv6Address left, Ipv6Address right)
    {
        return left.Value >= right.Value;
    }
}

/// <summary>
/// IPv6 CIDR. The host bits of the network address must be zero.
/// </summary>
public readonly record struct Ipv6Cidr(Ipv6Address Network, int PrefixLength)
{
    public Ipv6Address First => Network;

    public Ipv6Address Last => new(Network.Value | HostMask);

    /// <summary>Number of addresses. Saturates at <see cref="UInt128.MaxValue"/> for /0.</summary>
    public UInt128 Size => PrefixLength == 0 ? UInt128.MaxValue : UInt128.One << (128 - PrefixLength);

    private UInt128 HostMask => PrefixLength == 0 ? UInt128.MaxValue : (UInt128.One << (128 - PrefixLength)) - UInt128.One;

    public static Ipv6Cidr Parse(string text)
    {
        if (!TryParse(text, out var cidr, out var error))
        {
            throw new FormatException(error);
        }

        return cidr;
    }

    public static bool TryParse(string? text, out Ipv6Cidr cidr, out string error)
    {
        cidr = default;
        error = string.Empty;
        var parts = text?.Split('/');
        if (parts is not { Length: 2 }
            || !Ipv6Address.TryParse(parts[0], out var network)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix is < 0 or > 128)
        {
            error = $"'{text}' is not a valid IPv6 CIDR.";
            return false;
        }

        var candidate = new Ipv6Cidr(network, prefix);
        if ((network.Value & candidate.HostMask) != UInt128.Zero)
        {
            error = $"'{text}' has host bits set.";
            return false;
        }

        cidr = candidate;
        return true;
    }

    public bool Contains(Ipv6Address address)
    {
        return address >= First && address <= Last;
    }

    public override string ToString()
    {
        return string.Create(CultureInfo.InvariantCulture, $"{Network}/{PrefixLength}");
    }
}
