using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Rbp.Client;

// Exercise the independent client against the spec's captured frames. No physical port is opened.
using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors.json")));
var frames = doc.RootElement.GetProperty("frames").EnumerateArray().ToDictionary(
    item => item.GetProperty("name").GetString()!,
    item => Convert.FromHexString(item.GetProperty("hex").GetString()!.Replace(" ", "")));

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = deadline.Token;
byte[]? firstRead = null;
long lastStatus = 0;
using var serial = new ScriptedSerial((link, request) =>
{
    Check(Crc(request) == 0, "Bad outbound checksum.");
    int tx = request[16];
    switch (tx)
    {
        case 0:
            var reply = Handshake(request);
            var late = reply.ToArray();
            late[20] ^= 1;
            var damaged = reply.ToArray();
            damaged[^1] ^= 1;
            // Skip startup noise, keep a trailing 'R', recover from a bogus oversized header,
            // ignore a corrupt frame and a reply to a previous handshake, then read byte by byte.
            link.Receive([0x00, 0x52, 0x52, 0x42, 1, 1, 0xff, 0xff, .. damaged, .. Stamp(late)]);
            foreach (var b in reply) link.Receive([b]);
            break;
        case 1:
            Check(request.SequenceEqual(frames["status request"]), "Mismatch on STATUS.");
            link.Receive(frames["status reply"][..9]);
            link.Receive(null); // Wait for the 250 ms inter-byte gap deadline.
            link.Receive(frames["status reply"]);
            break;
        case 2:
            link.Receive(frames["browse first reply"]);
            break;
        case 3:
            Check(request[19] == 3, "Second BROWSE must start after slot 3.");
            link.Receive(frames["browse next reply"]);
            break;
        case 4:
            Check(request.SequenceEqual(frames["resolve key request"]), "Rebinding must use the saved key.");
            link.Receive(frames["resolve key reply"]);
            break;
        case 5:
            Check(request.SequenceEqual(frames["resolve name request"]), "Mismatch on RESOLVE by name.");
            link.Receive(frames["resolve name reply"]);
            break;
        case 6:
            Check(request.SequenceEqual(frames["read fan request"]), "Mismatch on READ.");
            if (firstRead == null)
            {
                firstRead = request;
                link.Receive(null); // Lost reply.
            }
            else
            {
                Check(firstRead.SequenceEqual(request), "Timeout retry changed the request.");
                link.Receive([.. frames["read fan reply"], .. frames["read fan reply"]]);
            }
            break;
        case 7:
            // Retry BUSY under a new transaction after waiting. A duplicate tx6 precedes this frame.
            link.Receive(Stamp(Convert.FromHexString("52420101000D84480102030405060708070B010000")));
            lastStatus = Stopwatch.GetTimestamp();
            break;
        case 8:
            Check(Stopwatch.GetElapsedTime(lastStatus).TotalMilliseconds >= 120, "Skipped shared poll pacing.");
            var status = frames["status reply"].ToArray();
            status[16] = 8;
            link.Receive(Stamp(status));
            break;
        case 9:
            link.Receive(null);
            break;
        default:
            throw new Exception($"Unexpected transaction {tx}.");
    }
});

using var connection = new Connection();
var peer = await connection.OpenAsync(serial, token);
Check(peer is { Batch: 8, PollMs: 125, Services: 511 } && connection.Metrics is { CrcErrors: 1, Unmatched: 1 },
    "Link negotiation or serial resynchronization failed.");
Check(await connection.StatusAsync(token) == new ControllerStatus("Run", 100, 2050, null), "Gap recovery failed.");
var tags = new List<Tag>();
await foreach (var tag in connection.BrowseAsync(token)) tags.Add(tag);
Check(tags.Select(t => t.Slot).SequenceEqual(new ushort[] { 2, 3, 8 }), "Did not browse across pages.");
Check(await connection.ResolveAsync("Old.Name", tags[1], token) == tags[1], "Could not resolve by key.");
Check(await connection.ResolveAsync("global.setpoint", null, token) == tags[2], "Could not resolve by path.");
await RejectAsync<ArgumentException>(() => connection.ReadAsync([tags[0] with { }], token));
await RejectAsync<ArgumentException>(() => connection.ReadAsync([tags[0], tags[0]], token));
var reading = await connection.ReadAsync([tags[0]], token);
Check(reading is { IsStale: true, Scan: 140, Samples: [{ Value: true }] } &&
      connection.Metrics is { Timeouts: 1, Retries: 1 }, "A delayed replay must retain the first send time.");
