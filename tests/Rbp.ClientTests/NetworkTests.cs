using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rbp.Client;

// Loopback only. Neither peer has a trusted root or a certificate naming 127.0.0.1.
internal static class NetworkTests
{
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2", ServerAuth = "1.3.6.1.5.5.7.3.1";

    public static async Task RunAsync(Dictionary<string, byte[]> frames, Func<byte[], byte[]> handshake,
        Func<byte[], byte[]> stamp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RBP temporary CA", rootKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var now = DateTimeOffset.UtcNow;
        using var root = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
        using var server = Leaf(root, ServerAuth);
        using var client = Leaf(root, ClientAuth, viaPem: true);
        using var stranger = Leaf(root, ServerAuth);
        using var expired = Leaf(root, ServerAuth, expired: true);
        using var expiredClient = Leaf(root, ClientAuth, expired: true);
        using var selfSigned = Leaf(null, ServerAuth);
        using var publicOnly = X509CertificateLoader.LoadCertificate(client.RawData);
        string Pin(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        RbpNetworkEndpoint Endpoint(X509Certificate2 cert, bool bench) => new("127.0.0.1", port, client, Pin(cert), bench);
        foreach (var bad in new[] { server, publicOnly, expiredClient })
        {
            try { _ = new RbpNetworkEndpoint("127.0.0.1", port, bad, Pin(server)); }
            catch (AuthenticationException) { continue; }
            throw new Exception("Client certificate without the correct role, key or validity was accepted.");
        }
        try
        {
            _ = new RbpNetworkEndpoint("127.0.0.1", port, client, "not a pin");
            throw new Exception("Malformed pin was accepted.");
        }
        catch (ArgumentException) { }

        async Task ReplyAsync(Stream stream, string name, bool changedDevice = false, bool byKey = false,
            bool standardTcp = false, bool engineering = false)
        {
            var header = new byte[6];
            await stream.ReadExactlyAsync(header, token);
            var frame = new byte[8 + BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4))];
            header.CopyTo(frame, 0);
            await stream.ReadExactlyAsync(frame.AsMemory(6), token);
            if (!header.AsSpan(..4).SequenceEqual("RB\x01\x00"u8) || frame[17] != frames[name + " request"][17])
                throw new Exception($"Expected {name}.");
            var response = name == "identify" ? handshake(frame) : frames[name + " reply"].ToArray();
            if (standardTcp || engineering)
            {
                // Neither profile advertises public WRITE.
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(64), engineering ? (ushort)0x7fdf : (ushort)0x3df);
                if (engineering) response[70] = 224;
                response[72] = 0;
            }
            if (name == "resolve name") response[^3] = 1;
            if (changedDevice) // Replace the null device ID with a 16-byte identity.
                response = [.. response[..28], 0x50, .. new byte[16], .. response[29..]];
            if (name == "resolve name" && byKey &&
                (frame[19] != 0x50 || !frame.AsSpan(20, 16).SequenceEqual(response.AsSpan(21, 16))))
                throw new Exception("Reconnect did not resolve the saved tag key.");
            if (name == "watch") // Keep only the requested Global.Setpoint sample.
                response = [.. response[..22], 0x81, .. response[26..]];
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4), (ushort)(response.Length - 8));
            response[16] = frame[16];
            await stream.WriteAsync(stamp(response), token);
        }

        async Task ServePlainAsync(bool monitoring = false, bool byKey = false, bool changedDevice = false)
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var stream = socket.GetStream();
            await ReplyAsync(stream, "identify", changedDevice, standardTcp: monitoring || changedDevice);
            if (changedDevice) return;
            if (monitoring) await ReplyAsync(stream, "resolve name", byKey: byKey);
            await ReplyAsync(stream, "status");
            if (monitoring) await ReplyAsync(stream, "watch");
        }

        if (new RbpTcpEndpoint("localhost").Port != 49443 || new RbpTcpEndpoint("::1").Host != "::1")
            throw new Exception("Invalid Standard TCP defaults.");
        foreach (var (host, invalidPort) in new[] { ("", port), ("http://localhost", port), ("999.2.3.4", port),
                     ("localhost:42", port), ("localhost", 0), ("localhost", 65536) })
        {
            try { _ = new RbpTcpEndpoint(host, invalidPort); }
            catch (ArgumentException) { continue; }
            throw new Exception("Accepted malformed Standard TCP address.");
        }
        using (var simulator = new Connection())
        {
            var peer = ServePlainAsync();
            await simulator.OpenAsync(port, token);
            if ((await simulator.StatusAsync(token)).Mode != "Run") throw new Exception("Bad simulator STATUS.");
            await peer;
        }
        var tcp = new RbpTcpEndpoint("127.0.0.1", port);
        await using (var watch = RbpMonitor.WatchAsync(tcp, ["Global.Setpoint"], token).GetAsyncEnumerator(token))
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var session = ServePlainAsync(monitoring: true, byKey: attempt == 1);
                if (!await watch.MoveNextAsync() || watch.Current is not
                        { Peer.SupportsBuildId: true, Directory.Length: 1, Status.Mode: "Run" } ||
                    watch.Current.Reconnects != attempt || !await watch.MoveNextAsync() ||
                    watch.Current.Batch?.Samples is not [{ Tag.Path: "Global.Setpoint", Value: 20f }])
                    throw new Exception("Missing Standard TCP sample or failed reconnect.");
                await session;
                if (!await watch.MoveNextAsync() || watch.Current.OfflineReason == null)
                    throw new Exception("Standard TCP did not report connection loss.");
            }
            var changed = ServePlainAsync(changedDevice: true);
            try
            {
                await watch.MoveNextAsync();
                throw new Exception("Monitoring continued after the reported device changed.");
            }
            catch (RbpMonitorException ex) when (ex.InnerException is InvalidDataException &&
                ex.Message.Contains("device or project changed", StringComparison.Ordinal)) { }
            await changed;
        }
        Console.WriteLine("PASS RBP simulator and Standard TCP, read-only monitoring, key rebinding and changed device rejection");

        async Task ServeAsync(X509Certificate2 cert, bool bench, bool reject = false, bool requireClient = true,
            bool expectFailure = false, bool monitor = false, bool engineering = false)
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var stream = new SslStream(socket.GetStream());
            var protocol = bench ? SslProtocols.Tls12 : SslProtocols.Tls13;
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    EnabledSslProtocols = protocol,
                    AllowTlsResume = false,
                    ServerCertificateContext = SslStreamCertificateContext.Create(cert, null, offline: true),
                    ClientCertificateRequired = requireClient,
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck
                    },
                    RemoteCertificateValidationCallback = (_, remote, _, _) =>
                        !requireClient || (!reject && remote != null && remote.GetRawCertData().SequenceEqual(client.RawData))
                }, token);
                if (expectFailure)
                {
                    if (await stream.ReadAsync(new byte[1], token) != 0)
                        throw new Exception("RBP data was sent to an unpaired server.");
                    return;
                }
            }
            catch (Exception ex) when (expectFailure && ex is AuthenticationException or IOException) { return; }
            if (stream.SslProtocol != protocol || !stream.IsMutuallyAuthenticated)
                throw new Exception("Unexpected TLS negotiation.");
            await ReplyAsync(stream, "identify", engineering: engineering);
            if (monitor)
            {
                await ReplyAsync(stream, "browse first");
                await ReplyAsync(stream, "browse next");
            }
            await ReplyAsync(stream, "status");
        }

        var editor = new RbpNetworkEndpoint("127.0.0.1", port, client, Pin(server), tls12Bench: true, engineering: true);
        foreach (var reset in new[] { false, true })
        {
            // The previous session can still own the firmware's one secure
            // slot. Accept and close without speaking TLS, by FIN or reset.
            using var c = new Connection();
            var opening = c.OpenAsync(editor, token);
            using var socket = await listener.AcceptTcpClientAsync(token);
            if (await socket.GetStream().ReadAsync(new byte[4096], token) == 0)
                throw new Exception("Editor closed before starting TLS.");
            if (reset)
            {
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
            else socket.Client.Shutdown(SocketShutdown.Send);
            try { await opening; }
            catch (RbpHandshakeClosedException) when (!c.IsSecureEngineering) { continue; }
            throw new Exception("An early socket closure was not reported.");
        }
        foreach (bool wrongPin in new[] { true, false })
        {
            var peer = ServeAsync(wrongPin ? stranger : server, bench: true, reject: !wrongPin, expectFailure: true);
            using var c = new Connection();
            try { await c.OpenAsync(editor, token); }
            catch (AuthenticationException ex) when (ex is not RbpHandshakeClosedException && !c.IsSecureEngineering)
            {
                await peer;
                continue;
            }
            throw new Exception("An editor certificate rejection was treated as a temporary closure.");
        }
        Console.WriteLine("PASS paired TLS socket closure, reset and terminal certificate rejection");

        foreach (var bench in new[] { false, true })
        {
            foreach (var optIn in new[] { false, true })
            {
                var peer = ServeAsync(server, bench, engineering: true);
                using var c = new Connection();
                await c.OpenAsync(new RbpNetworkEndpoint("127.0.0.1", port, client, Pin(server), bench, engineering: optIn), token);
                if (c.IsSecureEngineering != optIn || c.SupportsEngineeringReads != optIn || c.SupportsProjectUpload != optIn ||
                    c.SupportsEngineeringWrites != optIn || c.SupportsModeControl != optIn || c.SupportsButtonLeases != optIn)
                    throw new Exception("TLS engineering capabilities did not follow explicit opt-in.");
                if (!optIn)
                {
                    try
                    {
                        await c.ReadProjectArchiveAsync(512, token);
                        throw new Exception("A read-only TLS monitor was allowed to upload.");
                    }
                    catch (InvalidDataException) { }
                }
                try
                {
                    await c.SetModeAsync(false, token);
                    throw new Exception("Sent a command before verifying the paired controller's build.");
                }
                catch (InvalidDataException) when (!optIn) { }
                catch (InvalidOperationException) when (optIn) { }
                _ = await c.StatusAsync(token);
                await peer;
            }
            foreach (var cert in new[] { server, selfSigned })
            {
                var peer = ServeAsync(cert, bench);
                using var c = new Connection();
                await c.OpenAsync(Endpoint(cert, bench), token);
                if (await c.StatusAsync(token) != new ControllerStatus("Run", 100, 2050, null))
                    throw new Exception("Bad TLS STATUS.");
                await peer;
            }

            async Task RejectAsync(Task peer, X509Certificate2 pinned)
            {
                using var c = new Connection();
                try { await c.OpenAsync(Endpoint(pinned, bench), token); }
                catch (AuthenticationException)
                {
                    await peer;
                    return;
                }
                throw new Exception("An unauthorized TLS session was accepted.");
            }

            await RejectAsync(ServeAsync(server, !bench, expectFailure: true), server);
            await RejectAsync(ServeAsync(server, bench, reject: true, expectFailure: true), server);
            await RejectAsync(ServeAsync(server, bench, requireClient: false, expectFailure: true), server);
            await RejectAsync(ServeAsync(expired, bench, expectFailure: true), expired);
            await RejectAsync(ServeAsync(client, bench, expectFailure: true), client);

            await using var monitor = RbpMonitor.WatchAsync(Endpoint(server, bench), token).GetAsyncEnumerator(token);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var session = ServeAsync(server, bench, monitor: true);
                if (!await monitor.MoveNextAsync() || monitor.Current is not { Directory.Length: 3, Status.Mode: "Run" } ||
                    monitor.Current.Reconnects != attempt)
                    throw new Exception("Missing TLS directory or failed reconnect.");
                await session;
                if (!await monitor.MoveNextAsync() || monitor.Current.OfflineReason == null)
                    throw new Exception("Connection loss did not mark the TLS monitor stale.");
            }
            var impostor = ServeAsync(stranger, bench, expectFailure: true);
            try
            {
                await monitor.MoveNextAsync();
                throw new Exception("The monitor retried a failed TLS pin.");
            }
            catch (RbpMonitorException ex) when (ex.InnerException is AuthenticationException &&
                ex.Message.Contains("SHA-256", StringComparison.Ordinal)) { }
            await impostor;
            Console.WriteLine($"PASS RBP mutual TLS {(bench ? "1.2 bench" : "1.3")}, certificate roles, version isolation and pin checks on reconnect");
        }
    }

    private static X509Certificate2 Leaf(X509Certificate2? root, string purpose, bool expired = false, bool viaPem = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RBP leaf", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(purpose) }, true));
        var now = DateTimeOffset.UtcNow;
        var end = expired ? now.AddHours(-1) : now.AddDays(1);
        using var leaf = root == null ? request.CreateSelfSigned(now.AddDays(-1), end) :
            request.Create(root, now.AddDays(-1), end, RandomNumberGenerator.GetBytes(16));
        if (viaPem)
        {
            var directory = Directory.CreateTempSubdirectory();
            var certFile = Path.Combine(directory.FullName, "client.pem");
            var keyFile = Path.Combine(directory.FullName, "key.pem");
            try
            {
                File.WriteAllText(certFile, leaf.ExportCertificatePem());
                File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
                return RbpNetworkEndpoint.LoadClientCertificate(certFile, keyFile);
            }
            finally
            {
                File.Delete(keyFile);
                File.Delete(certFile);
                directory.Delete();
            }
        }
        using var pair = root == null ? leaf : leaf.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null);
    }
}
