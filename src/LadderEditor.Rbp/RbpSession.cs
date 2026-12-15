using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Security.Cryptography;
using LadderEditor.Core;

namespace LadderEditor.Rbp;

// One sequential request stream. No references to a previous generation survive a new handshake.
internal sealed partial class RbpSession(RbpServer server)
{
    private const uint Services = 0x1df; // All RBP 1.0 services except WRITE.
    private static readonly byte[] Bootstrap = new byte[8];
    private enum Result : uint
    {
        Ok, Unsupported, BadRequest, SessionLost, OutOfOrder, TxConflict, NotFound,
        Type = 8, Range, Limit, NoGroup = 12, NoProject = 14
    }
    private byte[] _id = Bootstrap;
    private byte[]? _nonce, _lastRequest, _lastReply;
    private uint _lastTx;
    private RbpServer.DirectorySnapshot? _view;

    public bool Identified => _view is not null;

    public byte[]? Process(ReadOnlyMemory<byte> payload)
    {
        var reader = new CborReader(payload, CborConformanceMode.Canonical);
        Require(reader.ReadStartArray() == 4);
        var id = Bytes(reader, 8);
        var tx = reader.ReadUInt32();
        var service = reader.ReadUInt32();
        Require(service <= ushort.MaxValue);

        if (service == 1)
        {
            Require(tx == 0 && id.AsSpan().SequenceEqual(Bootstrap) && payload.Length <= 64);
            try { return Identify(reader, payload); }
            catch (Exception ex) when (Malformed(ex)) { return BadRequest(id, tx); }
        }

        Require(tx != 0 && !id.AsSpan().SequenceEqual(Bootstrap));
        if (_view is null || !_id.AsSpan().SequenceEqual(id))
            return Error(id, tx, Result.SessionLost);
        if (!_view.Publication.IsCurrent) return Invalidate(id, tx, Result.SessionLost);
        if (tx == _lastTx)
        {
            if (_lastRequest.AsSpan().SequenceEqual(payload.Span))
            {
                server.CountDuplicate();
                return _lastReply;
            }
            return Invalidate(id, tx, Result.TxConflict);
        }
        if (tx != unchecked(_lastTx + 1)) return Error(id, tx, Result.OutOfOrder);

        server.CountRequest();
        byte[] reply;
        WatchUpdate? update;
        try { reply = Dispatch(reader, tx, service, _view, out update); }
        catch (Exception ex) when (Malformed(ex))
        {
            update = null;
            reply = BadRequest(id, tx);
        }
        if (!_view.Publication.IsCurrent) return Invalidate(id, tx, Result.SessionLost);
        return Cache(tx, payload, reply, update);
    }

    private byte[] Invalidate(byte[] id, uint tx, Result result)
    {
        _view = null;
        _lastRequest = _lastReply = null;
        Array.Clear(_groups);
        return Error(id, tx, result);
    }

    private byte[]? Identify(CborReader reader, ReadOnlyMemory<byte> request)
    {
        Require(reader.ReadStartArray() == 1);
        var nonce = Bytes(reader, 8);
        End(reader);
        if (_view?.Publication.IsCurrent == true && _nonce.AsSpan().SequenceEqual(nonce))
        {
            if (_lastTx != 0) return null;
            server.CountDuplicate();
            return _lastReply;
        }

        _view = server.Directory();
        Array.Clear(_groups);
        _nonce = nonce;
        do { _id = RandomNumberGenerator.GetBytes(8); } while (_id.AsSpan().SequenceEqual(Bootstrap));
        server.CountRequest();
        var w = Start(_id, 0);
        w.WriteStartArray(6);
        w.WriteByteString(nonce);
        w.WriteNull(); // No persistent hardware identifier on the simulator.
        if (_view.Publication.ProjectId is Guid project)
        {
            w.WriteByteString(project.ToByteArray(bigEndian: true));
            w.WriteByteString(_view.Publication.CatalogId!.Value.ToByteArray(bigEndian: true));
        }
        else
        {
            w.WriteNull();
            w.WriteNull();
        }
        w.WriteUInt32(Services);
        w.WriteStartArray(9);
        w.WriteUInt32(RbpServer.MaxRequest);
        w.WriteUInt32(RbpServer.MaxReply);
        w.WriteUInt32(RbpServer.MaxRead);
        w.WriteUInt32(0);
        w.WriteUInt32(RbpServer.WatchGroups);
        w.WriteUInt32(RbpServer.WatchItems);
        w.WriteUInt32(RbpServer.PollMs);
        w.WriteUInt32(RbpServer.IdleMs);
        w.WriteUInt32(RbpServer.Clients);
        w.WriteEndArray();
        w.WriteEndArray();
        return Cache(0, request, Finish(w));
    }

