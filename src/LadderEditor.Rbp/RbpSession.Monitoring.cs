using System.Formats.Cbor;
using LadderEditor.Core;

namespace LadderEditor.Rbp;

internal sealed partial class RbpSession
{
    private sealed record WatchGroup(PublishedTag[] Tags, double[] Deadbands, LiveScalar?[] Reported);
    private readonly record struct WatchUpdate(int Index, WatchGroup? Group);
    private readonly WatchGroup?[] _groups = new WatchGroup?[RbpServer.WatchGroups];

    private byte[] Watch(CborReader reader, uint tx, SimulatorPublication p, CborWriter w, out WatchUpdate? update)
    {
        update = null;
        Require(reader.ReadStartArray() == 2);
        var index = reader.ReadUInt32();
        int count = reader.ReadStartArray() ?? throw new InvalidDataException("Indefinite watch list.");

        // An all-changed reply bounds the initial snapshot too. Allow uint32 tx/scan, a uint16
        // array length and [uint16 position, quality, 64-bit scalar] for every published type.
        const int envelope = 1 + 9 + 5 + 1 + 1 + 1 + 5 + 3;
        const int change = 1 + 3 + 1 + 9;
        if (count > RbpServer.WatchItems || count > (RbpServer.MaxReply - envelope) / change)
            return Error(_id, tx, Result.Limit);

        var items = new (ushort Slot, CborReaderState Width, double Deadband)[count];
        for (int i = 0; i < count; ++i)
        {
            Require(reader.ReadStartArray() == 2);
            var slot = checked((ushort)reader.ReadUInt32());
            var width = reader.PeekState();
            double deadband = 0;
            switch (width)
            {
                case CborReaderState.Null: reader.ReadNull(); break;
                case CborReaderState.SinglePrecisionFloat: deadband = reader.ReadSingle(); break;
                case CborReaderState.DoublePrecisionFloat: deadband = reader.ReadDouble(); break;
                default: throw new InvalidDataException("Invalid watch deadband.");
            }
            reader.ReadEndArray();
            items[i] = (slot, width, deadband);
        }
        reader.ReadEndArray();
        End(reader);
        if (p.ProjectId is null) return Error(_id, tx, Result.NoProject);
        if (index >= _groups.Length) return Error(_id, tx, Result.Limit);

        var tags = new PublishedTag[count];
        var deadbands = new double[count];
        var seen = new HashSet<ushort>();
        for (int i = 0; i < count; ++i)
        {
            var (slot, width, deadband) = items[i];
            if (!seen.Add(slot)) return Error(_id, tx, Result.BadRequest, i);
            if (slot >= p.Tags.Count) return Error(_id, tx, Result.NotFound, i);
            tags[i] = p.Tags[slot];
            if (width == CborReaderState.Null) continue;
            if (tags[i].Type != (width == CborReaderState.SinglePrecisionFloat ? 2 : 10))
                return Error(_id, tx, Result.Type, i);
            if (!double.IsFinite(deadband) || deadband <= 0) return Error(_id, tx, Result.Range, i);
            deadbands[i] = deadband;
        }

        if (p.Read(tags, out var values) is not { } status) return Error(_id, tx, Result.SessionLost);
        var reply = Snapshot(w, status, values);
        update = new((int)index, count == 0 ? null : new WatchGroup(tags, deadbands, values));
        return reply;
    }

    private byte[] Changes(CborReader reader, uint tx, SimulatorPublication p, CborWriter w, out WatchUpdate? update)
    {
        update = null;
        Require(reader.ReadStartArray() == 1);
        var index = reader.ReadUInt32();
        End(reader);
        if (p.ProjectId is null) return Error(_id, tx, Result.NoProject);
        if (index >= _groups.Length) return Error(_id, tx, Result.Limit);
        if (_groups[index] is not { } group) return Error(_id, tx, Result.NoGroup);
        if (p.Read(group.Tags, out var values) is not { } status) return Error(_id, tx, Result.SessionLost);

        // Do not advance a suppressed sample's baseline. Stage the new group until the complete
        // reply is cached, so retries replay the original delta without sampling again.
        Span<int> changed = stackalloc int[RbpServer.WatchItems];
        int count = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            if (SampleChanged(group.Reported[i], values[i], group.Deadbands[i])) changed[count++] = i;
            else values[i] = group.Reported[i];
        }
        w.WriteStartArray(3);
        ModeAndScan(w, status);
        w.WriteStartArray(count);
        foreach (int i in changed[..count]) WriteSample(w, values[i], i);
        w.WriteEndArray();
        w.WriteEndArray();
        var reply = Finish(w);
        if (count > 0) update = new((int)index, group with { Reported = values });
        return reply;
    }

    internal static bool SampleChanged(LiveScalar? previous, LiveScalar? current, double deadband)
    {
        if (previous is not { } a || current is not { } b) return previous.HasValue != current.HasValue;
        if (a.Kind != ValueKind.Real) return a != b;
        // Compare even REAL values in binary64. Positive and negative zero are equivalent.
        return deadband == 0 ? a.Double != b.Double : Math.Abs(a.Double - b.Double) >= deadband;
    }
}
