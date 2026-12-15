using System.Formats.Cbor;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Rbp.Client;

/// <summary>One RBP session. Await each operation before starting the next.
/// Only verified USB and paired TLS engineering sessions can send commands.</summary>
public sealed partial class Connection : IDisposable
{
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(8);
    private byte[] _session = new byte[8];
    private uint _tx;
    private int _maxRequest = 64, _maxReply = 128;
    private ushort _services;
    private Peer? _peer;
    private readonly Dictionary<ushort, Tag> _slots = [];
    private readonly HashSet<string> _keys = [];
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    private async Task<Peer> IdentifyAsync(CancellationToken token)
    {
        var peer = await RequestAsync(1, 1, w => w.WriteByteString(_nonce), r =>
        {
            // The transport already checked the first field (the nonce) to reject late replies.
            var device = Identity(r);
            var project = Identity(r);
            var catalog = Identity(r);
            _services = UInt16(r);
            Begin(r, 9);
            _maxRequest = UInt16(r);
            _maxReply = UInt16(r);
            int reads = UInt16(r), writes = UInt16(r), groups = UInt16(r), items = UInt16(r);
            int poll = UInt16(r), idle = UInt16(r), clients = UInt16(r);
            r.ReadEndArray();
            r.ReadEndArray();
            Check((project == null) == (catalog == null) && (_services & 0x13) == 0x13 &&
                (_services & 0x0C) is 0 or 0x0C && ((_services & 0x20) != 0) == (writes > 0) &&
                ((_services & 0xC0) == 0 && groups == 0 && items == 0 ||
                 (_services & 0xC0) == 0xC0 && groups is > 0 and <= 255 && items > 0) &&
                _maxRequest is >= 64 and <= 4096 && _maxReply is >= 128 and <= 4096 &&
                reads > 0 && poll is > 0 and <= 30000 && idle >= 5000 && idle > poll * 2 && clients is > 0 and <= 255);
            // Budget 3 bytes per slot and 11 bytes per Good sample, including 64-bit values.
            var batch = Math.Min(reads, Math.Min((_maxRequest - 19) / 3, (_maxReply - 25) / 11));
            _pollMs = poll;
            _maxPollMs = Math.Min(poll * 4, (idle - 1) / 2);
            return new Peer(device, project, catalog, batch, poll, _services)
            {
                WatchGroups = groups, WatchItems = items
            };
        }, token).ConfigureAwait(false);
        return _peer = peer;
    }

    public Task<ControllerStatus> StatusAsync(CancellationToken token) => RequestAsync(2, 0, null, r =>
    {
        Begin(r, 4);
        var status = new ControllerStatus(Mode(r), r.ReadUInt32(), r.ReadUInt32(), ReadNull(r) ? null : UInt16(r));
        Check((status.Mode == "Fault") == status.Fault.HasValue);
        r.ReadEndArray();
        return status;
    }, token);

    public Task<Diagnostics> DiagnosticsAsync(CancellationToken token) => RequestAsync(9, 0, null, r =>
    {
        Begin(r, 9);
        uint? Optional() => ReadNull(r) ? null : r.ReadUInt32();
        var result = new Diagnostics(r.ReadUInt32(), Optional(), Optional(), Optional(), Optional(),
            Optional(), Optional(), Optional(), Optional());
        r.ReadEndArray();
        return result;
    }, token);

    public async IAsyncEnumerable<Tag> BrowseAsync([EnumeratorCancellation] CancellationToken token)
    {
        const int limit = 64;
        ushort? after = null;
        while (true)
        {
            var page = await RequestAsync(3, 2, w =>
            {
                if (after.HasValue) w.WriteUInt32(after.Value);
                else w.WriteNull();
                w.WriteInt32(limit);
            }, r =>
            {
                Begin(r, 2);
                var more = r.ReadBoolean();
                var size = r.ReadStartArray() ?? -1;
                Check(size >= (more ? 1 : 0) && size <= limit);
                var entries = new Tag[size];
                for (var i = 0; i < size; i++)
                {
                    entries[i] = Entry(r);
                    Check(after is null || entries[i].Slot > after);
                    after = entries[i].Slot;
                }
                r.ReadEndArray();
                r.ReadEndArray();
                return (more, entries);
            }, token).ConfigureAwait(false);
            foreach (var tag in page.entries) yield return Bind(tag);
            if (!page.more) yield break;
        }
    }

