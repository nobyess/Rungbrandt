using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LadderEditor.Core;

public enum ControllerAddressMode { Dhcp, Manual }

public sealed record ControllerNetworkSettings
{
    public const int DefaultTcpPort = 47632;

    public string WifiSsid { get; init; } = "";
    public string? ProtectedWifiPassword { get; init; }
    public int TcpPort { get; init; } = DefaultTcpPort;
    public ControllerAddressMode AddressMode { get; init; }
    public string? IpAddress { get; init; }
    public string? SubnetMask { get; init; }
    public string? Gateway { get; init; }
    public string? Dns { get; init; }

    public string? ValidationError(string? wifiPassword)
    {
        if (TcpPort is <= 0 or > ushort.MaxValue)
            return "Enter a TCP port from 1 to 65535.";
        if (Encoding.UTF8.GetByteCount(WifiSsid) is < 1 or > 32 || WifiSsid.Contains('\0'))
            return "Enter a Wi-Fi network name of 1 to 32 UTF-8 bytes.";
        if (wifiPassword is null || !IsWpaPassword(wifiPassword))
            return "Enter a WPA2 passphrase of 8 to 63 printable ASCII characters or a 64-digit hexadecimal key.";
        if (AddressMode == ControllerAddressMode.Dhcp) return null;

        if (!TryReadHostAddress(IpAddress, out var ip)) return "Enter a valid controller IPv4 address.";
        if (!TryReadIpv4(SubnetMask, out var mask) || mask == 0 || !IsSubnetMask(mask))
            return "Enter a valid dotted-decimal subnet mask, such as 255.255.255.0.";
        var hostBits = ~mask;
        if (!IsSubnetHost(ip, hostBits)) return "Choose a host address for the controller within the subnet.";
        if (!string.IsNullOrWhiteSpace(Gateway))
        {
            if (!TryReadHostAddress(Gateway, out var gateway)) return "Enter a valid gateway IPv4 address.";
            if ((ip & mask) != (gateway & mask) || ip == gateway)
                return "Choose a gateway on the same subnet with an address different from the controller.";
            if (!IsSubnetHost(gateway, hostBits)) return "Choose a host address for the gateway within the subnet.";
        }
        if (!string.IsNullOrWhiteSpace(Dns) && !TryReadHostAddress(Dns, out _))
            return "Enter a valid DNS server IPv4 address.";

        return null;
    }

    private static bool IsWpaPassword(string password) =>
        password.Length == 64 ? password.All(char.IsAsciiHexDigit) :
        password.Length is >= 8 and <= 63 && password.All(character => character is >= ' ' and <= '~');

    private static bool IsSubnetMask(uint mask)
    {
        var hostBits = ~mask;
        return (hostBits & (hostBits + 1)) == 0;
    }

    private static bool IsSubnetHost(uint address, uint hostBits)
    {
        var host = address & hostBits;
        return hostBits <= 1 || (host != 0 && host != hostBits);
    }

    private static bool TryReadHostAddress(string? text, out uint address) =>
        TryReadIpv4(text, out address) && (address >> 24) is > 0 and < 224 and not 127;

    private static bool TryReadIpv4(string? text, out uint address)
    {
        address = 0;
        if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != text)
            return false;
        address = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        return true;
    }
}