    private byte[] Dispatch(CborReader reader, uint tx, uint service, RbpServer.DirectorySnapshot view,
        out WatchUpdate? update)
    {
        update = null;
        var p = view.Publication;
        var w = Start(_id, tx);
        switch (service)
        {
            case 2: // STATUS
                Empty(reader);
                if (p.Read([], out _) is not { } status) return Error(_id, tx, Result.SessionLost);
                w.WriteStartArray(4);
                ModeAndScan(w, status);
                w.WriteUInt32(server.UptimeMs);
                if (status.Mode == SimulatorMode.Fault) w.WriteUInt32(0);
                else w.WriteNull();
                w.WriteEndArray();
                break;
            case 3: // BROWSE
                Require(reader.ReadStartArray() == 2);
                int start = 0;
                if (reader.PeekState() == CborReaderState.Null) reader.ReadNull();
                else start = checked((ushort)reader.ReadUInt32()) + 1;
                int limit = checked((ushort)reader.ReadUInt32());
                Require(limit > 0);
                End(reader);
                if (p.ProjectId is null) return Error(_id, tx, Result.NoProject);
                Browse(w, p.Tags, start, limit);
                break;
            case 4: // RESOLVE
                Require(reader.ReadStartArray() == 1);
                PublishedTag? entry;
                if (reader.PeekState() == CborReaderState.TextString)
                {
                    var path = reader.ReadTextString();
                    Require(path.Length is > 0 and <= 255 && path.All(char.IsAscii));
                    view.Paths.TryGetValue(path, out entry);
                }
                else view.Keys.TryGetValue(new Guid(Bytes(reader, 16), bigEndian: true), out entry);
                End(reader);
                if (p.ProjectId is null) return Error(_id, tx, Result.NoProject);
                if (entry is null) return Error(_id, tx, Result.NotFound);
                WriteEntry(w, entry);
                break;
            case 5: // READ
                return Read(reader, tx, p, w);
            case 7: // WATCH
                return Watch(reader, tx, p, w, out update);
            case 8: // CHANGES
                return Changes(reader, tx, p, w, out update);
            case 9:
                Empty(reader);
                server.Diagnostics(w);
                break;
            default:
                return Error(_id, tx, Result.Unsupported);
        }
        return Finish(w);
    }

    private byte[] Read(CborReader reader, uint tx, SimulatorPublication p, CborWriter w)
    {
        var count = reader.ReadStartArray();
        Require(count > 0);
        if (count > RbpServer.MaxRead) return Error(_id, tx, Result.Limit);
        var slots = new ushort[count!.Value];
        for (int i = 0; i < slots.Length; ++i) slots[i] = checked((ushort)reader.ReadUInt32());
        End(reader);
        if (p.ProjectId is null) return Error(_id, tx, Result.NoProject);
        var tags = new PublishedTag[slots.Length];
        var seen = new HashSet<ushort>();
        for (int index = 0; index < slots.Length; ++index)
        {
            var slot = slots[index];
            if (!seen.Add(slot)) return Error(_id, tx, Result.BadRequest, index);
            if (slot >= p.Tags.Count) return Error(_id, tx, Result.NotFound, index);
            tags[index] = p.Tags[slot];
        }
        if (p.Read(tags, out var values) is not { } status) return Error(_id, tx, Result.SessionLost);
        return Snapshot(w, status, values);
    }

    private static byte[] Snapshot(CborWriter w, SimulatorSnapshot status, LiveScalar?[] values)
    {
        w.WriteStartArray(3);
        ModeAndScan(w, status);
        w.WriteStartArray(values.Length);
        foreach (var value in values) WriteSample(w, value);
        w.WriteEndArray();
        w.WriteEndArray();
        return Finish(w);
    }

    private static void WriteSample(CborWriter w, LiveScalar? value, int? index = null)
    {
        w.WriteStartArray(index.HasValue ? 3 : 2);
        if (index.HasValue) w.WriteInt32(index.Value);
        w.WriteUInt32(value.HasValue ? 0u : 1u);
        if (value is { } scalar) WriteScalar(w, scalar);
        else w.WriteNull();
        w.WriteEndArray();
    }

