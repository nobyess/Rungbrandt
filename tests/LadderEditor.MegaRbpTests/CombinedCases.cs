using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LadderEditor.Core;
using Rbp.Client;
using static LadderEditor.MegaRbpTests.Program;
using static LadderEditor.MegaRbpTests.SerialCases;

namespace LadderEditor.MegaRbpTests;

internal static class CombinedCases
{
    internal static void CheckWire(string firmware, LadderProject project, NativeLadderBuild build)
    {
        using var board = new SerialHarness(firmware);
        var usb = new Link(data => board.Exchange(data));
        var a = new Link(data => board.Command("0:" + Convert.ToHexString(data)));
        var b = new Link(data => board.Command("1:" + Convert.ToHexString(data)));
        byte[] hash = [0x58, 32, .. Convert.FromHexString(build.BuildId)];
        byte[] Slot(string path)
        {
            var writer = new CborWriter();
            writer.WriteUInt32(build.Watches.Concat(build.RbpEngineeringWatches).Single(w => w.Name == path).Id);
            return writer.Encode();
        }
        var manual = Slot("Global.Manual");
        var button = Slot("Global.Trigger");
        var seen = Slot("Main.Seen");
        byte[] toggle = [0x86, .. hash, .. manual, 0, 1, 0, 0];
        byte[] press = [0x84, .. hash, .. button, 0xf5, 7];
        byte[] stop = [0x82, .. hash, 0];
        byte[] local = [0x82, .. hash, 0x81, .. seen];
        byte[] watch = [0x82, 0, 0x81, 0x82, .. manual, 0xf6];
        byte[] poll = [0x81, 0];
        byte[] off = [0x81, 0x82, 0, 0xf4], on = [0x81, 0x82, 0, 0xf5];
        byte[] rising = [0x81, 0x83, 0, 0, 0xf5], falling = [0x81, 0x83, 0, 0, 0xf4];

        // Same nonce, slot IDs, group numbers and transactions across all three sessions.
        Open(usb);
        Open(a);
        Open(b);
        Check(!a.Id.SequenceEqual(b.Id) && !a.Id.SequenceEqual(usb.Id) && !b.Id.SequenceEqual(usb.Id),
            "The three sessions collided.");
        foreach (var reader in new[] { a, b })
        {
            reader.Call(5, [0x81, .. seen], error: 6, detail: 0);
            reader.Call(7, [0x82, 0, 0x81, 0x82, .. seen, 0xf6], error: 6, detail: 0);
            reader.Call(6, [0x81, 0x83, .. manual, 0, 0xf5], error: 1);
            foreach (var (service, args) in new[] { (11, local), (12, toggle), (13, stop), (14, press) })
            {
                reader.Call(service, args, error: 1);
                // Even a valid build hash and USB session ID cannot turn TCP into an editor link.
                reader.Reply(usb.Next(service, args, advance: false), error: 3);
                usb.Reply(reader.Next(service, args, advance: false), error: 3);
            }
        }
        usb.Call(6, [0x81, 0x83, .. manual, 0, 0xf5], error: 1);
        usb.Sample(11, local, off);
        usb.Sample(7, watch, off);
        a.Sample(7, watch, off);

        // Leave a USB request half received, then its confirmation half transmitted.
        // Neither a LAN reply nor a session error may overwrite the pending USB bytes.
        var write = usb.Next(12, toggle);
        Check(board.Exchange(write[..22]).Length == 0, "Applied incomplete USB frame.");
        a.Sample(8, poll, [0x80]);
        b.Sample(5, [0x81, .. manual], off);
        var prefix = board.Command("+" + Convert.ToHexString(write[22..]));
        Check(prefix is [0x52], "Expected the first byte of the USB confirmation.");
        var delta = a.Next(8, poll);
        var changed = a.Reply(delta);
        Check(changed is [0x83, 1, _, ..] && changed[3..].SequenceEqual(rising), "Missing TCP write delta.");
        b.Sample(7, watch, on);
        b.Reply(delta, error: 3);
        b.Sample(8, poll, [0x80]);
        Check(a.Reply(delta).SequenceEqual(changed), "Peer activity replaced a watch replay.");
        byte[] ack = [.. prefix, .. board.Exchange([])];
        Check(ack.SequenceEqual(board.Exchange(write)) && Payload(ack)[12..] is [0x82, 1, _],
            "USB reply was corrupted or its replay cache changed.");
        usb.Sample(8, poll, rising);

        // The small rejection buffer is separate from the successful reply
        // cache. A TCP session error must not replace a partially sent USB error.
        var foreign = a.Next(2, [0x80], advance: false);
        var first = board.Command("+" + Convert.ToHexString(foreign));
        b.Reply(usb.Next(2, [0x80], advance: false), error: 3);
        byte[] rejected = [.. first, .. board.Exchange([])];
        Check(first is [0x52] && Payload(rejected)[2..10].SequenceEqual(a.Id) &&
            Payload(rejected)[10..] is [_, 3, 0xf6], "A peer corrupted a partial USB rejection.");

        // Both clients see the same state while the USB editor stops, writes and restarts.
        Check(usb.Call(13, stop) is [0x82, 0, _], "Stop not acknowledged.");
        Check(usb.Call(12, toggle) is [0x82, 0, _], "Write while stopped failed.");
        foreach (var reader in new[] { a, b }) reader.Sample(8, poll, falling, mode: 0);
        Check(usb.Call(13, [0x82, .. hash, 1]) is [0x82, 1, _], "Run not acknowledged.");
        foreach (var reader in new[] { a, b }) reader.Sample(5, [0x81, .. manual], off);

        // Network resets, new handshakes, corrupt frames and transaction conflicts
        // must not release an editor's BTN. The private rung confirms a real scan.
        usb.Call(14, press);
        board.Exchange([], elapsed: 20);
        usb.Sample(11, local, on);
        a.Sample(5, [0x81, .. button], on);
        board.Simulate("reset0");
        b.Sample(5, [0x81, .. button], on);
        Open(a, 9);
        Open(b, 9);
        a.Call(8, poll, error: 12);
        b.Call(8, poll, error: 12);
        var bad = a.Next(2, [0x80]);
        bad[^1] ^= 1;
        board.Simulate("0!" + Convert.ToHexString(bad));
        b.Sample(5, [0x81, .. button], on);
        b.Reply(Frame(b.Id, b.Tx, 2, [0x80]), error: 5);
        usb.Sample(5, [0x81, .. button], on);
        Open(a, 10);
        Open(b, 10);
        a.Sample(7, watch, off);
        b.Sample(7, watch, off);
        Open(usb, 10);
        b.Sample(5, [0x81, .. button], off);
        usb.Call(12, toggle);
        a.Sample(8, poll, rising);
        b.Sample(8, poll, rising);

        // LP, LN and the text query are separate USB services. Byte sequences
        // inside an RBP frame must never reach the provisioning parser.
        byte[] lp = [.. "LP"u8, 3, 0x82, 1, 0];
        byte[] ln = [.. "LN"u8, 8, 1, 0x23, 0xc1, 0, 2, 0, .. "AB"u8];
        byte[] query = "\nnetwork\n"u8.ToArray();
        byte[] embedded = [.. lp, .. ln, .. query];
        usb.Call(6, [0x81, 0x58, (byte)embedded.Length, .. embedded], error: 1);
        Check(board.Command("setupState") is [0, 0], "RBP payload escaped into the setup parser.");
        Check(board.Exchange(lp) is [0x4c, 0x50, _, 0x85, 1, 0, ..], "USB setup identity unavailable.");
        Check(board.Exchange(ln[..5]).Length == 0, "Premature provisioning reply.");
        a.Sample(8, poll, [0x80]);
        Check(board.Exchange(ln[5..]).Length == 0 && board.Exchange(query).Length == 0 &&
            board.Command("setupState") is [1, 8], "Missing USB setup request.");
        usb.Sample(5, [0x81, .. manual], on);
        b.Sample(8, poll, [0x80]);
        Check(board.Command("setupState") is [0, 8], "A stale network query outlived a binary USB frame.");

        // Let both network sessions idle out during a fresh USB lease.
        board.Exchange([], elapsed: 29990);
        usb.Call(14, [0x84, .. hash, .. button, 0xf5, 8]);
        board.Exchange([], elapsed: 20);
        a.Call(8, poll, error: 3);
        b.Call(8, poll, error: 3);
        usb.Sample(5, [0x81, .. button], on);
        board.Exchange([], elapsed: 730);
        usb.Sample(5, [0x81, .. button], off);
        Console.WriteLine("PASS combined ESP32 USB controls, two TCP readers, transport isolation, leases and interleaved frames");

        void Open(Link link, byte nonce = 8)
        {
            bool serial = link == usb;
            byte[] hello = [0x81, 0x48, 1, 2, 3, 4, 5, 6, 7, nonce];
            var response = link.Identify(hello);
            var reader = new CborReader(response);
            Check(reader.ReadStartArray() == 6 && reader.ReadByteString().SequenceEqual(hello[2..]) &&
                reader.ReadByteString().SequenceEqual(Enumerable.Range(1, 16).Select(i => (byte)i)) &&
                Convert.ToHexStringLower(reader.ReadByteString()) == project.Id.ToString("N") &&
                Convert.ToHexStringLower(reader.ReadByteString()) == build.RbpCatalogId!.Value.ToString("N") &&
                reader.ReadInt32() == (serial ? 0x3fdf : 0x3df) && reader.ReadStartArray() == 9,
                "Incorrect controller identity or service mask.");
            foreach (int limit in new[] { 128, 256, 16, 0, 4, 16, serial ? 200 : 125, 30000, serial ? 1 : 2 })
                Check(reader.ReadInt32() == limit, "Wrong link limits.");
            Check(link.Call(10, [0x80]).AsSpan(1).SequenceEqual(hash), "Mixed build identity.");
        }
    }

