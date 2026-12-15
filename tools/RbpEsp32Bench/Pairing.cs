using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rbp.Client;

namespace RbpEsp32Bench;

internal static class Pairing
{
    public const ushort Port = 49443;
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2";

    public static X509Certificate2 Authority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RBP Bench CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-10), now.AddHours(1));
    }

    public static X509Certificate2 Issue(X509Certificate2 authority, string name, bool server = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(server ? ServerAuth : ClientAuth) }, false));
        using var leaf = request.Create(authority, authority.NotBefore.ToUniversalTime(),
            authority.NotAfter.ToUniversalTime(), RandomNumberGenerator.GetBytes(16));
        var pair = leaf.CopyWithPrivateKey(key);
        if (server) return pair;
        using (pair) return RbpNetworkEndpoint.ImportClientCertificate(pair);
    }

    // This is the only copy sent over USB. The caller wipes it immediately after Write.
    public static byte[] Packet(ReadOnlySpan<byte> ssid, ReadOnlySpan<byte> password, X509Certificate2 authority,
        X509Certificate2 server, X509Certificate2 first, X509Certificate2 second, bool preflight = false)
    {
        if (ssid.Length is < 1 or > 32 || password.Length is < 8 or > 63)
            throw new ArgumentException("Check Wi-Fi credential byte lengths.");
        if (authority.RawDataMemory.Length > 600 || server.RawDataMemory.Length > 600)
            throw new CryptographicException("Certificate exceeds the board limit.");
        using var key = server.GetECDsaPrivateKey()!;
        // The ESP32 Arduino 3.3.12 bench accepted SEC 1 and rejected the
        // Windows PKCS#8 export with MBEDTLS_ERR_PK_KEY_INVALID_FORMAT.
        var secret = key.ExportECPrivateKey();
        try
        {
            if (secret.Length > 256) throw new CryptographicException("Private key exceeds the board limit.");
            int length = 6 + 5 * 2 + ssid.Length + password.Length + authority.RawDataMemory.Length +
                server.RawDataMemory.Length + secret.Length + 2 * 32;
            byte[] packet = new byte[6 + length];
            "RBN1"u8.CopyTo(packet);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)length);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(6), (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), preflight ? (ushort)0 : Port);
            int offset = 12;
            Field(ssid);
            Field(password);
            Field(authority.RawDataMemory.Span);
            Field(server.RawDataMemory.Span);
            Field(secret);
            SHA256.HashData(first.RawDataMemory.Span, packet.AsSpan(offset, 32));
            SHA256.HashData(second.RawDataMemory.Span, packet.AsSpan(offset + 32, 32));
            return packet;

            void Field(ReadOnlySpan<byte> value)
            {
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset), (ushort)value.Length);
                value.CopyTo(packet.AsSpan(offset + 2));
                offset += 2 + value.Length;
            }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public static void SelfTest(X509Certificate2 authority, X509Certificate2 server,
        X509Certificate2 first, X509Certificate2 second, X509Certificate2 unpaired)
    {
        foreach (var leaf in new[] { server, first, second, unpaired })
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(authority);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(leaf == server ? ServerAuth : ClientAuth));
            Check(leaf.HasPrivateKey && chain.Build(leaf));
        }

        byte[] preflight = Packet("example"u8, "test-only"u8, authority, server, first, second, preflight: true);
        try { Check(BinaryPrimitives.ReadUInt16BigEndian(preflight.AsSpan(10)) == 0); }
        finally { CryptographicOperations.ZeroMemory(preflight); }
        byte[] packet = Packet("example"u8, "test-only"u8, authority, server, first, second);
        try
        {
            Check(packet.AsSpan(0, 4).SequenceEqual("RBN1"u8));
            Check(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)) == packet.Length - 6);
            Check(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() -
                BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(6))) < 10);
            Check(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10)) == Port);
            int offset = 12;
            Check(Next().SequenceEqual("example"u8));
            Check(Next().SequenceEqual("test-only"u8));
            Check(Next().SequenceEqual(authority.RawDataMemory.Span));
            Check(Next().SequenceEqual(server.RawDataMemory.Span));
            using var key = ECDsa.Create();
            var secret = Next();
            key.ImportECPrivateKey(secret, out int read);
            Check(read == secret.Length && key.ExportSubjectPublicKeyInfo().AsSpan()
                .SequenceEqual(server.PublicKey.ExportSubjectPublicKeyInfo()));
            Check(offset + 64 == packet.Length);
            Check(packet.AsSpan(offset, 32).SequenceEqual(first.GetCertHash(HashAlgorithmName.SHA256)));
            Check(packet.AsSpan(offset + 32).SequenceEqual(second.GetCertHash(HashAlgorithmName.SHA256)));
            Check(new[] { first, second, unpaired }.Select(c => c.GetCertHashString(HashAlgorithmName.SHA256))
                .Distinct().Count() == 3);

            ReadOnlySpan<byte> Next()
            {
                int count = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
                offset += 2 + count;
                return packet.AsSpan(offset - count, count);
            }
        }
        finally { CryptographicOperations.ZeroMemory(packet); }

        static void Check(bool ok)
        {
            if (!ok) throw new InvalidDataException("Certificate or provisioning packet self-test failed.");
        }
    }
}