    private static void Browse(CborWriter w, IReadOnlyList<PublishedTag> tags, int start, int limit)
    {
        // Dense published slots are assigned in declaration order. Account for a growing array header.
        var entries = new List<byte[]>();
        int bytes = w.BytesWritten + 2; // [more, entries] and Boolean
        for (int i = start; i < tags.Count && entries.Count < limit; ++i)
        {
            var item = new CborWriter();
            WriteEntry(item, tags[i]);
            int header = entries.Count < 23 ? 1 : 2; // Fewer than 256 entries fit even at minimum size.
            if (bytes + item.BytesWritten + header > RbpServer.MaxReply) break;
            bytes += item.BytesWritten;
            entries.Add(item.Encode());
        }
        w.WriteStartArray(2);
        w.WriteBoolean(start + entries.Count < tags.Count);
        w.WriteStartArray(entries.Count);
        foreach (var entry in entries) w.WriteEncodedValue(entry);
        w.WriteEndArray();
        w.WriteEndArray();
    }

    private static void WriteEntry(CborWriter w, PublishedTag tag)
    {
        w.WriteStartArray(5);
        w.WriteUInt32(tag.Slot);
        w.WriteByteString(tag.Key.ToByteArray(bigEndian: true));
        w.WriteTextString(tag.Path);
        w.WriteInt32(tag.Type);
        w.WriteUInt32(1); // Read-only even if the editor can edit the same live value.
        w.WriteEndArray();
    }

    private static void WriteScalar(CborWriter w, LiveScalar value)
    {
        // WriteSingle/WriteDouble can shorten 1.0 to binary16. RBP preserves the declared width.
        Span<byte> encoded = stackalloc byte[9];
        switch (value.Kind)
        {
            case ValueKind.Boolean: w.WriteBoolean(value.Boolean); break;
            case ValueKind.SignedInteger: w.WriteInt64(value.Signed); break;
            case ValueKind.UnsignedInteger: w.WriteUInt64(value.Unsigned); break;
            case ValueKind.Real when value.Bits == 32:
                encoded[0] = 0xfa;
                BinaryPrimitives.WriteSingleBigEndian(encoded[1..], value.Single);
                w.WriteEncodedValue(encoded[..5]);
                break;
            case ValueKind.Real:
                encoded[0] = 0xfb;
                BinaryPrimitives.WriteDoubleBigEndian(encoded[1..], value.Double);
                w.WriteEncodedValue(encoded);
                break;
            default: throw new InvalidDataException("Unexpected RBP scalar.");
        }
    }

    private static void ModeAndScan(CborWriter w, SimulatorSnapshot status)
    {
        w.WriteInt32((int)status.Mode);
        w.WriteUInt32(unchecked((uint)status.Scans));
    }

    private byte[] Cache(uint tx, ReadOnlyMemory<byte> request, byte[] reply, WatchUpdate? update = null)
    {
        _lastRequest = request.ToArray();
        _lastTx = tx;
        _lastReply = reply;
        if (update is { } change) _groups[change.Index] = change.Group;
        return reply;
    }

    private static CborWriter Start(byte[] id, uint tx, Result result = Result.Ok)
    {
        var w = new CborWriter();
        w.WriteStartArray(4);
        w.WriteByteString(id);
        w.WriteUInt32(tx);
        w.WriteUInt32((uint)result);
        return w;
    }

    private static byte[] Finish(CborWriter w)
    {
        w.WriteEndArray();
        return RbpFrame.Reply(w);
    }

    private static byte[] Error(byte[] id, uint tx, Result result, int? index = null)
    {
        var w = Start(id, tx, result);
        if (index.HasValue) w.WriteInt32(index.Value);
        else w.WriteNull();
        return Finish(w);
    }

    private byte[] BadRequest(byte[] id, uint tx)
    {
        server.CountBadFrame();
        return Error(id, tx, Result.BadRequest);
    }

    private static void Empty(CborReader reader)
    {
        Require(reader.ReadStartArray() == 0);
        End(reader);
    }

    private static byte[] Bytes(CborReader reader, int length)
    {
        var bytes = reader.ReadByteString();
        Require(bytes.Length == length);
        return bytes;
    }

    private static void End(CborReader reader)
    {
        reader.ReadEndArray();
        reader.ReadEndArray();
        Require(reader.BytesRemaining == 0);
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Malformed RBP message.");
    }

    private static bool Malformed(Exception error) =>
        error is InvalidDataException or InvalidOperationException or CborContentException or OverflowException;
}
