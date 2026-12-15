using System.Buffers.Binary;
using System.Formats.Cbor;

namespace Rbp.Client;

public sealed partial class Connection
{
    // Never retain a caller-owned array. Even an unchanged sample must come from this session.
    private readonly Dictionary<int, Sample[]> _baselines = [];

    // WATCH with null deadbands: allow 5 bytes per slot and a full-width transaction.
    // A worst-case CHANGES item has a 3-byte index, a quality byte and a 9-byte value.
    public int WatchBatch => _peer == null ? 0 : Math.Min(_peer.WatchItems,
        Math.Min((_maxRequest - 22) / 5, (_maxReply - 26) / 14));

    /// <summary>Replace one session-local group and return its full snapshot. An empty array clears it.</summary>
    public async Task<ReadBatch> WatchAsync(int group, WatchItem[] items, CancellationToken token)
    {
        ValidateGroup(group);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length > _peer!.WatchItems || items.Length > _maxRequest / 3)
            throw new ArgumentException("Too many items for one watch group.", nameof(items));
        var copy = items.ToArray();
        var tags = copy.Select(item => item?.Tag ?? throw new ArgumentException("Missing watch tag.", nameof(items))).ToArray();
        ValidateSelection(tags);
        foreach (var item in copy)
        {
            if (item.Deadband is not double value) continue;
            bool valid = item.Tag.Type switch
            {
                Scalar.REAL => (float)value > 0 && float.IsFinite((float)value),
                Scalar.LREAL => value > 0 && double.IsFinite(value),
                _ => false
            };
            if (!valid)
                throw new ArgumentException("Deadbands must be finite, positive and fit the REAL or LREAL tag.", nameof(items));
        }

        var result = await RequestAsync(7, 2, w =>
        {
            w.WriteInt32(group);
            w.WriteStartArray(copy.Length);
            foreach (var item in copy)
            {
                w.WriteStartArray(2);
                w.WriteUInt32(item.Tag.Slot);
                WriteDeadband(w, item);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }, r => Snapshot(r, tags), token).ConfigureAwait(false);

        if (tags.Length == 0) _baselines.Remove(group);
        else _baselines[group] = result.Samples.ToArray();
        return result;
    }

    /// <summary>Poll a group. Samples includes unchanged values. Changes contains just this reply's updates.</summary>
    public async Task<ReadBatch> ChangesAsync(int group, CancellationToken token)
    {
        ValidateGroup(group);
        if (!_baselines.TryGetValue(group, out var baseline))
            throw new InvalidOperationException("Watch this group on the current connection first.");

        var result = await RequestAsync(8, 1, w => w.WriteInt32(group), r =>
        {
            Begin(r, 3);
            var mode = Mode(r);
            var scan = r.ReadUInt32();
            int count = r.ReadStartArray() ?? -1;
            Check(count >= 0 && count <= baseline.Length);
            var samples = baseline.ToArray();
            var changes = new Sample[count];
            int previous = -1;
            for (int i = 0; i < count; i++)
            {
                Begin(r, 3);
                int index = UInt16(r);
                Check(index > previous && index < baseline.Length);
                previous = index;
                changes[i] = samples[index] = ReadSample(r, baseline[index].Tag);
                r.ReadEndArray();
            }
            r.ReadEndArray();
            r.ReadEndArray();
            return new ReadBatch(mode, scan, samples, _sentAt, 3L * _pollAtSend) { Changes = changes };
        }, token).ConfigureAwait(false);

        // Apply a delta only after verifying the entire reply, including the envelope.
        if (result.Changes!.Length > 0) _baselines[group] = result.Samples.ToArray();
        return result;
    }

    private void ValidateGroup(int group)
    {
        if (_peer == null) throw new InvalidOperationException("Open a connection first.");
        if (_peer.WatchGroups == 0) throw new NotSupportedException("This controller only supports ordinary reads.");
        if (group < 0 || group >= _peer.WatchGroups) throw new ArgumentOutOfRangeException(nameof(group));
    }

    private static void WriteDeadband(CborWriter w, WatchItem item)
    {
        if (item.Deadband is not double value)
        {
            w.WriteNull();
            return;
        }

        // CborWriter can shorten exact values to half precision. RBP requires the tag's width.
        Span<byte> bytes = stackalloc byte[9];
        if (item.Tag.Type == Scalar.REAL)
        {
            bytes[0] = 0xfa;
            BinaryPrimitives.WriteSingleBigEndian(bytes[1..], (float)value);
            w.WriteEncodedValue(bytes[..5]);
        }
        else
        {
            bytes[0] = 0xfb;
            BinaryPrimitives.WriteDoubleBigEndian(bytes[1..], value);
            w.WriteEncodedValue(bytes);
        }
    }
}
