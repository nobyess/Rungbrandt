using System.Formats.Cbor;
using Rbp.Client;
using static LadderEditor.MegaRbpTests.Program;
using static LadderEditor.MegaRbpTests.SerialCases;

namespace LadderEditor.MegaRbpTests;

internal static class WatchCases
{
    internal static void CheckWire(string executable)
    {
        using var serial = new SerialHarness(executable);
        var hello = Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E");
        var session = Session(serial.Exchange(hello));
        uint tx = 0, scan = 0;
        byte[] sent = [], received = [];

        // Group positions deliberately disagree with slot order. The amber and green
        // lamps change between scans while Gain crosses its threshold in two steps.
        byte[] lamps = [0x82, 0, 0x83, 0x82, 1, 0xf6, 0x82, 9, 0xfa, 0x3f, 0, 0, 0, 0x82, 0, 0xf6];
        Snapshot(7, lamps, "838200F48200FABFA000008200F5");
        Gain(-1f);
        Retry(200);
        Delta("80");
        Gain(-0.75f);
        Delta("83830000F5830100FABF400000830200F4", 4000);
        // Lose a CHANGES reply. The retry must still describe amber even though
        // the live scan has advanced to red. Then just amber changes to false.
        Retry(2000);
        Delta("81830000F4");

        // Failed replacements and ordinary reads must leave the baseline intact.
        Gain(-0.25f);
        Snapshot(5, [0x81, 9], "818200FABE800000");
        Reject(7, [0x82, 4, 0x80], 10);
        Reject(8, [0x81, 4], 10);
        Reject(7, [0x82, 0, 0x91, .. Enumerable.Range(0, 17).SelectMany(i => new byte[] { 0x82, (byte)i, 0xf6 })], 10);
        Reject(7, [0x82, 0, 0x82, 0x82, 0, 0xf6, 0x82, 0, 0xf6], 2, 1);
        Reject(7, [0x82, 0, 0x82, 0x82, 0, 0xf6, 0x82, 24, 34, 0xf6], 6, 1);
        Reject(7, [0x82, 0, 0x80, 0], 2);
        Reject(8, [0x81, 0, 0], 2);
        Reject(7, [0x82, 0, 0x81, 0x82, 0, 0xfa, 0x3f, 0, 0, 0], 8, 0); // BOOL
        Reject(7, [0x82, 0, 0x81, 0x82, 8, 0xfa, 0x3f, 0, 0, 0], 8, 0); // DINT
        Reject(7, [0x82, 0, 0x81, 0x82, 9, 0xfb, 0x3f, 0xf0, 0, 0, 0, 0, 0, 0], 8, 0);
        Reject(7, [0x82, 0, 0x81, 0x82, 9, 0xf9, 0x3c, 0], 2); // Half
        Reject(7, [0x82, 0, 0x81, 0x82, 9, 0xfa, 0x3f, 0], 2); // Truncated REAL
        foreach (var value in new[] { 0f, -0f, -1f, float.NaN, float.PositiveInfinity })
            Reject(7, [0x82, 0, 0x81, 0x82, 9, 0xfa, .. Bits(value)], 9, 0);
        Delta("81830100FABE800000");
        Snapshot(7, [0x82, 0, 0x80], "80");
        Reject(8, [0x81, 0], 12);

        // These differences both round to 1 in binary32. Only the latter
        // rounds to 1 in binary64, which is the protocol's comparison width.
        Gain(1);
        Snapshot(7, [0x82, 0, 0x81, 0x82, 9, 0xfa, .. Bits(1)], "818200FA3F800000");
        Gain(MathF.ScaleB(1, -26));
        Delta("80");
        Gain(MathF.ScaleB(1, -54)); // Halfway to the binary64 value below 1
        Delta("81830000FA24800000");

        // Unfiltered REAL treats both signs of zero as equal. A change to the
        // smallest nonzero binary32 value must still be visible.
        Gain(0);
        Snapshot(7, [0x82, 0, 0x81, 0x82, 9, 0xf6], "818200FA00000000");
        Gain(-0f);
        Delta("80");
        Gain(float.Epsilon);
        Delta("81830000FA00000001");

        // A second handshake during an active watch must drop all its state.
        var next = hello[..^2];
        next[^1] ^= 1;
        session = Session(serial.Exchange(WithCrc(next)));
        tx = 0;
        Reject(8, [0x81, 0], 12);
        Snapshot(7, [0x82, 0, 0x81, 0x82, 8, 0xf6], "8182003A7FFFFFFF");
        serial.Exchange([], elapsed: 30001);
        Reject(8, [0x81, 0], 3);
        session = Session(serial.Exchange(hello));
        tx = 0;
        Reject(8, [0x81, 0], 12);

        void Gain(float value) => serial.SetScalar(9, BitConverter.SingleToUInt32Bits(value));

        static byte[] Bits(float value)
        {
            var bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(bytes, value);
            return bytes;
        }

        void Retry(int elapsed) => Check(serial.Exchange(sent, elapsed).SequenceEqual(received),
            $"Retry of tx {tx} lost the cached response.");

        void Delta(string expected, int elapsed = 200) => Snapshot(8, [0x81, 0], expected, elapsed);

        void Snapshot(byte service, byte[] args, string expected, int elapsed = 200)
        {
            var data = Send(service, args, 0, elapsed);
            Check(data.ReadStartArray() == 3 && data.ReadInt32() == 1, $"Invalid snapshot at tx {tx}.");
            var current = data.ReadUInt32();
            var items = Convert.ToHexString(data.ReadEncodedValue().Span);
            data.ReadEndArray();
            Check(current > scan && items == expected && data.BytesRemaining == 0,
                $"Expected {expected} at tx {tx}, got {items} at scan {current} after {scan}.");
            scan = current;
        }

        void Reject(byte service, byte[] args, int result, byte detail = 0xf6)
        {
            var data = Send(service, args, result, 0);
            Check(data.ReadEncodedValue().Span.SequenceEqual<byte>([detail]) && data.BytesRemaining == 0,
                $"Incorrect error detail at tx {tx}.");
        }

        CborReader Send(byte service, byte[] args, int result, int elapsed)
        {
            var id = new CborWriter();
            id.WriteUInt32(++tx);
            byte[] body = [0x84, 0x48, .. session, .. id.Encode(), service, .. args];
            sent = WithCrc([0x52, 0x42, 1, 0, 0, (byte)body.Length, .. body]);
            received = serial.Exchange(sent, elapsed);
            var reply = new CborReader(Payload(received).ToArray());
            Check(reply.ReadStartArray() == 4 && reply.ReadByteString().SequenceEqual(session) &&
                reply.ReadUInt32() == tx && reply.ReadInt32() == result, $"Unexpected tx {tx} reply {Convert.ToHexString(received)}.");
            var data = reply.ReadEncodedValue();
            reply.ReadEndArray();
            Check(reply.BytesRemaining == 0, $"Found trailing bytes at tx {tx}.");
            return new CborReader(data);
        }
    }