    internal static void CheckSecureWire(string firmware, NativeLadderBuild build)
    {
        using var board = new SerialHarness(firmware);
        var usb = new Link(data => board.Exchange(data));
        var tls = new Link(data => board.Command("0:" + Convert.ToHexString(data)));
        var reader = new Link(data => board.Command("1:" + Convert.ToHexString(data)));
        byte[] hash = [0x58, 32, .. Convert.FromHexString(build.BuildId)];
        byte[] Slot(string path)
        {
            var writer = new CborWriter();
            writer.WriteUInt32(build.Watches.Concat(build.RbpEngineeringWatches).Single(w => w.Name == path).Id);
            return writer.Encode();
        }
        var manual = Slot("Global.Manual");
        var button = Slot("Global.Trigger");
        byte[] toggle = [0x86, .. hash, .. manual, 0, 1, 0, 0];
        byte[] press = [0x84, .. hash, .. button, 0xf5, 7];
        byte[] release = [0x84, .. hash, .. button, 0xf4, 7];
        byte[] local = [0x82, .. hash, 0x81, .. Slot("Main.Seen")];
        byte[] read = [0x81, .. button];
        byte[] off = [0x81, 0x82, 0, 0xf4], on = [0x81, 0x82, 0, 0xf5];
        void Open(Link link, byte nonce = 8)
        {
            var r = new CborReader(link.Identify([0x81, 0x48, 1, 2, 3, 4, 5, 6, 7, nonce]));
            Check(r.ReadStartArray() == 6, "Invalid secure identity.");
            for (int i = 0; i < 4; ++i) r.ReadByteString();
            int services = link == reader ? 0x3df : build.ProjectArchiveBytes > 0 ? 0x7fdf : 0x3fdf;
            Check(r.ReadInt32() == services && r.ReadStartArray() == 9,
                "Incorrect paired link permissions.");
            for (int i = 0; i < 8; ++i) r.ReadInt32();
            Check(r.ReadInt32() == 1, "Each service must have its own connection slot.");
        }
        Open(usb);
        Open(tls);
        Check(!usb.Id.SequenceEqual(tls.Id), "USB and TLS shared a session.");
        if (build.RbpStandardTcp)
        {
            Open(reader);
            reader.Call(11, local, error: 1);
            reader.Call(12, toggle, error: 1);
            reader.Call(13, [0x82, .. hash, 0], error: 1);
            reader.Call(14, press, error: 1);
            reader.Call(15, [0x81, 0], error: 1);
            reader.Reply(tls.Next(12, toggle, advance: false), error: 3);
        }
        foreach (var link in new[] { usb, tls })
        {
            if (build.ProjectArchiveBytes == 0)
            {
                link.Call(15, [0x81, 0], error: 1);
                continue;
            }
            byte[] Offset(int value)
            {
                var writer = new CborWriter();
                writer.WriteStartArray(1);
                writer.WriteInt32(value);
                writer.WriteEndArray();
                return writer.Encode();
            }
            link.Call(15, [0x80], error: 2);
            link.Call(15, Offset(-1), error: 2);
            link.Call(15, Offset(build.ProjectArchiveBytes), error: 9);
            link.Call(15, [0x81, 0x1a, 255, 255, 255, 255], error: 9);
            var last = link.Next(15, Offset(build.ProjectArchiveBytes - 1));
            var bytes = link.Reply(last);
            Check(bytes.SequenceEqual(link.Reply(last)), "An archive retry changed its reply.");
            var data = new CborReader(bytes, CborConformanceMode.Canonical);
            Check(data.ReadStartArray() == 3 && data.ReadInt32() == build.ProjectArchiveBytes &&
                data.ReadInt32() == build.ProjectArchiveBytes - 1 && data.ReadByteString().Length == 1,
                "READ_PROJECT did not return the last byte canonically.");
            data.ReadEndArray();
            Check(data.BytesRemaining == 0, "Trailing archive data.");
        }
        tls.Call(6, [0x81, 0x83, .. manual, 0, 0xf5], error: 1);
        var request = tls.Next(12, toggle);
        var ack = tls.Reply(request);
        usb.Reply(request, error: 3);
        usb.Sample(5, [0x81, .. manual], on);
        Check(tls.Reply(request).SequenceEqual(ack), "Missing TLS replay.");
        usb.Sample(5, [0x81, .. manual], on);

        // Reuse identical lease IDs, including a competing press and release.
        tls.Call(14, press);
        board.Exchange([], elapsed: 20);
        tls.Sample(11, local, on);
        usb.Call(14, press, error: 7);
        usb.Call(14, release);
        Open(usb, 9);
        if (build.RbpStandardTcp)
        {
            reader.Sample(5, read, on);
            board.Simulate("reset1");
        }
        usb.Sample(5, read, on);
        board.Simulate("reset0");
        usb.Sample(5, read, off);
        Open(tls, 9);
        tls.Reply(request, error: 3);
        usb.Call(14, press);
        tls.Call(14, release);
        board.Simulate("reset0");
        usb.Sample(5, read, on);
        Open(tls, 10);
        tls.Call(13, [0x82, .. hash, 0]);
        usb.Sample(5, read, off, mode: 0);
        tls.Call(13, [0x82, .. hash, 1]);

        // A stalled renewal must not re-press a button after timeout, even
        // if the other operator tapped that button while the link was slow.
        foreach (var (first, other, lease) in new[] { (tls, usb, (byte)8), (usb, tls, (byte)9) })
        {
            byte[] hold = [0x84, .. hash, .. button, 0xf5, lease];
            first.Call(14, hold);
            board.Exchange([], elapsed: MomentaryButton.LeaseMilliseconds);
            first.Sample(5, read, off);
            other.Call(14, hold);
            board.Exchange([], elapsed: 20);
            first.Sample(5, read, on);
            other.Call(14, [0x84, .. hash, .. button, 0xf4, lease]);
            first.Call(14, hold, error: 7);
            other.Sample(5, read, off);
        }
        Console.WriteLine($"PASS paired slot, replay, USB and TLS button ownership, public reader {(build.RbpStandardTcp ? "on" : "off")}");
    }

