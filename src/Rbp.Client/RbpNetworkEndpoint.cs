using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rbp.Client;

/// <summary>Explicit mutual TLS configuration. Keep the caller-owned client certificate
/// alive for the lifetime of the connection or monitor, including reconnects.</summary>
public sealed class RbpNetworkEndpoint
{
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2", ServerAuth = "1.3.6.1.5.5.7.3.1";
    private readonly X509Certificate2 _client;
    private readonly byte[] _pin;
    private readonly SslProtocols _protocol;
    public string Host { get; }
    public int Port { get; }
    internal bool Engineering { get; }
    internal bool EngineeringTls12 => Engineering && _protocol == SslProtocols.Tls12;

    /// <summary>Engineering is a separate, explicit opt-in. Specifying a pinned
    /// certificate or selecting the ESP32 TLS 1.2 profile alone grants no controls.</summary>
    public RbpNetworkEndpoint(string host, int port, X509Certificate2 clientCertificate, string serverSha256,
        bool tls12Bench = false, bool engineering = false)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new ArgumentException("Specify an IP address or DNS name.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        ArgumentNullException.ThrowIfNull(clientCertificate);
        if (serverSha256 is not { Length: 64 } || !serverSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The server certificate SHA-256 must be 64 hexadecimal digits.", nameof(serverSha256));
        Host = host;
        Port = port;
        Engineering = engineering;
        _client = clientCertificate;
        _pin = Convert.FromHexString(serverSha256);
        _protocol = tls12Bench ? SslProtocols.Tls12 : SslProtocols.Tls13;
        CheckClient();
    }

    /// <summary>Load the local PEM certificate and matching unencrypted PEM private key.</summary>
    public static X509Certificate2 LoadClientCertificate(string certFile, string keyFile)
    {
        using var pem = X509Certificate2.CreateFromPemFile(certFile, keyFile);
        return ImportClientCertificate(pem);
    }

    /// <summary>Make a TLS-ready copy of an in-memory certificate/key pair. Dispose
    /// the returned certificate after the last connection or reconnect attempt.</summary>
    public static X509Certificate2 ImportClientCertificate(X509Certificate2 pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (!OperatingSystem.IsWindows()) return new X509Certificate2(pair);
        // Schannel needs a named key. A default import removes the temporary key on
        // disposal and does not install the certificate in a trust store.
        byte[] pfx = pair.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static bool ValidFor(X509Certificate2 certificate, string role)
    {
        var now = DateTime.UtcNow;
        return now >= certificate.NotBefore.ToUniversalTime() && now <= certificate.NotAfter.ToUniversalTime() &&
            certificate.Extensions["2.5.29.19"] is not X509BasicConstraintsExtension { CertificateAuthority: true } &&
            (certificate.Extensions["2.5.29.15"] is not X509KeyUsageExtension usage ||
                usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature)) &&
            certificate.Extensions["2.5.29.37"] is X509EnhancedKeyUsageExtension purposes &&
            purposes.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == role);
    }

    private void CheckClient()
    {
        if (!_client.HasPrivateKey || !ValidFor(_client, ClientAuth))
            throw new AuthenticationException("A currently valid TLS client certificate and matching private key are required.");
    }

    internal async Task AuthenticateAsync(SslStream stream, CancellationToken token)
    {
        CheckClient(); // It could have expired since the previous session.
        string? rejection = null;
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = Host,
            EnabledSslProtocols = _protocol,
            AllowRenegotiation = false,
            AllowTlsResume = false,
            ClientCertificates = [_client],
            LocalCertificateSelectionCallback = (_, _, _, _, _) => _client,
            CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            },
            // The paired leaf certificate identifies the controller across DHCP changes.
            // No public CA or host name can substitute for the configured pin.
            RemoteCertificateValidationCallback = (_, remote, _, _) =>
            {
                if (remote is not X509Certificate2 server ||
                    !CryptographicOperations.FixedTimeEquals(_pin, server.GetCertHash(HashAlgorithmName.SHA256)))
                    rejection = "The controller certificate does not match the paired SHA-256 fingerprint.";
                else if (!ValidFor(server, ServerAuth))
                    rejection = "The controller needs a currently valid TLS server certificate.";
                return rejection == null;
            }
        };
        try { await stream.AuthenticateAsClientAsync(options, token).ConfigureAwait(false); }
        catch (AuthenticationException ex) when (rejection != null) { throw new AuthenticationException(rejection, ex); }
        if (!stream.IsMutuallyAuthenticated || stream.SslProtocol != _protocol)
            throw new AuthenticationException("RBP requires mutual authentication using the selected TLS version.");
    }
}
