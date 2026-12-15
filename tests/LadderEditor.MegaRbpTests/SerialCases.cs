using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using LadderEditor.Core;
using Rbp.Client;
using static LadderEditor.MegaRbpTests.Program;

namespace LadderEditor.MegaRbpTests;

internal static class SerialCases
{
    private const int LiteMaxRequest = 76;

    internal static void CheckWire(string executable, bool lite)
    {
        using var serial = new SerialHarness(executable);
        // The independent IDENTIFY frame from the protocol vectors.
        var hello = Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E");
        var corrupt = hello.ToArray();
        corrupt[^1] ^= 1;
        Check(serial.Exchange(corrupt).Length == 0, "A bad CRC must never receive a reply.");
        // Legacy LP mode command, impossible length and a repeated first sync byte.
        var handshake = serial.Exchange([0x4c, 0x50, 4, 0x83, 1, 4, 0, 0x52, 0x42, 1, 0, 0xff, 0xff, 0x52, .. hello]);
        byte[] session = Session(handshake);
        Check(handshake.SequenceEqual(serial.Exchange(hello)), "The handshake retry should replay the reply.");
        var identify = new CborReader(Payload(handshake).ToArray());
        Check(identify.ReadStartArray() == 4, "Invalid IDENTIFY envelope.");
        for (int i = 0; i < 3; i++) identify.SkipValue();
        Check(identify.ReadStartArray() == 6, "Invalid IDENTIFY reply.");
        for (int i = 0; i < 5; i++) identify.SkipValue();
        int[] limits = lite ? [LiteMaxRequest, 128, 8, 0, 0, 0, 200, 30000, 1] : [128, 256, 16, 0, 4, 16, 200, 30000, 1];
        Check(handshake.Length <= 128 + 8, "IDENTIFY exceeded the bootstrap reply budget.");
        Check(identify.ReadStartArray() == limits.Length && limits.All(n => identify.ReadInt32() == n),
            "Unexpected advertised serial limits.");

        var read = Request(1, 5, [0x83, 0, 1, 2]);
        Check(serial.Exchange(read, blocked: true).Length == 0, "Wrote to a blocked port.");
        var original = serial.Exchange([], elapsed: 4000);
        Expect(original, 1, 0, "830101838200F58200F48200F4"); // Green, scan 1.
        Check(serial.Exchange(hello).Length == 0, "An old handshake rewound the transaction sequence.");
        Check(serial.Exchange(read).SequenceEqual(original), "READ retry did not preserve the original scan.");
        // A corrupt frame immediately followed by the next valid request.
        Expect(serial.Exchange([.. corrupt, .. Request(2, 5, [0x83, 0, 1, 2])]),
            2, 0, "830102838200F48200F58200F4"); // Amber, scan 2.

        Call(3, 5, [0x82, 0, 0], 2); // Duplicate slot
        Call(4, 5, [0x81, 0x18, 0], 2); // Non-minimal integer
        Call(5, 5, [0x82, 0, 0x18, 34], 6, "01"); // Private tag at native slot 34
        int excessive = limits[2] + 1;
        Call(6, 5, [(byte)(0x80 + excessive), .. Enumerable.Range(0, excessive).Select(i => (byte)i)], 10, "F6");
        Call(7, 6, [0x81, 0x83, 0, 0, 0xf5], 1, "F6"); // WRITE
        if (lite)
        {
            Call(8, 7, [0x82, 0, 0x81, 0x82, 0, 0xf6], 1, "F6"); // WATCH
            Call(9, 8, [0x81, 0], 1, "F6"); // CHANGES
        }
        else
        {
            Call(8, 7, [0x82, 0, 0x80], 0, "83010880"); // Clear absent group
            Call(9, 8, [0x81, 0], 12, "F6"); // No baseline
        }
        Call(10, 2, [0x80, 0], 2); // Trailing data
        Call(11, 3, [0x82, 0xf6, 0], 2); // Invalid limit
        Call(12, 4, [0x81, 0x6d, .. "Global.Hidden"u8], 6, "F6");
        Call(13, 5, [0x82, 9, 8], 0, "83010D828200FABFA0000082003A7FFFFFFF");
        Call(13, 2, [0x80], 5, "F6"); // Same tx, different operation
        Call(14, 2, [0x80], 3, "F6"); // Session invalidated

        Check(serial.Exchange(hello.AsSpan(0, 8)).Length == 0 &&
            serial.Exchange(hello.AsSpan(8), elapsed: 251).Length == 0, "A partial request survived a serial gap.");
        var old = session;
        var next = hello[..^2];
        next[^1] ^= 1;
        session = Session(serial.Exchange(WithCrc(next)));
        Check(!session.SequenceEqual(old), "Fresh IDENTIFY reused the prior session.");
        var current = session;
        session = old;
        Call(1, 5, [0x81, 0], 3, "F6"); // Must echo the old ID and leave the new one alone.
        session = current;
        Call(1, 2, [0x80], 0);
        var diagnostics = serial.Exchange(Request(2, 9, [0x80]), elapsed: 200);
        Expect(diagnostics, 2, 0, null);
        var counters = new CborReader(Payload(diagnostics)[12..].ToArray());
        Check(counters.ReadStartArray() == 9, "Wrong diagnostics format.");
        for (int i = 0; i < 4; i++) counters.SkipValue();
        Check(counters.ReadUInt32() == 1 && counters.ReadUInt32() >= 3 && counters.ReadUInt32() >= 15 &&
            counters.ReadUInt32() >= 2, "Missing timeout, malformed frame, request or duplicate count.");
        // The maximum payload must still work after discarding an oversized header.
        int length = limits[0] - 15;
        Check(serial.Exchange([0x52, 0x42, 1, 0, 0, (byte)(limits[0] + 1)]).Length == 0,
            "An oversized frame produced a reply.");
        Call(3, 4, [0x81, 0x78, (byte)length, .. Enumerable.Repeat((byte)'A', length)], 6, "F6");
        Call(4, 14, [0x80], 1, "F6"); // No button in this project.
        Call(5, 15, [0x80], 1, "F6"); // No project archive.
        serial.Exchange([], elapsed: 30001);
        Call(4, 2, [0x80], 3, "F6");
        Poll(serial, Session(serial.Exchange(hello)));

        byte[] Request(byte tx, byte service, byte[] args)
        {
            // These fixtures have one-byte tx and service numbers.
            return WithCrc([0x52, 0x42, 1, 0, 0, (byte)(12 + args.Length), 0x84, 0x48, .. session, tx, service, .. args]);
        }

        void Call(byte tx, byte service, byte[] args, byte result, string? data = null) =>
            Expect(serial.Exchange(Request(tx, service, args), elapsed: 200), tx, result, data);

        void Expect(byte[] frame, byte tx, byte result, string? data)
        {
            var reply = Payload(frame);
            Check(reply.StartsWith<byte>([0x84, 0x48, .. session, tx, result]), $"Unexpected tx {tx} reply {Convert.ToHexString(reply)}.");
            if (data != null)
                Check(reply[12..].SequenceEqual(Convert.FromHexString(data)),
                    $"Expected {data} on tx {tx}, received {Convert.ToHexString(reply[12..])}.");
        }
    }

