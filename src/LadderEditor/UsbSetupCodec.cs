using System.Formats.Cbor;
using LadderEditor.Core;

namespace LadderEditor;

// LP is limited to identifying the flashed ESP32 before LN provisioning.
internal static class UsbSetupCodec
{
    internal sealed class FrameReader
    {
        private enum State { FirstSync, SecondSync, Length, Payload }

        private readonly byte[] _payload = new byte[UsbSetupProtocol.MaximumFrame];
        private State _state;
        private int _length;
        private int _offset;

        internal void Reset() => _state = State.FirstSync;

        // Consume a frame before reading more bytes. Its memory is reused.
        internal ReadOnlyMemory<byte>? Push(byte octet)
        {
            switch (_state)
            {
                case State.FirstSync:
                    if (octet == UsbSetupProtocol.SyncFirst) _state = State.SecondSync;
                    break;
                case State.SecondSync:
                    if (octet == UsbSetupProtocol.SyncSecond) _state = State.Length;
                    else if (octet != UsbSetupProtocol.SyncFirst) Reset();
                    break;
                case State.Length:
                    if (octet is > 0 and <= UsbSetupProtocol.MaximumFrame)
                    {
                        _length = octet;
                        _offset = 0;
                        _state = State.Payload;
                    }
                    else Reset();
                    break;
                case State.Payload:
                    _payload[_offset++] = octet;
                    if (_offset != _length) break;
                    Reset();
                    return _payload.AsMemory(0, _length);
            }
            return null;
        }
    }

    internal static byte[] Identify(ushort sequence)
    {
        var request = new CborWriter();
        request.WriteStartArray(2);
        request.WriteUInt32(sequence);
        request.WriteUInt32(UsbSetupProtocol.Identify);
        request.WriteEndArray();
        var frame = new byte[3 + request.BytesWritten];
        frame[0] = UsbSetupProtocol.SyncFirst;
        frame[1] = UsbSetupProtocol.SyncSecond;
        frame[2] = checked((byte)request.BytesWritten);
        request.Encode(frame.AsSpan(3));
        return frame;
    }

    // A reset can leave a partial reply in the serial stream. Ignore malformed
    // or stale frames, but refuse provisioning when the version differs.
    internal static string? ReadBuildId(ReadOnlyMemory<byte> payload, ushort sequence)
    {
        try
        {
            var reader = new CborReader(payload);
            if (reader.ReadStartArray() != 5 || reader.ReadUInt32() != sequence ||
                reader.ReadUInt32() != UsbSetupProtocol.Identify ||
                reader.ReadUInt32() is not (NativeControl.ModeStop or NativeControl.ModeRun or NativeControl.ModeFault))
                return null;
            _ = reader.ReadUInt32(); // Scan count
            if (reader.ReadStartArray() != 3) return null;
            var version = reader.ReadUInt32();
            var buildId = reader.ReadTextString();
            // Even when RBP stores a project, the LP setup field is always zero.
            if (buildId.Length != 64 || !buildId.All(Uri.IsHexDigit) || reader.ReadUInt32() != 0) return null;
            reader.ReadEndArray();
            reader.ReadEndArray();
            if (reader.BytesRemaining != 0) return null;
            if (version != UsbSetupProtocol.Version)
                throw new InvalidDataException($"The controller uses unsupported USB setup version {version}. Flash the selected ESP32 program before provisioning.");
            return buildId;
        }
        catch (Exception error) when (error is CborContentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }
}