Check((await connection.StatusAsync(token)).Mode == "Run" && connection.Metrics is { Unmatched: 2, PollMs: > 125 },
    "Late duplicate or BUSY recovery failed.");
using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(connection.Metrics.PollMs + 150));
await RejectAsync<OperationCanceledException>(() => connection.StatusAsync(stop.Token));
await RejectAsync<InvalidOperationException>(() => connection.StatusAsync(token));
Check(connection.Metrics.Retries == 1, "A canceled request was retransmitted.");
serial.CheckBytes(connection.Metrics);
Console.WriteLine("PASS RBP serial framing, replay, binding, backoff, freshness and cancellation");
await CheckPortRemoval();
await CheckMonitoring();
await EngineeringTests.RunAsync(frames, Handshake, Stamp);
await NetworkTests.RunAsync(frames, Handshake, Stamp);

async Task CheckPortRemoval()
{
    foreach (var duringRead in new[] { false, true })
    {
        using var wire = new ScriptedSerial((link, request) =>
        {
            if (request[16] == 0) link.Receive(Handshake(request));
            else if (duringRead) link.PortClosed = true;
            else throw new InvalidOperationException("The port is closed.");
        });
        using var client = new Connection();
        await client.OpenAsync(wire, token);
        await RejectAsync<IOException>(() => client.StatusAsync(token));
        await RejectAsync<InvalidOperationException>(() => client.StatusAsync(token));
        Check(client.Metrics is { Errors: 1, Retries: 0 }, "A closed port must abandon the old session.");
    }
    // A CBOR type mismatch also throws InvalidOperationException. It must still
    // terminate monitoring instead of reconnecting to the same invalid peer.
    using var malformed = new ScriptedSerial((link, request) =>
    {
        if (request[16] == 0) link.Receive(Handshake(request));
        else
        {
            var reply = frames["status reply"].ToArray();
            reply[17] = 0xf6; // null where the reply requires an unsigned result code
            link.Receive(Stamp(reply));
        }
    });
    using var invalid = new Connection();
    await invalid.OpenAsync(malformed, token);
    await RejectAsync<InvalidDataException>(() => invalid.StatusAsync(token));
    Console.WriteLine("PASS Serial unplug during write or read remains distinct from malformed replies");
}