    private static void Poll(SerialHarness serial, byte[] session)
    {
        // Cross both CBOR transaction width boundaries and several traffic cycles.
        uint lastScan = 0;
        for (uint tx = 1; tx <= 300; tx++)
        {
            var request = new CborWriter();
            request.WriteStartArray(4);
            request.WriteByteString(session);
            request.WriteUInt32(tx);
            request.WriteInt32(5);
            request.WriteEncodedValue([0x84, 0, 1, 2, 4]); // Three lamps and Cycle.ACC
            request.WriteEndArray();
            var body = request.Encode();
            var frame = WithCrc([0x52, 0x42, 1, 0, 0, (byte)body.Length, .. body]);
            var reply = new CborReader(Payload(serial.Exchange(frame, elapsed: 200)).ToArray());
            Check(reply.ReadStartArray() == 4 && reply.ReadByteString().SequenceEqual(session) &&
                reply.ReadUInt32() == tx && reply.ReadInt32() == 0 && reply.ReadStartArray() == 3 &&
                reply.ReadInt32() == 1, $"Unexpected polling response at tx {tx}.");
            var scan = reply.ReadUInt32();
            Check(scan > lastScan && reply.ReadStartArray() == 4, "Polling interrupted scanning.");
            lastScan = scan;
            var green = Lamp();
            var amber = Lamp();
            var red = Lamp();
            Check(reply.ReadStartArray() == 2 && reply.ReadInt32() == 0, "Bad timer sample.");
            var timer = reply.ReadInt32();
            Check(green == (timer < 4000) && amber == (timer is >= 4000 and < 6000) && red == (timer >= 6000),
                $"Inconsistent traffic light snapshot at scan {scan}.");

            bool Lamp()
            {
                Check(reply.ReadStartArray() == 2 && reply.ReadInt32() == 0, "Bad lamp sample.");
                var on = reply.ReadBoolean();
                reply.ReadEndArray();
                return on;
            }
        }
    }

