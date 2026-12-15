using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rbp.Client;

namespace LadderEditor;

// One project authority in the local account. Only its public certificate is sent
// to a board. Each target has a separate server key and engineering client key.
internal sealed class RbpPairing : IDisposable
{
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2", ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const X509KeyStorageFlags ImportFlags = X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;
    private readonly X509Certificate2 _client, _server;
    private readonly byte[] _authority;
    private string? _pendingPath;
    private string? _destination;

    private RbpPairing(X509Certificate2 authority, X509Certificate2 server, X509Certificate2 client)
    {
        _authority = authority.RawData;
        ServerPin = server.GetCertHashString(HashAlgorithmName.SHA256);
        _client = RbpNetworkEndpoint.ImportClientCertificate(client);
        _server = server;
    }

    internal string ServerPin { get; }

    internal RbpNetworkEndpoint Endpoint(string host, int port) =>
        new(host, port, _client, ServerPin, tls12Bench: true, engineering: true);

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
        if (_pendingPath is { } path) File.Delete(path);
    }

    // Called after the controller acknowledges the complete USB transfer. A
    // cancelled download must leave the previous working credentials in place.
    internal void ConfirmTransfer()
    {
        if (_pendingPath is null || _destination is null)
            throw new InvalidOperationException("Prepare a fresh identity before USB pairing.");
        try { File.Move(_pendingPath, _destination, overwrite: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The controller paired, but this PC could not save the new identity. Pair again over USB.", error);
        }
        _pendingPath = null;
    }

    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolderOption.DoNotVerify), "LadderEditor", "RbpPairings");

    private static string FilePath(string root, Guid projectId, Guid targetId) =>
        Path.Combine(root, projectId.ToString("N"), targetId.ToString("N") + ".pair");

    internal static bool Exists(Guid projectId, Guid targetId) => File.Exists(FilePath(Root, projectId, targetId));

    // Called only after an explicit revoke. Never remove another board's credentials.
    internal static void Forget(Guid projectId, Guid targetId, string? root = null)
    {
        var file = FilePath(root ?? Root, projectId, targetId);
        try { File.Delete(file); }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException("Could not remove this PC's local pairing.", ex);
        }
    }

    internal static RbpPairing Load(Guid projectId, Guid targetId, string? root = null) =>
        Open(projectId, targetId, false, root);

    internal static RbpPairing Prepare(Guid projectId, Guid targetId, string? root = null) =>
        Open(projectId, targetId, true, root);

    private static RbpPairing Open(Guid projectId, Guid targetId, bool prepare, string? root)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidDataException("Secure controller pairing requires Windows account protection.");
        if (projectId == Guid.Empty || targetId == Guid.Empty)
            throw new InvalidDataException("Select a project and target before pairing.");

        var file = FilePath(root ?? Root, projectId, targetId);
        try
        {
            if (!prepare)
            {
                if (!File.Exists(file))
                    throw new InvalidDataException("This PC is not paired. Pair over USB or choose Build & Download.");
                return ReadProtected(file, bytes => ImportPair(bytes, projectId, targetId));
            }

            // The project authority stays local. Always issue fresh leaves, even
            // for a repeated download, so two boards never inherit the same pin.
            var pending = file + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                var projectDirectory = Path.GetDirectoryName(file)!;
                Directory.CreateDirectory(projectDirectory);
                var caPath = Path.Combine(projectDirectory, "authority.key");
                if (!File.Exists(caPath))
                {
                    if (Directory.EnumerateFiles(projectDirectory, "*.pair").Any())
                        throw new InvalidDataException("The local project authority is missing. Existing pairings were left intact.");
                    using var created = CreateAuthority(projectId);
                    SaveNew(caPath, created.Export(X509ContentType.Pkcs12));
                }
                using var authority = ReadProtected(caPath, bytes => X509CertificateLoader.LoadPkcs12(bytes, null, ImportFlags));
                if (authority.Subject != AuthorityName(projectId) || !authority.HasPrivateKey)
                    throw new InvalidDataException("The local pairing authority does not match this project.");
                SaveNew(pending, IssuePair(authority, targetId));
                var result = ReadProtected(pending, bytes => ImportPair(bytes, projectId, targetId));
                result._pendingPath = pending;
                result._destination = file;
                return result;
            }
            catch
            {
                File.Delete(pending);
                throw;
            }
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("The local pairing is damaged or unavailable to this Windows account. Revoke and pair again over USB.", error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new IOException("Cannot access this PC's protected pairing storage.", error);
        }
    }

    private static T ReadProtected<T>(string path, Func<byte[], T> read)
    {
        if (new FileInfo(path).Length is < 1 or > 64 * 1024)
            throw new InvalidDataException("The local pairing file is damaged. Revoke and pair again over USB.");
        var data = LocalSecretProtection.UnprotectBytes(File.ReadAllBytes(path));
        try { return read(data); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static void SaveNew(string path, byte[] secret)
    {
        byte[] encrypted;
        try { encrypted = LocalSecretProtection.ProtectBytes(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }

        // A second editor can win creation. Always reload the winning identity.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temp, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temp); }
    }

    private static string AuthorityName(Guid projectId) => $"CN=RBP Project {projectId:N}";
    private static string LeafName(Guid targetId, bool server) => $"CN=RBP {(server ? "Controller" : "Editor")} {targetId:N}";

    internal static X509Certificate2 CreateAuthority(Guid projectId)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(AuthorityName(projectId), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-10), now.AddYears(10));
    }

    internal static byte[] IssuePair(X509Certificate2 authority, Guid targetId)
    {
        using var caPublic = X509CertificateLoader.LoadCertificate(authority.RawData);
        using var controller = Issue(true);
        using var editor = Issue(false);
        X509Certificate2Collection bundle = [caPublic, controller, editor];
        return bundle.Export(X509ContentType.Pkcs12) ?? throw new CryptographicException();

        X509Certificate2 Issue(bool server)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest(LeafName(targetId, server), key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid(server ? ServerAuth : ClientAuth) }, false));
            var now = DateTime.UtcNow;
            using var leaf = request.Create(authority,
                new[] { now.AddMinutes(-10), authority.NotBefore.ToUniversalTime() }.Max(),
                new[] { now.AddYears(5), authority.NotAfter.ToUniversalTime() }.Min(),
                RandomNumberGenerator.GetBytes(16));
            return leaf.CopyWithPrivateKey(key);
        }
    }

    internal static RbpPairing ImportPair(byte[] bytes, Guid projectId, Guid targetId)
    {
        var bundle = X509CertificateLoader.LoadPkcs12Collection(bytes, null, ImportFlags);
        RbpPairing? result = null;
        try
        {
            var certs = bundle.Cast<X509Certificate2>().ToDictionary(c => c.Subject);
            if (certs.Count != 3 || !certs.TryGetValue(AuthorityName(projectId), out var ca) || ca.HasPrivateKey ||
                !certs.TryGetValue(LeafName(targetId, true), out var server) ||
                !certs.TryGetValue(LeafName(targetId, false), out var client))
                throw new InvalidDataException("The protected pairing does not match this project and target.");
            Verify(server, ServerAuth);
            Verify(client, ClientAuth);
            return result = new RbpPairing(ca, server, client);

            void Verify(X509Certificate2 cert, string role)
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(role));
                if (!cert.HasPrivateKey || !chain.Build(cert))
                    throw new InvalidDataException("The local pairing is invalid or expired. Revoke and pair again over USB.");
            }
        }
        finally
        {
            foreach (var cert in bundle)
                if (!ReferenceEquals(cert, result?._server)) cert.Dispose();
        }
    }

    // USB-only. The caller must wipe the packet as soon as the transfer ends.
    internal static byte[] Packet(RbpPairing? pairing, int plainPort)
    {
        if (pairing is null)
        {
            var revoke = new byte[33];
            SHA256.HashData(revoke.AsSpan(0, 1), revoke.AsSpan(1));
            return revoke;
        }
        if (plainPort is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(plainPort));
        var ca = pairing._authority;
        var server = pairing._server.RawDataMemory.Span;
        using var key = pairing._server.GetECDsaPrivateKey() ?? throw new InvalidDataException("Missing controller key.");
        var secret = key.ExportECPrivateKey(); // SEC 1 for the Arduino ESP32 mbedTLS build.
        try
        {
            if (ca.Length > 600 || server.Length > 600 || secret.Length > 256)
                throw new InvalidDataException("The pairing credentials exceed the controller's size limit.");
            var packet = new byte[13 + ca.Length + server.Length + secret.Length + 32 + 32];
            packet[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1), checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(5), (ushort)plainPort);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7), (ushort)ca.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9), (ushort)server.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(11), (ushort)secret.Length);
            ca.CopyTo(packet, 13);
            server.CopyTo(packet.AsSpan(13 + ca.Length));
            secret.CopyTo(packet.AsSpan(13 + ca.Length + server.Length));
            pairing._client.GetCertHash(HashAlgorithmName.SHA256).CopyTo(packet, packet.Length - 64);
            SHA256.HashData(packet.AsSpan(0, packet.Length - 32), packet.AsSpan(packet.Length - 32));
            return packet;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
