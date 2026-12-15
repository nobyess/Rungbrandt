using System.Formats.Cbor;
using Rbp.Client;

internal static partial class EngineeringTests
{
    private static async Task CheckArchives(Func<byte[], ushort, byte[]> hello,
        Func<byte[], byte[], byte, byte[]> reply, Func<byte[], byte[]> stamp, ushort services, int chunk)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        byte[] content = Enumerable.Range(0, 395).Select(i => (byte)i).ToArray();
        ScriptedSerial Usb(string fault = "") => new((wire, request) =>
        {
            if (request[17] == 1)
            {
                var response = hello(request, fault == "read only" ? (ushort)(services & ~0x3800) : services);
                if (fault == "small reply") response[70] = 220;
                wire.Receive(stamp(response));
                return;
            }
            if (request[17] == 10)
            {
                wire.Receive(reply(request, [0x81, 0x58, 32, .. Build], 0));
                return;
            }
            Check(request[17] == 15, "Unexpected command during project upload.");
            var args = new CborReader(request.AsMemory(18, request.Length - 20), CborConformanceMode.Canonical);
            Check(args.ReadStartArray() == 1, "READ_PROJECT arguments must contain only offset.");
            int offset = args.ReadInt32();
            args.ReadEndArray();
            Check(args.BytesRemaining == 0 && offset < content.Length && offset % chunk == 0, "Unexpected archive offset.");
            var w = new CborWriter(CborConformanceMode.Canonical);
            w.WriteStartArray(3);
            w.WriteUInt32(fault switch
            {
                "zero" => 0,
                "oversize" => uint.MaxValue,
                "changed" when offset > 0 => 396,
                _ => (uint)content.Length
            });
            w.WriteInt32(fault == "offset" ? offset + 1 : offset);
            var count = Math.Min(chunk, content.Length - offset);
            if (fault == "short" || fault == "tail" && offset + count == content.Length) --count;
            if (fault == "long") ++count;
            w.WriteByteString(content.AsSpan(offset, count));
            w.WriteEndArray();
            var data = w.Encode();
            if (fault == "extra") data = [.. data, 0];
            var frame = reply(request, data, 0);
            if (fault == "lost" && offset == chunk) frame = reply(request, [0xf6], 3);
            wire.Receive(frame);
        });

        using (var c = new Connection())
        {
            await c.OpenAsync(Usb(), token);
            Check(c.SupportsProjectUpload && await c.ReadBuildIdAsync(token) == BuildId, "Missing recovery identity.");
            await Reject<ArgumentOutOfRangeException>(() => c.ReadProjectArchiveAsync(0, token));
            await Reject<OperationCanceledException>(() => c.ReadProjectArchiveAsync(512, new(true)));
            Check(c.Metrics.Requests == 2, "Sent an invalid or canceled archive request.");
            Check((await c.ReadProjectArchiveAsync(content.Length, token)).SequenceEqual(content), "Archive changed across chunks.");
            await Reject<InvalidOperationException>(() => c.ReadEngineeringAsync(Slots, token));
            await Reject<InvalidOperationException>(() => c.SetModeAsync(false, token));
            Check(c.Metrics.Requests == 2 + (content.Length + chunk - 1) / chunk, "Unexpected archive request count.");
        }
        using (var c = new Connection())
        {
            await c.OpenAsync(Usb("read only"), token);
            Check(c.SupportsProjectUpload && !c.SupportsModeControl && !c.SupportsEngineeringWrites,
                "Read-only boot fallback should retain archive access.");
            Check((await c.ReadProjectArchiveAsync(content.Length, token)).SequenceEqual(content), "Read-only archive changed.");
        }
        foreach (var fault in new[] { "zero", "oversize", "changed", "offset", "short", "long", "tail", "extra", "limit", "lost" })
        {
            using var c = new Connection();
            await c.OpenAsync(Usb(fault), token);
            if (fault == "lost") await Reject<IOException>(() => c.ReadProjectArchiveAsync(512, token));
            else await Reject<InvalidDataException>(() => c.ReadProjectArchiveAsync(fault == "limit" ? 394 : 512, token));
            await Reject<InvalidOperationException>(() => c.ReadBuildIdAsync(token));
        }
        using (var c = new Connection())
        {
            await c.OpenAsync(Usb("small reply"), token);
            Check(!c.SupportsProjectUpload, "Unexpected reply limit enabled an oversized transfer.");
            await Reject<InvalidDataException>(() => c.ReadProjectArchiveAsync(512, token));
            Check(c.Metrics.Requests == 1, "Attempted an oversized transfer.");
        }
        Console.WriteLine($"PASS {chunk}-byte archive recovery, denied commands, offsets, exact lengths, limits, cancellation and session loss");
    }
}
