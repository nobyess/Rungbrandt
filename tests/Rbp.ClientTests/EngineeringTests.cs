using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rbp.Client;

internal static partial class EngineeringTests
{
    private static readonly byte[] Build = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly string BuildId = Convert.ToHexStringLower(Build);
    private static readonly Tag[] Slots =
    [
        new(8, "", "Main.Private", Scalar.BOOL, false),
        new(255, "", "Main.Count", Scalar.DINT, false),
        new(65535, "", "Main.Actual", Scalar.REAL, false)
    ];

    public static async Task RunAsync(Dictionary<string, byte[]> frames, Func<byte[], byte[]> handshake,
        Func<byte[], byte[]> stamp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        byte[] Hello(byte[] request, ushort services)
        {
            var response = handshake(request);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(64), services);
            response[68] = 128; // maxRequest
            if ((services & 0xc0) == 0) // Lite has no WATCH groups or items.
            {
                response[68] = 76;
                response[70] = 128;
                response[73] = response[74] = 0;
                response[76] = 200;
            }
            else if ((services & 0x4000) != 0) response[70] = 221; // minimum for 192-byte archive chunks
            response[72] = 0; // maxWrite
            return stamp(response);
        }
        byte[] Reply(byte[] request, byte[] data, byte result = 0)
        {
            byte[] frame = [0x52, 0x42, 1, 1, 0, 0, 0x84, 0x48, 1, 2, 3, 4, 5, 6, 7, 8,
                request[16], result, .. data, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(frame.Length - 8));
            return stamp(frame);
        }
        byte[] buildReply = [0x81, 0x58, 32, .. Build];
        // Run, scan 42, good BOOL/DINT/REAL. Engineering IDs use all three CBOR slot widths.
        byte[] readReply = Convert.FromHexString("8301182A838200F5820038298200FA41A00000");
        byte[] expectedRead = [0x82, 0x58, 32, .. Build, 0x83, 8, 0x18, 255, 0x19, 255, 255];
        byte[]? delayedRequest = null;
        bool delay = true, deny = false;
        ScriptedSerial Usb(ushort services = 0x7df) => new((wire, request) =>
        {
            Check(stamp(request.ToArray()).SequenceEqual(request), "Bad request CRC.");
            switch (request[17])
            {
                case 1:
                    if (delay)
                    {
                        delay = false;
                        delayedRequest = request;
                        wire.Receive(null); // The bootloader missed the first IDENTIFY.
                        return;
                    }
                    Check(delayedRequest == null || delayedRequest.SequenceEqual(request), "Changed IDENTIFY retry.");
                    delayedRequest = null;
                    wire.Receive(Hello(request, services));
                    break;
                case 4:
                    var result = frames["resolve name reply"].ToArray();
                    result[16] = request[16];
                    result[^3] = 1; // read only
                    wire.Receive(stamp(result));
                    break;
                case 10:
                    Check(request.AsSpan(18, request.Length - 20).SequenceEqual(new byte[] { 0x80 }), "BUILD_ID needs [].");
                    wire.Receive(Reply(request, buildReply));
                    break;
                case 11:
                    Check(request.AsSpan(18, request.Length - 20).SequenceEqual(expectedRead), "Wrong hash or slot list.");
                    wire.Receive(deny ? Reply(request, [0xf6], 7) : Reply(request, readReply));
                    break;
                default: throw new Exception("Unexpected USB service.");
            }
        });