    /// <summary>Resolve by name initially, or by the saved key only after checking device and project.</summary>
    public async Task<Tag> ResolveAsync(string path, Tag? saved, CancellationToken token)
    {
        if (saved is null && Encoding.UTF8.GetByteCount(path) + 19 > _maxRequest)
        {
            await foreach (var tag in BrowseAsync(token).ConfigureAwait(false))
                if (tag.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return tag;
            throw new InvalidDataException($"Tag '{path}' was not found.");
        }
        var result = await RequestAsync(4, 1, w =>
        {
            if (saved == null) w.WriteTextString(path);
            else w.WriteByteString(Convert.FromHexString(saved.Key));
        }, Entry, token).ConfigureAwait(false);
        if (saved == null ? !result.Path.Equals(path, StringComparison.OrdinalIgnoreCase) :
            result.Key != saved.Key || result.Type != saved.Type)
            throw new InvalidDataException($"Binding changed for '{path}'. Select the tag again.");
        return Bind(result);
    }

    private Tag Bind(Tag entry)
    {
        if (_slots.TryGetValue(entry.Slot, out var existing))
        {
            Check(existing == entry);
            return existing;
        }
        Check(_keys.Add(entry.Key) && _paths.Add(entry.Path));
        _slots.Add(entry.Slot, entry);
        return entry;
    }

    /// <summary>Read one coherent batch. Only tags discovered on this exact connection are accepted.</summary>
    public Task<ReadBatch> ReadAsync(Tag[] tags, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (_peer is null) throw new InvalidOperationException("Open a connection first.");
        if (tags.Length == 0 || tags.Length > _peer.Batch)
            throw new ArgumentException($"Choose 1 to {_peer.Batch} distinct tags.", nameof(tags));
        var selection = tags.ToArray();
        ValidateSelection(selection);
        return RequestAsync(5, selection.Length, w =>
        {
            foreach (var tag in selection) w.WriteUInt32(tag.Slot);
        }, r => Snapshot(r, selection), token);
    }

    private void ValidateSelection(Tag[] tags)
    {
        if (tags.Any(t => t == null || !ReferenceEquals(t, _slots.GetValueOrDefault(t.Slot))))
            throw new ArgumentException("Resolve these tags again on the current connection.", nameof(tags));
        if (tags.DistinctBy(t => t.Slot).Count() != tags.Length)
            throw new ArgumentException("Choose distinct tags.", nameof(tags));
    }

    private ReadBatch Snapshot(CborReader r, Tag[] selection)
    {
        Begin(r, 3);
        var mode = Mode(r);
        var scan = r.ReadUInt32();
        Begin(r, selection.Length);
        var samples = new Sample[selection.Length];
        for (var i = 0; i < selection.Length; i++)
        {
            Begin(r, 2);
            samples[i] = ReadSample(r, selection[i]);
            r.ReadEndArray();
        }
        r.ReadEndArray();
        r.ReadEndArray();
        return new ReadBatch(mode, scan, samples, _sentAt, 3L * _pollAtSend);
    }

    private static Sample ReadSample(CborReader r, Tag tag) => new(tag, UInt16(r) switch
    {
        0 => ReadValue(r, tag.Type),
        1 when ReadNull(r) => null,
        _ => throw new InvalidDataException("Invalid sample quality.")
    });

    private static object ReadValue(CborReader r, Scalar type) => type switch
    {
        Scalar.BOOL => r.ReadBoolean(),
        Scalar.SINT => checked((sbyte)r.ReadInt32()),
        Scalar.INT => checked((short)r.ReadInt32()),
        Scalar.DINT => r.ReadInt32(),
        Scalar.LINT => r.ReadInt64(),
        Scalar.USINT => checked((byte)r.ReadUInt32()),
        Scalar.UINT => UInt16(r),
        Scalar.UDINT => r.ReadUInt32(),
        Scalar.ULINT => r.ReadUInt64(),
        Scalar.REAL when r.PeekState() == CborReaderState.SinglePrecisionFloat &&
            r.ReadSingle() is var f && float.IsFinite(f) => f,
        Scalar.LREAL when r.PeekState() == CborReaderState.DoublePrecisionFloat &&
            r.ReadDouble() is var d && double.IsFinite(d) => d,
        _ => throw new InvalidDataException($"Unexpected {type} value.")
    };

    private Tag Entry(CborReader r)
    {
        Begin(r, 5);
        var slot = UInt16(r);
        var key = Identity(r) ?? throw new InvalidDataException("Missing tag key.");
        var path = r.ReadTextString();
        var type = UInt16(r);
        var access = UInt16(r);
        Check(type <= 10 && (access == 1 || (access == 3 && (_services & 0x20) != 0)) && path.Length <= 255 &&
            Regex.IsMatch(path, @"\A(?:Global|Input|Output)\.[A-Za-z_][A-Za-z_0-9]*(?:\.[A-Za-z_][A-Za-z_0-9]*|\[(?:0|[1-9][0-9]{0,9})\])*\z"));
        foreach (Match index in Regex.Matches(path, @"\[([0-9]+)\]"))
            Check(uint.TryParse(index.Groups[1].Value, out _));
        r.ReadEndArray();
        return new Tag(slot, key, path, (Scalar)type, access == 3);
    }

    private static string? Identity(CborReader r)
    {
        if (ReadNull(r)) return null;
        var bytes = r.ReadByteString();
        Check(bytes.Length == 16);
        return Convert.ToHexStringLower(bytes);
    }

    private static bool ReadNull(CborReader r)
    {
        if (r.PeekState() != CborReaderState.Null) return false;
        r.ReadNull();
        return true;
    }

    private static string Mode(CborReader r) => UInt16(r) switch
    {
        0 => "Stop", 1 => "Run", 2 => "Fault", _ => throw new InvalidDataException("Unknown controller mode.")
    };

    private static void Begin(CborReader r, int count) => Check(r.ReadStartArray() == count);
    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid RBP 1.0 response.");
    }
}
