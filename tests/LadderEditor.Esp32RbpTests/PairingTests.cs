using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LadderEditor;

internal static class PairingTests
{
    internal static void Run()
    {
        CheckUsbIdentity();
        var project = Guid.NewGuid();
        var target = Guid.NewGuid();
        using var authority = RbpPairing.CreateAuthority(project);
        var credentials = RbpPairing.IssuePair(authority, target);
        try
        {
            using var pairing = RbpPairing.ImportPair(credentials, project, target);
            Check(pairing.Endpoint("127.0.0.1", 49444).Port == 49444, "Invalid TLS endpoint.");
            Reject(() => RbpPairing.ImportPair(credentials, project, Guid.NewGuid()));
            Reject(() => RbpPairing.ImportPair(credentials, Guid.NewGuid(), target));
            CheckPacket(pairing, authority, 0);
            CheckPacket(pairing, authority, 49443);
        }
        finally { CryptographicOperations.ZeroMemory(credentials); }

        var revoke = RbpPairing.Packet(null, 0);
        Check(revoke.Length == 33 && revoke[0] == 0 && revoke.AsSpan(1).SequenceEqual(SHA256.HashData([0])),
            "Invalid USB revoke packet.");
        var frame = NativeNetworkProvisioning.PairingFrame([1, 2, 3, 4], 0);
        Check(frame is [0x4c, 0x4e, 11, 2, 4, 0, 0, 0, 1, 2, 3, 4, 0x7b, 0xdc], "USB pairing CRC or byte order changed.");
        Console.WriteLine("PASS Secure TCP paired identities, certificate roles, USB setup and revocation frames");
        if (OperatingSystem.IsWindows()) CheckStorage(project, target);
    }