    internal static async Task CheckClient(Connection client, SerialHarness serial, Tag[] tags, CancellationToken token)
    {
        // Fill all four groups in reverse order across the CBOR slot width boundary.
        // Make all 16 DINTs change at once and require the widest integer encoding.
        var items = tags[^16..].Reverse().Select(tag => new WatchItem(tag)).ToArray();
        for (int i = 0; i < 4; i++)
        {
            var snapshot = await client.WatchAsync(i, items, token);
            Check(snapshot.Changes == null && snapshot.Samples.Length == items.Length &&
                snapshot.Samples.All(s => s.Value is 0), "Missing initial group snapshot.");
        }
        foreach (var item in items) serial.SetScalar(item.Tag.Slot, (uint)(int.MaxValue - item.Tag.Slot));
        for (int i = 3; i >= 0; i--)
        {
            var delta = await client.ChangesAsync(i, token);
            Check(delta.Changes is { Length: 16 } && delta.Samples.SequenceEqual(delta.Changes) &&
                delta.Samples.Zip(items).All(p => p.First.Tag == p.Second.Tag &&
                    p.First.Value is int n && n == int.MaxValue - p.Second.Tag.Slot), "Full group changes lost data.");
        }
        var unchanged = await client.ChangesAsync(0, token);
        Check(unchanged.Changes is [] && unchanged.Samples.Length == items.Length, "Empty delta discarded the samples.");

        // Replace just one group and exercise Good -> Bad -> Bad -> Good. Recovery
        // must be visible even though the final value lies inside the deadband.
        await client.WatchAsync(1, [new(tags[9], 0.5)], token);
        serial.SetScalar(9, BitConverter.SingleToUInt32Bits(float.NaN));
        Check((await client.ChangesAsync(1, token)).Changes is [{ Value: null }], "Missing Bad quality.");
        serial.SetScalar(9, BitConverter.SingleToUInt32Bits(float.PositiveInfinity));
        Check((await client.ChangesAsync(1, token)) is { Changes: [], Samples: [{ Value: null }] },
            "Repeated Bad sample should stay Bad without another notification.");
        serial.SetScalar(9, BitConverter.SingleToUInt32Bits(-1f));
        Check((await client.ChangesAsync(1, token)).Changes is [{ Value: -1f }], "Missing Good recovery.");
        var cleared = await client.WatchAsync(1, [], token);
        Check(cleared.Samples.Length == 0 && (await client.ChangesAsync(0, token)).Changes is [],
            "Clearing one watch group disturbed another.");
    }
}