        using (var wire = Usb())
        using (var c = new Connection())
        {
            var peer = await c.OpenAsync(wire, token);
            Check(peer.SupportsBuildId && c.SupportsEngineeringReads && c.WatchBatch == 4 &&
                c.Metrics.Retries == 1, "USB capability negotiation or delayed boot failed.");
            await Reject<InvalidOperationException>(() => c.ReadEngineeringAsync(Slots, token));
            await c.VerifyBuildAsync(BuildId.ToUpperInvariant(), token);
            Check(!c.SupportsProjectUpload, "Expected an archive-free build.");
            await Reject<InvalidDataException>(() => c.ReadProjectArchiveAsync(512, token));
            var publicTag = await c.ResolveAsync("Global.Setpoint", null, token);
            var before = c.Metrics;
            await Reject<ArgumentException>(() => c.ReadEngineeringAsync([], token));
            await Reject<ArgumentException>(() => c.ReadEngineeringAsync([publicTag], token));
            await Reject<ArgumentException>(() => c.ReadEngineeringAsync([Slots[0], Slots[0]], token));
            await Reject<ArgumentException>(() => c.ReadEngineeringAsync([Slots[0] with { Type = Scalar.INT }], token));
            await Reject<ArgumentException>(() => c.ReadEngineeringAsync(Enumerable.Repeat(Slots[0], peer.Batch + 1).ToArray(), token));
            Check(c.Metrics == before, "Invalid slot request sent bytes.");
            var batch = await c.ReadEngineeringAsync(Slots, token);
            Check(batch is { Mode: "Run", Scan: 42, Samples: [{ Value: true }, { Value: -42 }, { Value: 20f }] } &&
                batch.Samples.Select(s => s.Tag).SequenceEqual(Slots), "Engineering sample decoding failed.");
            await Reject<ArgumentException>(() => c.ReadAsync(Slots, token));
            await Reject<ArgumentException>(() => c.WatchAsync(0, [new(Slots[0])], token));
            Check(ReferenceEquals(publicTag, await c.ResolveAsync("Global.Setpoint", null, token)),
                "Engineering reads changed a public binding with the same slot number.");
            var next = await c.ReadEngineeringAsync(Slots, token);
            Check(Stopwatch.GetElapsedTime(batch.SentAt, next.SentAt).TotalMilliseconds >= 120, "Skipped poll pacing.");
            deny = true;
            await Reject<InvalidDataException>(() => c.ReadEngineeringAsync(Slots, token));
            await Reject<InvalidOperationException>(() => c.ReadEngineeringAsync(Slots, token));
            deny = false;
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<InvalidDataException>(() => c.VerifyBuildAsync(BuildId[..^2] + "00", token));
            await Reject<InvalidOperationException>(() => c.ReadEngineeringAsync(Slots, token));
            await Reject<ArgumentException>(() => c.VerifyBuildAsync("bad", token));
            wire.CheckBytes(c.Metrics);
        }
        using (var old = new Connection())
        {
            var peer = await old.OpenAsync(Usb(0x1df), token);
            Check(!peer.SupportsBuildId && !old.SupportsEngineeringReads, "Old firmware advertised new services.");
            await Reject<InvalidDataException>(() => old.VerifyBuildAsync(BuildId, token));
            Check(old.Metrics.Requests == 1, "Probed an unsupported service.");
        }
        using (var fresh = new Connection())
        {
            await fresh.OpenAsync(Usb(), token);
            await Reject<InvalidOperationException>(() => fresh.ReadEngineeringAsync(Slots, token));
            await fresh.VerifyBuildAsync(BuildId, token);
            readReply[7] = 1; // Integer where the compiled slot requires a BOOL.
            await Reject<InvalidDataException>(() => fresh.ReadEngineeringAsync(Slots, token));
            await Reject<InvalidOperationException>(() => fresh.StatusAsync(token));
        }
        foreach (byte[] malformed in new byte[][] { [0x81, 0x58, 31, .. Build[..31]], [.. buildReply, 0] })
        {
            buildReply = malformed;
            using var c = new Connection();
            await c.OpenAsync(Usb(), token);
            await Reject<InvalidDataException>(() => c.VerifyBuildAsync(BuildId, token));
            await Reject<InvalidOperationException>(() => c.ReadEngineeringAsync(Slots, token));
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = new RbpTcpEndpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        foreach (ushort services in new ushort[] { 0x3df, 0x7df, 0x3fdf, 0x7fdf })
        {
            async Task ServeAsync()
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                using var stream = socket.GetStream();
                var request = new byte[frames["identify request"].Length];
                await stream.ReadExactlyAsync(request, token);
                await stream.WriteAsync(Hello(request, services), token);
                request = new byte[frames["status request"].Length];
                await stream.ReadExactlyAsync(request, token);
                Check(request[17] == 10 && request[18] == 0x80, "Expected BUILD_ID over TCP.");
                await stream.WriteAsync(Reply(request, [0x81, 0x58, 32, .. Build]), token);
                Check(await stream.ReadAsync(new byte[1], token) == 0, "Sent engineering data over TCP.");
            }
            var server = ServeAsync();
            using (var c = new Connection())
            {
                var peer = await c.OpenAsync(address, token);
                Check(peer.SupportsBuildId && !c.SupportsEngineeringReads, "TCP peer enabled engineering reads.");
                Check(!c.SupportsProjectUpload, "TCP peer enabled project upload.");
                await Reject<InvalidDataException>(() => c.ReadProjectArchiveAsync(512, token));
                await c.VerifyBuildAsync(BuildId, token);
                await Reject<InvalidDataException>(() => c.ReadEngineeringAsync(Slots, token));
                await RejectCommands(c, token);
                Check(c.Metrics.Requests == 2, "Sent USB engineering request to TCP peer.");
            }
            await server;
        }
        Console.WriteLine("PASS BUILD_ID, USB engineering slots, boot retries, public directory separation and TCP isolation");
        await CheckLite(Hello, Reply);
        await CheckCommands(Hello, Reply, stamp);
        await CheckArchives(Hello, Reply, stamp, 0x7fdf, 192);
        await CheckArchives(Hello, Reply, stamp, 0x7f1f, 96);
    }

    private static async Task CheckLite(Func<byte[], ushort, byte[]> hello,
        Func<byte[], byte[], byte, byte[]> reply)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        // All eight IDs require three bytes each. A full-width transaction number
        // takes four more bytes than the small transaction numbers used here.
        var slots = Enumerable.Range(65528, 8).Select(id => new Tag((ushort)id, "", $"Main.Value{id}", Scalar.DINT, false)).ToArray();
        slots[^1] = slots[^1] with { Type = Scalar.UDINT };
        byte[] values = [0x83, 1, 1, 0x88, .. slots.Take(7).SelectMany(_ => new byte[] { 0x82, 0, 0x1a, 0x7f, 255, 255, 255 }),
            0x82, 0, 0x1a, 255, 255, 255, 255];
        foreach (ushort services in new ushort[] { 0x3f1f, 0x071f }) // Normal boot and read-only epoch fallback.
        {
            using var wire = new ScriptedSerial((link, request) =>
            {
                Check(request.Length - 8 + 4 <= 76, "Lite USB request exceeds the full-width transaction budget.");
                switch (request[17])
                {
                    case 1: link.Receive(hello(request, services)); break;
                    case 10: link.Receive(reply(request, [0x81, 0x58, 32, .. Build], 0)); break;
                    case 11:
                        Check(request.Length - 8 + 4 == 76, "Did not exercise maximum Lite slot and transaction widths.");
                        link.Receive(reply(request, values, 0));
                        break;
                    case 12 or 13 or 14 when services == 0x3f1f:
                        link.Receive(reply(request, [0x82, 1, 2], 0));
                        break;
                    default: throw new Exception($"Unexpected Lite service {request[17]}.");
                }
            });
            using var c = new Connection();
            var peer = await c.OpenAsync(wire, token);
            Check(peer is { Batch: 8, PollMs: 200, WatchGroups: 0 } && c.WatchBatch == 0 &&
                c.SupportsEngineeringReads && !c.SupportsProjectUpload, "Incorrect Lite capabilities.");
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<NotSupportedException>(() => c.WatchAsync(0, [], token));
            var batch = await c.ReadEngineeringAsync(slots, token);
            Check(batch.Samples.Length == 8 && batch.Samples.Take(7).All(s => s.Value is int.MaxValue) &&
                batch.Samples[^1].Value is uint.MaxValue, "Incomplete Lite read.");
            if (services == 0x3f1f)
            {
                await c.WriteEngineeringAsync(65535, Scalar.UDINT, 0, uint.MaxValue, 0, token);
                await c.SetModeAsync(true, token);
                await c.SetButtonLeaseAsync(65534, true, uint.MaxValue, token);
                await c.SetButtonLeaseAsync(65534, false, uint.MaxValue, token);
            }
            else await RejectCommands(c, token);
            wire.CheckBytes(c.Metrics);
        }
        Console.WriteLine("PASS RBP Lite eight-slot USB reads, controls and read-only fallback without WATCH");
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new Exception(message);
    }
}
