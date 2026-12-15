using System.Formats.Cbor;
using LadderEditor.Core;
using static LadderEditor.MegaRbpTests.Program;
using static LadderEditor.MegaRbpTests.SerialCases;

namespace LadderEditor.MegaRbpTests;

// Advance two copies of the same generated firmware in lockstep. Measure complete
// serial frames in both directions, including WATCH setup, after common discovery.
internal static class TrafficComparison
{
    internal static string Sketch()
    {
        var project = ProjectFile.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "traffic.json")));
        var target = BuildCenter.AddTarget(project, "Watch test", BuildSystem.NativeCode, BuildCenter.Mega2560Pro);
        BuildCenter.Activate(project, target.Id);
        project.GlobalTags.Add(new Tag { Name = "Readings", Type = new(Catalog.Dint, 56) });
        var build = BuildCenter.PrepareNativeBuild(project, target);
        Check(build.Watches.Count == 64 && build.MappedPins == 0, "Expected 64 unconnected values.");
        return build.SketchSource;
    }

    internal static void Run(string executable, int polls)
    {
        using var reads = new SerialHarness(executable);
        using var watches = new SerialHarness(executable);
        var hello = Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E");
        var regularId = Session(reads.Exchange(hello));
        var watchId = Session(watches.Exchange(hello));
        var values = new ReadOnlyMemory<byte>[64];
        int readBytes = 0, watchBytes = 0, changed = 0, empty = 0;
        for (int tx = 1; tx <= polls; tx++)
        {
            int group = (tx - 1) % 4;
            // Group 0 contains the running traffic lights. Vary one DINT in each
            // other group every second sweep and hold the remaining readings steady.
            if (group > 0 && (tx - 1) / 4 % 2 == 0)
            {
                reads.SetScalar(group * 16 + 5, (uint)tx);
                watches.SetScalar(group * 16 + 5, (uint)tx);
            }
            int service = tx <= 4 ? 7 : 8;
            var full = Poll(reads, regularId, tx, group, 5, ref readBytes);
            var delta = Poll(watches, watchId, tx, group, service, ref watchBytes);
            Check(full.ReadUInt32() == delta.ReadUInt32(), "The two workloads diverged.");
            Check(full.ReadStartArray() == 16, "Incomplete reference read.");
            int count = delta.ReadStartArray() ?? -1;
            Check(service == 7 ? count == 16 : count is >= 0 and <= 16, "Unexpected group length.");
            if (count == 0) empty++;
            if (service == 8) changed += count;
            int prior = -1;
            for (int i = 0; i < count; i++)
            {
                Check(delta.ReadStartArray() == (service == 7 ? 2 : 3), "Invalid watch sample.");
                int index = service == 7 ? i : delta.ReadInt32();
                Check(index > prior && index < 16 && delta.ReadInt32() == 0, "Invalid change index or quality.");
                prior = index;
                values[group * 16 + index] = delta.ReadEncodedValue();
                delta.ReadEndArray();
            }
            for (int i = 0; i < 16; i++)
            {
                Check(full.ReadStartArray() == 2 && full.ReadInt32() == 0 &&
                    full.ReadEncodedValue().Span.SequenceEqual(values[group * 16 + i].Span),
                    $"Reconstructed group {group} differs from READ at poll {tx}, index {i}.");
                full.ReadEndArray();
            }
            Finish(full);
            Finish(delta);
        }

        Check(empty > 0 && changed > 100 && watchBytes < readBytes, "Expected savings for sparse changes.");
        Console.WriteLine($"PASS 64 tags, {polls} polls, {changed} changes, {empty} empty replies. " +
            $"READ {readBytes} bytes, WATCH + CHANGES {watchBytes} bytes, {1.0 - (double)watchBytes / readBytes:P1} saved.");
    }

    private static CborReader Poll(SerialHarness serial, byte[] id, int tx, int group, int service, ref int bytes)
    {
        var writer = new CborWriter();
        writer.WriteStartArray(4);
        writer.WriteByteString(id);
        writer.WriteInt32(tx);
        writer.WriteInt32(service);
        if (service != 5)
        {
            writer.WriteStartArray(service == 7 ? 2 : 1);
            writer.WriteInt32(group);
        }
        if (service != 8)
        {
            writer.WriteStartArray(16);
            for (int slot = group * 16; slot < group * 16 + 16; slot++)
            {
                if (service == 7) writer.WriteStartArray(2);
                writer.WriteInt32(slot);
                if (service == 7)
                {
                    writer.WriteNull();
                    writer.WriteEndArray();
                }
            }
            writer.WriteEndArray();
        }
        if (service != 5) writer.WriteEndArray();
        writer.WriteEndArray();
        var request = WithCrc([0x52, 0x42, 1, 0, 0, checked((byte)writer.BytesWritten), .. writer.Encode()]);
        var reply = serial.Exchange(request, elapsed: 200);
        bytes += request.Length + reply.Length;
        var r = new CborReader(Payload(reply).ToArray());
        Check(r.ReadStartArray() == 4 && r.ReadByteString().SequenceEqual(id) && r.ReadInt32() == tx &&
            r.ReadInt32() == 0 && r.ReadStartArray() == 3 && r.ReadInt32() == 1, $"Unexpected service {service} reply.");
        return r;
    }

    private static void Finish(CborReader reader)
    {
        reader.ReadEndArray();
        reader.ReadEndArray();
        reader.ReadEndArray();
        Check(reader.BytesRemaining == 0, "Trailing reply data.");
    }
}