    internal static byte[] Session(byte[] frame)
    {
        var reply = Payload(frame);
        Check(reply is [0x84, 0x48, _, _, _, _, _, _, _, _, 0, 0, 0x86, ..] &&
            reply[2..10].ContainsAnyExcept((byte)0), "Expected a nonzero session.");
        return reply[2..10].ToArray();
    }

    internal static ReadOnlySpan<byte> Payload(byte[] frame)
    {
        Check(frame is [0x52, 0x42, 1, 1, ..] && frame.Length is > 8 and <= 264 &&
            BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4)) == frame.Length - 8 &&
            frame.SequenceEqual(WithCrc(frame[..^2])), $"Invalid reply frame {Convert.ToHexString(frame)}.");
        return frame.AsSpan(6, frame.Length - 8);
    }

    internal static byte[] WithCrc(byte[] data)
    {
        var crc = 0xffff;
        foreach (byte octet in data)
        {
            crc ^= octet << 8;
            for (int i = 0; i < 8; i++) crc = (crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0);
        }
        return [.. data, (byte)(crc >> 8), (byte)crc];
    }

    internal static async Task<(Peer, Rbp.Client.Tag)> CheckClient(string executable, LadderProject project, bool lite)
    {
        var catalog = new SimulatorRuntime(project).CreatePublication(_ => true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var client = new Connection();
        var serial = new SerialHarness(executable);
        var peer = await client.OpenAsync(serial, token);
        Check(lite ? peer is { Batch: 8, Services: 0x1f1f, WatchGroups: 0, WatchItems: 0 } :
            peer is { Batch: 16, Services: 0x1fdf, WatchGroups: 4, WatchItems: 16 }, "Unexpected serial capabilities.");
        Check(peer.PollMs == 200 && peer.Project == project.Id.ToString("N") &&
            peer.Catalog == catalog.CatalogId?.ToString("N"), "Unexpected profile or catalog identity.");
        var tags = await client.BrowseAsync(token).ToArrayAsync(token);
        Check(client.Metrics.Requests > 2, "Expected multiple BROWSE pages.");
        Check(tags.Length == catalog.Tags.Count && tags.Zip(catalog.Tags).All(pair =>
            pair.First.Slot == pair.Second.Slot && pair.First.Path == pair.Second.Path &&
            pair.First.Key == pair.Second.Key.ToString("N") && (int)pair.First.Type == pair.Second.Type &&
            !pair.First.Writable), "Native and simulator tag directories differ.");
        foreach (var tag in tags)
        {
            var byPath = await client.ResolveAsync(tag.Path.ToLowerInvariant(), null, token);
            var byKey = await client.ResolveAsync(tag.Path, tag, token);
            Check(tag == byPath && tag == byKey, $"Key and case-insensitive lookup disagree for {tag.Path}.");
        }
        // Include both numeric tags and a lamp even with Lite's smaller batch.
        var first = await client.ReadAsync([tags[0], .. tags.Skip(8).Take(peer.Batch - 1)], token);
        Check(first.Mode == "Run" && first.Samples.Length == peer.Batch && first.Samples[0].Value is bool &&
            first.Samples[1].Value is int.MinValue && first.Samples[2].Value is -1.25f,
            "Failed a full read containing BOOL, signed DINT and binary32 REAL values.");
        if (!lite) await WatchCases.CheckClient(client, serial, tags, token);
        var status = await client.StatusAsync(token);
        Check(status.Mode == "Run" && status.Scan > first.Scan && status.Fault == null, "Scanning stopped during polling.");
        var stats = await client.DiagnosticsAsync(token);
        Check(stats is { PeakScanUs: 17, Overruns: 0, BadFrames: 0, PartialTimeouts: 0 } &&
            stats.Requests == client.Metrics.Requests, "Controller and client diagnostics disagree.");
        return (peer, tags.Single(t => t.Path == "Global.Offset"));
    }

    // Both transports use identical frames. Relay Explorer's loopback monitor to the
    // generated Lite sketch so this also covers automatic READ fallback without USB.
    internal static async Task CheckReadFallback(string executable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await Task.WhenAll(Relay(), Monitor(((IPEndPoint)listener.LocalEndpoint).Port));

        async Task Relay()
        {
            using var serial = new SerialHarness(executable);
            using var socket = await listener.AcceptTcpClientAsync(token);
            var stream = socket.GetStream();
            var frame = new byte[LiteMaxRequest + 8];
            while (await stream.ReadAsync(frame.AsMemory(0, 1), token) != 0)
            {
                await stream.ReadExactlyAsync(frame.AsMemory(1, 5), token);
                int size = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2));
                Check(size is > 0 and <= LiteMaxRequest, "Lite request exceeded the frame budget.");
                await stream.ReadExactlyAsync(frame.AsMemory(6, size + 2), token);
                var reply = serial.Exchange(frame.AsSpan(0, size + 8), elapsed: 200);
                Check(reply.Length is > 8 and <= 136, "Missing or oversized Lite reply.");
                await stream.WriteAsync(reply, token);
            }
        }

        async Task Monitor(int port)
        {
            int position = 0, sweeps = 0;
            bool diagnostics = false;
            await foreach (var update in RbpMonitor.WatchAsync(port, token))
            {
                Check(update.Metrics.Errors == 0 && update.Reconnects == 0, "Monitor attempted an unsupported service.");
                if (update.Diagnostics != null) diagnostics = true;
                if (update.Batch is not { } batch) continue;
                Check(batch is { Mode: "Run", Changes: null, IsStale: false } &&
                    batch.Samples.Length == Math.Min(8, 34 - position), "Expected an ordinary Lite read.");
                foreach (var sample in batch.Samples)
                    Check(sample.Tag.Slot == position++ && sample.Value != null, "Lite monitor skipped a value.");
                if (position != 34) continue;
                position = 0;
                if (++sweeps == 2) break;
            }
            Check(sweeps == 2 && diagnostics, "Missing Lite refresh or telemetry.");
        }
    }

    internal static async Task CheckRebind(string executable, Peer original, Rbp.Client.Tag saved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var client = new Connection();
        var peer = await client.OpenAsync(new SerialHarness(executable), token);
        Check(peer.Device == original.Device && peer.Project == original.Project && peer.Catalog != original.Catalog,
            "Expected the same project with a different slot map.");
        var moved = await client.ResolveAsync(saved.Path, saved, token);
        Check(moved.Key == saved.Key && moved.Slot != saved.Slot && moved.Path == "Global.RenamedOffset",
            "Stable tag identity was lost after a firmware rebuild.");
        var read = await client.ReadAsync([moved], token);
        Check(read.Samples.Single().Value is int.MinValue, "Read followed the new occupant of the stale slot.");
    }
}
