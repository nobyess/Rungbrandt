namespace Rbp.Client;

/// <summary>Explicit Standard TCP for read-only access on a trusted network.
/// This transport provides neither encryption nor authentication.</summary>
public sealed class RbpTcpEndpoint
{
    public const int DefaultPort = 49443;
    public string Host { get; }
    public int Port { get; }

    public RbpTcpEndpoint(string host, int port = DefaultPort)
    {
        var kind = Uri.CheckHostName(host);
        if (kind == UriHostNameType.Unknown ||
            (kind == UriHostNameType.Dns && host.All(c => c == '.' || char.IsAsciiDigit(c))))
            throw new ArgumentException("Specify an IP address or DNS name.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Host = host;
        Port = port;
    }
}