    private static void CheckUsbIdentity()
    {
        const ushort sequence = 0x1234;
        var id = new string('a', 64);
        Check(UsbSetupCodec.Identify(sequence) is
            [0x4c, 0x50, 5, 0x82, 0x19, 0x12, 0x34, 0], "USB IDENTIFY request changed.");

        // Independent LP fixture, including boot noise, malformed lengths, a
        // partial frame discarded at timeout and a repeated first sync byte.
        byte[] payload = [0x85, 0x19, 0x12, 0x34, 0, 1, 0x18, 42, 0x83, 7, 0x78, 64, .. Encoding.ASCII.GetBytes(id), 0];
        var frames = new UsbSetupCodec.FrameReader();
        foreach (byte octet in new byte[] { 0x4c, 0x50, 32, 0x85 })
            Check(frames.Push(octet) is null, "Partial LP frame accepted.");
        frames.Reset();
        byte[] stream = [0x52, 0x4c, 0x50, 0, 0x4c, 0x50, 129, 0x4c, 0x4c, 0x50, (byte)payload.Length, .. payload];
        foreach (var octet in stream.AsSpan(..^1))
            Check(frames.Push(octet) is null, "Malformed or partial LP frame accepted.");
        Check(frames.Push(stream[^1]) is { } received && received.Span.SequenceEqual(payload) &&
            NativeNetworkProvisioning.VerifyIdentity(received, sequence, id.ToUpperInvariant()),
            "The setup handshake lost the flashed program identity.");
        Check(!NativeNetworkProvisioning.VerifyIdentity(payload, sequence - 1, id) &&
            !NativeNetworkProvisioning.VerifyIdentity(payload[..^1], sequence, id) &&
            !NativeNetworkProvisioning.VerifyIdentity(payload.Append((byte)0).ToArray(), sequence, id),
            "A stale or malformed identity authorized USB setup.");
        RejectSetup(payload, new string('b', 64));
        payload[9] = 6;
        RejectSetup(payload, id);
        payload[9] = 7;
        payload[^1] = 21;
        Check(!NativeNetworkProvisioning.VerifyIdentity(payload, sequence, id), "Unexpected LP archive length accepted.");
        payload[^1] = 0;
        payload[4] = 5;
        Check(!NativeNetworkProvisioning.VerifyIdentity(payload, sequence, id), "Unexpected LP command accepted.");
        Console.WriteLine("PASS USB setup framing, build verification and stale or invalid identity rejection");

        static void RejectSetup(byte[] reply, string expected)
        {
            try { NativeNetworkProvisioning.VerifyIdentity(reply, sequence, expected); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Setup did not stop for an unsupported version or different build.");
        }
    }

    private static void CheckPacket(RbpPairing pairing, X509Certificate2 authority, int port)
    {
        byte[] packet = RbpPairing.Packet(pairing, port);
        try
        {
            int Read16(int i) => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(i));
            int ca = Read16(7), leaf = Read16(9), secret = Read16(11);
            Check(packet[0] == 1 && Read16(5) == port && ca <= 600 && leaf <= 600 && secret <= 256 &&
                  packet.Length == 13 + ca + leaf + secret + 64, "Invalid ESP32 pairing field lengths.");
            Check(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() -
                BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(1))) < 30, "Invalid USB pairing time.");
            Check(packet.AsSpan(13, ca).SequenceEqual(authority.RawData) &&
                packet.AsSpan(packet.Length - 32).SequenceEqual(SHA256.HashData(packet.AsSpan(0, packet.Length - 32))),
                "Wrong authority or integrity check.");
            using var server = X509CertificateLoader.LoadCertificate(packet.AsSpan(13 + ca, leaf));
            using var key = ECDsa.Create();
            key.ImportECPrivateKey(packet.AsSpan(13 + ca + leaf, secret), out int read);
            using var pair = server.CopyWithPrivateKey(key);
            Check(read == secret && pair.HasPrivateKey && server.GetCertHashString(HashAlgorithmName.SHA256) == pairing.ServerPin,
                "Controller key and pin do not match its certificate.");
            for (int offset = 0; offset < packet.Length;)
            {
                var frame = NativeNetworkProvisioning.PairingFrame(packet, offset);
                try
                {
                    int n = frame.Length - 10;
                    Check(frame[2] == n + 7 && frame[3] == 2 && frame[2] <= 118 &&
                        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == packet.Length &&
                        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(6)) == offset &&
                        frame.AsSpan(8, n).SequenceEqual(packet.AsSpan(offset, n)), "Broken USB pairing chunk.");
                    offset += n;
                }
                finally { CryptographicOperations.ZeroMemory(frame); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(packet); }
    }

    private static void CheckStorage(Guid project, Guid target)
    {
        var root = Directory.CreateTempSubdirectory("rbp-pairing-");
        try
        {
            RbpPairing Load(Guid id) => RbpPairing.Load(project, id, root.FullName);
            RbpPairing Prepare(Guid id) => RbpPairing.Prepare(project, id, root.FullName);
            Reject(() => Load(target));
            using var first = Prepare(target);
            Reject(() => Load(target));
            first.ConfirmTransfer();
            using (var abandoned = Prepare(target))
                Check(first.ServerPin != abandoned.ServerPin, "A second board could inherit an old server identity.");
            Check(!root.EnumerateFiles("*.pending", SearchOption.AllDirectories).Any(), "Cancelled transfer left a pending key.");
            using var again = Load(target);
            using var other = Prepare(Guid.NewGuid());
            Check(first.ServerPin == again.ServerPin && first.ServerPin != other.ServerPin,
                "Pairing changed on reload or was reused between targets.");
            var record = root.EnumerateFiles($"{target:N}.pair", SearchOption.AllDirectories).Single();
            var data = File.ReadAllBytes(record.FullName);
            var packet = RbpPairing.Packet(first, 0);
            try
            {
                var length = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(11));
                Check(data.AsSpan().IndexOf(packet.AsSpan(packet.Length - 64 - length, length)) < 0,
                    "Controller key appeared in local storage.");
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
            data[^1] ^= 1;
            File.WriteAllBytes(record.FullName, data);
            Reject(() => Load(target));
            Check(File.ReadAllBytes(record.FullName).SequenceEqual(data), "Damaged credentials were silently replaced.");
            RbpPairing.Forget(project, target, root.FullName);
            Reject(() => Load(target));
            using var replacement = Prepare(target);
            replacement.ConfirmTransfer();
            Check(replacement.ServerPin != first.ServerPin, "Revoked controller key was reused.");
            using var next = Prepare(target);
            next.ConfirmTransfer();
            using var saved = Load(target);
            Check(saved.ServerPin == next.ServerPin && saved.ServerPin != replacement.ServerPin,
                "Completed transfer did not rotate the paired controller.");
            Console.WriteLine("PASS Windows pairing storage, isolation, tamper detection and explicit replacement");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Reject(Func<RbpPairing> load)
    {
        try { using var unexpected = load(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted missing, damaged or mismatched pairing credentials.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
