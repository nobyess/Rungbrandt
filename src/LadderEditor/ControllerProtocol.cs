using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Formats.Cbor;
using LadderEditor.Core;

namespace LadderEditor;

internal enum ControllerCommand
{
    Identify = 1,
    Read = 2,
    Run = 4,
    Stop = 5,
    ClearFault = 6,
    VerifyOnlineChange = 10,
    ApplyOnlineChange = 11,
    Download = 12,
    Upload = 13,
    ReadValues = 14,
    WriteValues = 15,
    UpdateWatch = 16,
    ReadChanges = 17,
    SetMomentaryButton = 18
}

internal sealed record ControllerLimits(int MinimumPollMilliseconds, int DefaultPollMilliseconds,
    int MaximumPollMilliseconds, int MaximumBatchValues, int MaximumWatches, int MaximumReferenceDepth, int MaximumClients);
internal sealed record WatchReference(LiveReference Reference, double? Deadband = null);
internal readonly record struct WatchValue(int Handle, LiveScalar? Value);
internal sealed record WatchReply(SimulatorSnapshot? Status, IReadOnlyList<WatchValue> Values, string? Error = null);

internal static class ControllerProtocol
{
    internal const int Version = 2;
    internal const int MaximumFrame = 1024 * 1024;
    // A download request also carries its CBOR envelope and expected project revision.
    internal const int MaximumProjectDownloadBytes = MaximumFrame - 29;
    internal static readonly ControllerLimits DefaultLimits = new(50, 100, 5000, 128, 512, 32, 4);
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(2);

    internal static int RequestLength(ControllerCommand command) => command switch
    {
        ControllerCommand.WriteValues or ControllerCommand.Download => 4,
        ControllerCommand.VerifyOnlineChange or ControllerCommand.ApplyOnlineChange or ControllerCommand.ReadValues => 3,
        ControllerCommand.UpdateWatch or ControllerCommand.SetMomentaryButton => 6,
        _ => 2
    };

    internal static void WriteLimits(CborWriter writer, ControllerLimits limits)
    {
        writer.WriteStartArray(7);
        writer.WriteInt32(limits.MinimumPollMilliseconds);
        writer.WriteInt32(limits.DefaultPollMilliseconds);
        writer.WriteInt32(limits.MaximumPollMilliseconds);
        writer.WriteInt32(limits.MaximumBatchValues);
        writer.WriteInt32(limits.MaximumWatches);
        writer.WriteInt32(limits.MaximumReferenceDepth);
        writer.WriteInt32(limits.MaximumClients);
        writer.WriteEndArray();
    }