async Task CheckMonitoring()
{
    // Keep the captured transaction numbers. Replace the two WRITE operations
    // with a rejected WATCH replacement and a poll of its surviving baseline.
    string[] trace = ["identify", "status", "browse first", "browse next", "resolve key", "resolve name",
        "read fan", "watch", "changes empty", "changes at threshold", "write denied", "changes empty",
        "read quality", "changes bad", "clear watch", "watch", "changes bad"];
    bool lost = false;
    using var wire = new ScriptedSerial((link, request) =>
    {
        byte tx = request[16];
        var name = trace[tx];
        Check(Crc(request) == 0, $"Bad outbound checksum at tx {tx}.");
        if (tx is 7 or 8 or 9 or 12 or 13 or 14)
            Check(request.SequenceEqual(frames[name + " request"]), $"Mismatch on {name}.");
        if (tx == 9 && !lost)
        {
            lost = true;
            link.Receive(null);
            return;
        }
        var reply = tx == 0 ? Handshake(request) : frames[name + " reply"].ToArray();
        if (tx is 11 or 15 or 16)
        {
            reply[16] = tx;
            reply[21] = (byte)(92 + 8 * tx); // Preserve the trace's eight scans between samples.
            if (tx == 16) reply[^5] = 2; // Index outside the two-item group, with valid CRC.
            Stamp(reply);
        }
        link.Receive(reply);
    });
    using var client = new Connection();
    Check(await client.OpenAsync(wire, token) is { WatchGroups: 2, WatchItems: 4 }, "Incorrect watch limits.");
    await client.StatusAsync(token);
    var all = await client.BrowseAsync(token).ToArrayAsync(token);
    await client.ResolveAsync("Old.Name", all[1], token);
    await client.ResolveAsync("global.setpoint", null, token);
    await client.ReadAsync([all[0]], token);

    var before = client.Metrics;
    await RejectAsync<InvalidOperationException>(() => client.ChangesAsync(0, token));
    await RejectAsync<ArgumentOutOfRangeException>(() => client.WatchAsync(2, [], token));
    await RejectAsync<ArgumentException>(() => client.WatchAsync(0, [new(tags[0])], token)); // Previous session
    await RejectAsync<ArgumentException>(() => client.WatchAsync(0, [new(all[0]), new(all[0])], token));
    await RejectAsync<ArgumentException>(() => client.WatchAsync(0, [new(all[0], 0.5)], token));
    foreach (var band in new[] { 0, -1, double.NaN, double.MaxValue, double.Epsilon })
        await RejectAsync<ArgumentException>(() => client.WatchAsync(0, [new(all[2], band)], token));
    Check(client.Metrics == before, "Invalid watch input affected communication counters.");

    WatchItem[] items = [new(all[0]), new(all[2], 0.5)];
    var initial = await client.WatchAsync(0, items, token);
    Check(initial is { Scan: 148, Changes: null, Samples: [{ Value: true }, { Value: 20f }] }, "Invalid snapshot.");
    items[0] = new(all[1]);
    initial.Samples[0] = new(all[1], false);
    var empty = await client.ChangesAsync(0, token);
    Check(empty is { Scan: 156, Changes: [], Samples: [{ Tag.Slot: 2, Value: true }, { Value: 20f }] } &&
        empty.SentAt > initial.SentAt, "Empty poll did not refresh the original group.");
    var delta = await client.ChangesAsync(0, token);
    Check(delta is { Scan: 164, IsStale: true, Changes: [{ Tag.Slot: 8, Value: 20.5f }] } &&
        client.Metrics is { Timeouts: 1, Retries: 1 }, "Lost CHANGES must replay with its original freshness.");
    delta.Samples[1] = delta.Changes![0] = new(all[2], 99f);
    await RejectAsync<InvalidDataException>(() => client.WatchAsync(0, [new(all[1]), new(all[2])], token));
    Check((await client.ChangesAsync(0, token)) is
        { Changes: [], Samples: [{ Tag.Slot: 2, Value: true }, { Tag.Slot: 8, Value: 20.5f }] },
        "Failed replacement or caller mutation corrupted the baseline.");
    await client.ReadAsync([all[1], all[2]], token);
    Check((await client.ChangesAsync(0, token)) is
        { Scan: 196, Changes: [{ Tag.Slot: 8, Value: null }], Samples: [{ Value: true }, { Value: null }] },
        "Bad quality was not propagated.");
    Check((await client.WatchAsync(0, [], token)).Samples is [], "Clear returned samples.");
    await RejectAsync<InvalidOperationException>(() => client.ChangesAsync(0, token));
    await client.WatchAsync(0, [new(all[0]), new(all[2], 0.5)], token);
    await RejectAsync<InvalidDataException>(() => client.ChangesAsync(0, token));
    await RejectAsync<InvalidOperationException>(() => client.StatusAsync(token));
    wire.CheckBytes(client.Metrics);
    Console.WriteLine("PASS RBP WATCH and CHANGES vectors, replay, isolated baselines, quality and byte accounting");
}

byte[] Handshake(byte[] request)
{
    var hello = frames["identify reply"].ToArray();
    request.AsSpan(20, 8).CopyTo(hello.AsSpan(20));
    return Stamp(hello);
}

static async Task RejectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
}

static byte[] Stamp(byte[] frame)
{
    BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(^2), Crc(frame.AsSpan(..^2)));
    return frame;
}

static ushort Crc(ReadOnlySpan<byte> bytes)
{
    int crc = 0xffff;
    foreach (var b in bytes)
    {
        crc ^= b << 8;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0);
    }
    return (ushort)crc;
}

sealed class ScriptedSerial(Action<ScriptedSerial, byte[]> respond) : Stream
{
    private readonly Queue<byte[]?> _chunks = new();
    private long _sent, _received;
    public bool PortClosed { get; set; }
    public void Receive(byte[]? chunk) => _chunks.Enqueue(chunk);

    public void CheckBytes(Metrics metrics)
    {
        if (_sent != metrics.BytesSent || _received != metrics.BytesReceived)
            throw new Exception($"Expected {_sent}/{_received} serial bytes, got {metrics.BytesSent}/{metrics.BytesReceived}.");
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        respond(this, buffer.ToArray());
        _sent += buffer.Length;
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (PortClosed) throw new InvalidOperationException("The port is closed.");
        var chunk = _chunks.Dequeue();
        if (chunk == null)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new Exception("Unexpected wakeup.");
        }
        chunk.CopyTo(buffer);
        _received += chunk.Length;
        return chunk.Length;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Length => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