    internal static async Task CheckUsbArchiveAsync(string firmware, LadderProject project, NativeLadderBuild build)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (bool fallback in build.RbpSecureTcp ? new[] { false } : new[] { false, true })
        {
            using var client = new Connection();
            var board = new SerialHarness(firmware);
            if (fallback) board.Simulate("storageFailure");
            var peer = await client.OpenAsync(board, timeout.Token);
            var services = fallback ? 0x47df : build.ButtonSlots.Count == 0 ? 0x5fdf : 0x7fdf;
            if (IsLite(project.Target)) services &= ~0xc0; // No WATCH or CHANGES.
            Check(peer.Services == services && client.SupportsEngineeringWrites != fallback,
                "Wrong USB permissions while serving the archived project.");
            var (rebuilt, archive) = await RecoverAsync(client, project, build, timeout.Token);
            if (!IsLite(project.Target)) continue;
            // Continue online with the original USB handle after a blank-project upload.
            // A second upload must preserve Stop, and still work when controls are unavailable.
            using var monitor = await RbpEditorMonitor.AttachAsync(client, peer, rebuilt, project.Id,
                usb: true, expectedDevice: peer.Device, token: timeout.Token, secure: false);
            Check(monitor.CanUpload && monitor.CanSetMode != fallback, "Wrong editor permissions after Lite recovery.");
            if (!fallback)
                Check(await monitor.SetModeAsync(SimulatorMode.Stop, timeout.Token) == null, "Could not stop the Lite fixture.");
            var online = await monitor.ReadArchiveAsync(rebuilt.BuildId, timeout.Token);
            Check(online.SequenceEqual(archive) && (fallback || (await client.StatusAsync(timeout.Token)).Mode == "Stop"),
                "The online upload changed the Lite archive or restarted a stopped program.");
        }
        Console.WriteLine($"PASS {project.Target?.ProfileId} archived project upload over USB");
    }

    private static async Task<(NativeLadderBuild, byte[])> RecoverAsync(Connection client, LadderProject expected, NativeLadderBuild build,
        CancellationToken token)
    {
        // A blank editor knows neither the local build ID nor the compiled slot map.
        var identity = await client.ReadBuildIdAsync(token);
        Check(client.SupportsProjectUpload && identity == build.BuildId, "Archive recovery was not advertised.");
        var bytes = await client.ReadProjectArchiveAsync(RbpProjectArchive.MaximumCompressedBytes, token);
        Check(bytes.Length == build.ProjectArchiveBytes && await client.ReadBuildIdAsync(token) == identity,
            "Archive size or build changed.");
        var (project, rebuilt) = RbpProjectArchive.UnpackAndVerify(bytes, identity);
        Check(project.Id == expected.Id && ProjectFile.ProgramSignature(project) == build.ProgramSignature &&
            BuildCenter.ActiveTarget(project) is { StoreRbpProject: true } restored &&
            restored.ArduinoOldBootloader == BuildCenter.ActiveTarget(expected)!.ArduinoOldBootloader &&
            rebuilt.BuildId == build.BuildId, "Recovered the wrong project or bootloader.");
        return (rebuilt, bytes);
    }

    // Drive the same firmware through both editor connection paths. Relay only
    // complete frames, exactly as the ESP32 socket task hands them to the scan task.
    internal static async Task CheckEditorsAsync(string firmware, LadderProject project, NativeLadderBuild build)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            using var missing = await RbpEditorMonitor.OpenAsync(build, project.Id,
                (_, _) => throw new InvalidOperationException("Picked a default transport."), token);
            throw new InvalidOperationException("Combined firmware requires an explicit editor transport.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("USB") && ex.Message.Contains("TCP")) { }

        var board = new SerialHarness(firmware);
        using var usb = await RbpEditorMonitor.OpenAsync(build, project.Id, (client, ct) => client.OpenAsync(board, ct),
            token, usb: true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new RbpTcpEndpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var authority = build.RbpSecureTcp ? RbpPairing.CreateAuthority(project.Id) : null;
        using var pairing = authority == null ? null : Issue(authority);
        byte[] clientPin = [];
        using var serverCert = pairing == null ? null : FromUsbPacket(pairing);
        if (build.RbpSecureTcp && build.ProjectArchiveBytes > 0)
        {
            await Task.WhenAll(Relay(), RecoverPairedAsync());
            board.Simulate("reset0");
            Console.WriteLine("PASS paired TLS archive recovery without a local project");
        }
        await Task.WhenAll(Relay(), build.RbpSecureTcp ? PairedEditor() : ReadOnlyEditor());
        Console.WriteLine(build.RbpSecureTcp ? "PASS USB and paired TLS editors on loopback" :
            "PASS combined USB editor and read-only Standard TCP editor on loopback");

        async Task Relay()
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var tls = build.RbpSecureTcp ? new SslStream(socket.GetStream()) : null;
            if (tls != null)
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12,
                    AllowTlsResume = false,
                    ServerCertificateContext = SslStreamCertificateContext.Create(serverCert!, null, offline: true),
                    ClientCertificateRequired = true,
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        CustomTrustStore = { authority! },
                        RevocationMode = X509RevocationMode.NoCheck
                    },
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                        errors == SslPolicyErrors.None && cert is not null &&
                        CryptographicOperations.FixedTimeEquals(clientPin, cert.GetCertHash(HashAlgorithmName.SHA256))
                }, token);
                Check(tls.IsMutuallyAuthenticated, "The client certificate was not authenticated.");
            }
            Stream stream = tls is null ? socket.GetStream() : tls;
            var frame = new byte[136];
            while (await stream.ReadAsync(frame.AsMemory(0, 1), token) != 0)
            {
                await stream.ReadExactlyAsync(frame.AsMemory(1, 5), token);
                int size = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4));
                Check(size is > 0 and <= 128, "Unexpected TCP frame length.");
                await stream.ReadExactlyAsync(frame.AsMemory(6, size + 2), token);
                var bytes = board.Command("0:" + Convert.ToHexString(frame.AsSpan(0, size + 8)));
                await stream.WriteAsync(bytes, token);
            }
        }

        RbpPairing Issue(X509Certificate2 ca)
        {
            var target = Guid.NewGuid();
            var bytes = RbpPairing.IssuePair(ca, target);
            try { return RbpPairing.ImportPair(bytes, project.Id, target); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        // Use precisely the server identity and client pin sent to the board.
        X509Certificate2 FromUsbPacket(RbpPairing pair)
        {
            var packet = RbpPairing.Packet(pair, build.RbpStandardTcp ? 49443 : 0);
            try
            {
                int Size(int i) => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(i));
                int start = 13 + Size(7), length = Size(9);
                using var server = X509CertificateLoader.LoadCertificate(packet.AsSpan(start, length));
                using var key = ECDsa.Create();
                key.ImportECPrivateKey(packet.AsSpan(start + length, Size(11)), out _);
                using var cert = server.CopyWithPrivateKey(key);
                clientPin = packet[^64..^32];
                return RbpNetworkEndpoint.ImportClientCertificate(cert);
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
        }

        async Task RecoverPairedAsync()
        {
            using var client = new Connection();
            await client.OpenAsync(pairing!.Endpoint(endpoint.Host, endpoint.Port), token);
            await RecoverAsync(client, project, build, token);
        }

        async Task PairedEditor()
        {
            var paired = pairing!.Endpoint(endpoint.Host, endpoint.Port);
            using var tls = await RbpEditorMonitor.OpenAsync(build, project.Id,
                (client, ct) => client.OpenAsync(paired, ct), token, usb.Peer.Device, usb: false, secure: true);
            Check(tls.CanWrite && tls.CanSetMode && tls.CanPress, "The paired editor could not control the board.");
            var flags = build.Watches.Single(w => w.Name == "Global.Flags").Id;
            Check(await tls.WriteAsync(flags, LiveScalar.FromUnsigned(0x80000000), false, null, token) == null,
                "Secure TCP rejected a UDINT write.");
            await usb.PollAsync([flags], false, token);
            Check(usb.Value(flags) == LiveScalar.FromUnsigned(0x80000000), "USB lost bit 31 from the paired editor.");
            var manual = build.Watches.Single(w => w.Name == "Global.Manual").Id;
            var button = build.ButtonSlots.Values.Single();
            var seen = build.RbpEngineeringWatches.Single(w => w.Name == "Main.Seen").Id;
            Check(await tls.WriteAsync(manual, null, true, null, token) == null &&
                await tls.SetButtonAsync(button, true, 7, default, token) == null, "The controller rejected paired commands.");
            await usb.PollAsync([manual, button], false, token);
            await tls.PollAsync([seen], false, token);
            Check(usb.Value(manual) == LiveScalar.FromBoolean(true) && usb.Value(button) == LiveScalar.FromBoolean(true) &&
                tls.Value(seen) == LiveScalar.FromBoolean(true), "USB/TLS editor values did not match the ladder.");
            Check(await tls.SetModeAsync(SimulatorMode.Stop, token) == null, "Paired Stop rejected.");
            await usb.PollAsync([manual, button], false, token);
            Check(usb.Mode == SimulatorMode.Stop && usb.Value(button) == LiveScalar.FromBoolean(false),
                "USB editor missed the paired Stop or lease cancellation.");
        }

        async Task ReadOnlyEditor()
        {
            using var tcp = await RbpEditorMonitor.OpenAsync(build, project.Id,
                (client, ct) => client.OpenAsync(endpoint, ct), token, usb.Peer.Device, usb: false);
            Check(!tcp.CanWrite && !tcp.CanSetMode && !tcp.CanPress && usb.CanWrite && usb.CanSetMode && usb.CanPress,
                "Editor permissions did not follow the selected transport.");
            var flags = build.Watches.Single(w => w.Name == "Global.Flags").Id;
            await tcp.PollAsync([flags], false, token);
            Check(tcp.Value(flags) == LiveScalar.FromUnsigned(uint.MaxValue) &&
                await tcp.WriteAsync(flags, null, true, 31, token) != null, "Standard TCP UDINT access is read-only.");
            var manual = build.Watches.Single(w => w.Name == "Global.Manual").Id;
            var button = build.ButtonSlots.Values.Single();
            await tcp.PollAsync([manual, button], false, token);
            Check(await tcp.WriteAsync(manual, null, true, null, token) != null &&
                await tcp.SetModeAsync(SimulatorMode.Stop, token) != null &&
                await tcp.SetButtonAsync(button, true, 1, default, token) != null, "TCP editor accepted controls.");
            Check(await usb.WriteAsync(manual, null, true, null, token) == null &&
                await usb.SetModeAsync(SimulatorMode.Stop, token) == null, "USB editor lost control.");
            await tcp.PollAsync([manual, button], false, token);
            Check(tcp.Mode == SimulatorMode.Stop && tcp.Value(manual) == LiveScalar.FromBoolean(true) &&
                tcp.Value(button) == LiveScalar.FromBoolean(false), "TCP editor missed the USB change.");
        }
    }

    private static byte[] Frame(byte[] id, int tx, int service, byte[] args)
    {
        var writer = new CborWriter();
        writer.WriteStartArray(4);
        writer.WriteByteString(id);
        writer.WriteInt32(tx);
        writer.WriteInt32(service);
        writer.WriteEncodedValue(args);
        writer.WriteEndArray();
        var body = writer.Encode();
        return WithCrc([0x52, 0x42, 1, 0, 0, (byte)body.Length, .. body]);
    }

    private sealed class Link(Func<byte[], byte[]> exchange)
    {
        public byte[] Id { get; private set; } = [];
        public int Tx { get; private set; }

        public byte[] Identify(byte[] args)
        {
            var response = exchange(Frame(new byte[8], 0, 1, args));
            var next = Session(response);
            Check(!next.SequenceEqual(Id), "New nonce reused the old session.");
            Id = next;
            Tx = 0;
            return Payload(response)[12..].ToArray();
        }

        public byte[] Next(int service, byte[] args, bool advance = true) =>
            Frame(Id, advance ? ++Tx : Tx + 1, service, args);

        public byte[] Reply(byte[] request, int error = 0, int? detail = null)
        {
            var response = exchange(request);
            var sent = new CborReader(request.AsMemory(6, request.Length - 8));
            var reply = new CborReader(Payload(response).ToArray());
            Check(reply.ReadStartArray() == 4 && sent.ReadStartArray() == 4 &&
                reply.ReadByteString().SequenceEqual(sent.ReadByteString()) && reply.ReadInt32() == sent.ReadInt32() &&
                reply.ReadInt32() == error, $"Unexpected reply {Convert.ToHexString(response)} to {Convert.ToHexString(request)}.");
            var body = reply.ReadEncodedValue().ToArray();
            reply.ReadEndArray();
            Check(reply.BytesRemaining == 0 && (error == 0 || body is [var code] && code == (detail ?? 0xf6)),
                "Unexpected error detail or trailing bytes.");
            return body;
        }

        public byte[] Call(int service, byte[] args, int error = 0, int? detail = null) =>
            Reply(Next(service, args), error, detail);

        public void Sample(int service, byte[] args, byte[] expected, byte mode = 1)
        {
            var r = new CborReader(Call(service, args));
            Check(r.ReadStartArray() == 3 && r.ReadInt32() == mode && r.ReadUInt32() > 0 &&
                r.ReadEncodedValue().Span.SequenceEqual(expected), "Unexpected USB/TCP sample or watch delta.");
        }
    }
}