    internal static ControllerLimits ReadLimits(CborReader reader)
    {
        ExpectArray(reader, 7);
        var limits = new ControllerLimits(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
            reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        reader.ReadEndArray();
        if (limits.MinimumPollMilliseconds <= 0 || limits.DefaultPollMilliseconds < limits.MinimumPollMilliseconds ||
            limits.MaximumPollMilliseconds < limits.DefaultPollMilliseconds || limits.MaximumBatchValues <= 0 ||
            limits.MaximumWatches <= 0 || limits.MaximumReferenceDepth < 0 || limits.MaximumClients <= 0)
            throw new InvalidDataException("The controller advertised invalid live data limits.");
        return limits;
    }

    internal static void EncodeStatus(CborWriter writer, SimulatorSnapshot status)
    {
        writer.WriteStartArray(5);
        WriteGuid(writer, status.Revision);
        writer.WriteInt32((int)status.Mode);
        writer.WriteInt64(status.Scans);
        if (status.Fault is { } fault)
        {
            writer.WriteStartArray(4);
            WriteGuid(writer, fault.RoutineId);
            WriteGuid(writer, fault.RungId);
            WriteGuid(writer, fault.InstructionId);
            writer.WriteTextString(fault.Message);
            writer.WriteEndArray();
        }
        else writer.WriteNull();
        if (status.ProgramSignature is { } signature) writer.WriteTextString(signature);
        else writer.WriteNull();
        writer.WriteEndArray();
    }

    internal static SimulatorSnapshot DecodeStatus(CborReader reader)
    {
        ExpectArray(reader, 5);
        var revision = ReadGuid(reader);
        var mode = (SimulatorMode)reader.ReadInt32();
        if (mode is not (SimulatorMode.Stop or SimulatorMode.Run or SimulatorMode.Fault))
            throw new InvalidDataException("The controller returned an unknown mode.");
        var scans = reader.ReadInt64();
        SimulatorFault? fault = null;
        if (reader.PeekState() == CborReaderState.Null) reader.ReadNull();
        else
        {
            ExpectArray(reader, 4);
            fault = new(ReadGuid(reader), ReadGuid(reader), ReadGuid(reader), reader.ReadTextString());
            reader.ReadEndArray();
        }
        var signature = ReadOptionalText(reader);
        reader.ReadEndArray();
        return new(revision, mode, scans, fault, [], FrozenDictionary<Guid, SimulatorInstructionState>.Empty, signature);
    }

    internal static void WriteReferences(CborWriter writer, IReadOnlyList<LiveReference> references)
    {
        writer.WriteStartArray(references.Count);
        foreach (var reference in references) WriteReference(writer, reference);
        writer.WriteEndArray();
    }

    internal static LiveReference[] ReadReferences(CborReader reader, int maximum)
    {
        var references = new LiveReference[ReadCount(reader, maximum)];
        for (var index = 0; index < references.Length; index++) references[index] = ReadReference(reader);
        reader.ReadEndArray();
        return references;
    }

    private static void WriteReference(CborWriter writer, LiveReference reference)
    {
        if (reference.Binding.Literal is not null)
            throw new InvalidDataException("A live reference must point to a tag.");
        writer.WriteStartArray(3);
        WriteGuid(writer, reference.RoutineId);
        WriteGuid(writer, reference.Binding.TagId);
        writer.WriteStartArray(reference.Binding.Steps.Count);
        foreach (var step in reference.Binding.Steps)
        {
            writer.WriteStartArray(2);
            switch (step)
            {
                case MemberStep member:
                    writer.WriteInt32(0);
                    WriteGuid(writer, member.MemberId);
                    break;
                case IndexStep { Index: int index, IndexTagId: null }:
                    writer.WriteInt32(1);
                    writer.WriteInt32(index);
                    break;
                case IndexStep { Index: null, IndexTagId: Guid indexTag }:
                    writer.WriteInt32(2);
                    WriteGuid(writer, indexTag);
                    break;
                case BitStep bit:
                    writer.WriteInt32(3);
                    writer.WriteInt32(bit.Bit);
                    break;
                default:
                    throw new InvalidDataException("Invalid live reference step.");
            }
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteEndArray();
    }

    private static LiveReference ReadReference(CborReader reader)
    {
        ExpectArray(reader, 3);
        var routine = ReadGuid(reader);
        var tag = ReadGuid(reader);
        var count = ReadCount(reader, DefaultLimits.MaximumReferenceDepth);
        var steps = new List<ReferenceStep>(count);
        for (var index = 0; index < count; index++)
        {
            ExpectArray(reader, 2);
            steps.Add(reader.ReadInt32() switch
            {
                0 => new MemberStep(ReadGuid(reader)),
                1 => new IndexStep(reader.ReadInt32()),
                2 => new IndexStep(null, ReadGuid(reader)),
                3 => new BitStep(reader.ReadInt32()),
                _ => throw new InvalidDataException("Unknown live reference step.")
            });
            reader.ReadEndArray();
        }
        reader.ReadEndArray();
        reader.ReadEndArray();
        return new(routine, new(tag, steps));
    }

    internal static void WriteWrites(CborWriter writer, IReadOnlyList<LiveWrite> writes)
    {
        writer.WriteStartArray(writes.Count);
        foreach (var write in writes)
        {
            writer.WriteStartArray(write.Toggle ? 2 : 3);
            WriteReference(writer, write.Reference);
            writer.WriteInt32(write.Toggle ? 1 : 0);
            if (!write.Toggle) WriteScalar(writer, write.Value);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }

    internal static LiveWrite[] ReadWrites(CborReader reader)
    {
        var writes = new LiveWrite[ReadCount(reader, DefaultLimits.MaximumBatchValues)];
        for (var index = 0; index < writes.Length; index++)
        {
            var fields = reader.ReadStartArray();
            var reference = ReadReference(reader);
            writes[index] = (fields, reader.ReadInt32()) switch
            {
                (3, 0) => new(reference, ReadScalar(reader)),
                (2, 1) => new(reference, null, Toggle: true),
                _ => throw new InvalidDataException("Invalid live write operation.")
            };
            reader.ReadEndArray();
        }
        reader.ReadEndArray();
        return writes;
    }

    internal static void WriteScalar(CborWriter writer, LiveScalar? value)
    {
        switch (value)
        {
            case null: writer.WriteNull(); break;
            case { Kind: ValueKind.Boolean } scalar: writer.WriteBoolean(scalar.Boolean); break;
            case { Kind: ValueKind.SignedInteger } scalar: writer.WriteInt64(scalar.Signed); break;
            case { Kind: ValueKind.UnsignedInteger } scalar: writer.WriteUInt64(scalar.Unsigned); break;
            // Keep the PLC type's width so the receiving editor can display it at the correct precision.
            case { Kind: ValueKind.Real, Bits: 32 } scalar:
                Span<byte> real = stackalloc byte[5];
                real[0] = 0xfa;
                BinaryPrimitives.WriteSingleBigEndian(real[1..], scalar.Single);
                writer.WriteEncodedValue(real);
                break;
            case { Kind: ValueKind.Real, Bits: 64 } scalar:
                Span<byte> longReal = stackalloc byte[9];
                longReal[0] = 0xfb;
                BinaryPrimitives.WriteDoubleBigEndian(longReal[1..], scalar.Double);
                writer.WriteEncodedValue(longReal);
                break;
            default: throw new InvalidDataException("Invalid live scalar type.");
        }
    }

    internal static LiveScalar? ReadScalar(CborReader reader)
    {
        switch (reader.PeekState())
        {
            case CborReaderState.Null: reader.ReadNull(); return null;
            case CborReaderState.Boolean: return LiveScalar.FromBoolean(reader.ReadBoolean());
            case CborReaderState.UnsignedInteger: return LiveScalar.FromUnsigned(reader.ReadUInt64());
            case CborReaderState.NegativeInteger: return LiveScalar.FromSigned(reader.ReadInt64());
            case CborReaderState.HalfPrecisionFloat: return LiveScalar.FromSingle((float)reader.ReadHalf());
            case CborReaderState.SinglePrecisionFloat: return LiveScalar.FromSingle(reader.ReadSingle());
            case CborReaderState.DoublePrecisionFloat: return LiveScalar.FromDouble(reader.ReadDouble());
            default: throw new InvalidDataException("Invalid live scalar encoding.");
        }
    }

    internal static void WriteWatchHandles(CborWriter writer, IReadOnlyList<int> handles)
    {
        writer.WriteStartArray(handles.Count);
        foreach (var handle in handles) writer.WriteInt32(handle);
        writer.WriteEndArray();
    }

    internal static int[] ReadWatchHandles(CborReader reader)
    {
        var handles = new int[ReadCount(reader, DefaultLimits.MaximumWatches)];
        for (var index = 0; index < handles.Length; index++) handles[index] = ReadHandle(reader);
        reader.ReadEndArray();
        return handles;
    }

    internal static void WriteWatchReferences(CborWriter writer, IReadOnlyList<WatchReference> references)
    {
        writer.WriteStartArray(references.Count);
        foreach (var watch in references)
        {
            writer.WriteStartArray(2);
            WriteReference(writer, watch.Reference);
            if (watch.Deadband is double deadband) writer.WriteDouble(deadband);
            else writer.WriteNull();
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }

    internal static WatchReference[] ReadWatchReferences(CborReader reader)
    {
        var additions = new WatchReference[ReadCount(reader, DefaultLimits.MaximumWatches)];
        for (var index = 0; index < additions.Length; index++)
        {
            ExpectArray(reader, 2);
            var reference = ReadReference(reader);
            double? deadband = null;
            if (reader.PeekState() == CborReaderState.Null) reader.ReadNull();
            else deadband = reader.ReadDouble();
            additions[index] = new(reference, deadband);
            reader.ReadEndArray();
        }
        reader.ReadEndArray();
        return additions;
    }

    internal static void WriteWatchValues(CborWriter writer, IReadOnlyList<WatchValue> values)
    {
        writer.WriteStartArray(values.Count);
        foreach (var value in values)
        {
            writer.WriteStartArray(2);
            writer.WriteInt32(value.Handle);
            WriteScalar(writer, value.Value);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }

    internal static WatchValue[] ReadWatchValues(CborReader reader, int maximum)
    {
        var values = new WatchValue[ReadCount(reader, maximum)];
        for (var index = 0; index < values.Length; index++)
        {
            ExpectArray(reader, 2);
            values[index] = new(ReadHandle(reader), ReadScalar(reader));
            reader.ReadEndArray();
        }
        reader.ReadEndArray();
        return values;
    }

    private static int ReadHandle(CborReader reader)
    {
        var handle = reader.ReadInt32();
        return handle > 0 ? handle : throw new InvalidDataException("Invalid watch handle.");
    }

    private static int ReadCount(CborReader reader, int maximum)
    {
        if (reader.ReadStartArray() is not int count || count > maximum || count > reader.BytesRemaining)
            throw new InvalidDataException("The controller message exceeds its item limit.");
        return count;
    }

    private static void ExpectArray(CborReader reader, int count)
    {
        if (reader.ReadStartArray() != count) throw new InvalidDataException("Invalid controller message fields.");
    }

    internal static void WriteGuid(CborWriter writer, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        writer.WriteByteString(bytes);
    }

    internal static Guid ReadGuid(CborReader reader)
    {
        Span<byte> bytes = stackalloc byte[16];
        return reader.TryReadByteString(bytes, out var count) && count == bytes.Length
            ? new Guid(bytes, bigEndian: true) : throw new InvalidDataException("Invalid controller ID.");
    }

    private static string? ReadOptionalText(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null) return reader.ReadTextString();
        reader.ReadNull();
        return null;
    }

    internal static void EndReply(CborReader reader)
    {
        reader.ReadEndArray();
        if (reader.BytesRemaining != 0) throw new InvalidDataException("Unexpected data after the controller reply.");
    }

    internal static async Task<CborReader> ReceiveAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 1 || length > MaximumFrame) throw new InvalidDataException("Invalid CBOR frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return new CborReader(payload);
    }

    internal static async Task SendAsync(Stream stream, byte[] payload, CancellationToken token)
    {
        if (payload.Length > MaximumFrame) throw new InvalidDataException("The CBOR frame is too large.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    internal static CancellationTokenSource Deadline(CancellationToken lifetime, TimeSpan duration)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        source.CancelAfter(duration);
        return source;
    }
}
