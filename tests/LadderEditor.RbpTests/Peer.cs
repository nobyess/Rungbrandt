using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using static LadderEditor.RbpTests.Program;

namespace LadderEditor.RbpTests;

// Independent wire fixture. No production framing, session or serialization helpers.
internal sealed class Peer : IDisposable
{
    private readonly TcpClient _socket = new() { ReceiveTimeout = 3000, SendTimeout = 3000, NoDelay = true };
    private readonly NetworkStream _stream;
    private int _next = 1;
    internal byte[] Session { get; }
    internal Guid? CatalogId { get; }

    internal Peer(IPEndPoint endpoint, Guid? project)
    {
        _socket.Connect(endpoint);
        _stream = _socket.GetStream();
        // IDENTIFY from the wire examples, deliberately split inside the header.
        var hello = Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E");
        _stream.Write(hello.AsSpan(0, 3));
        _stream.Write(hello.AsSpan(3));
        var reply = Receive();
        _stream.Write(hello);
        Check(reply.SequenceEqual(Receive()), "An identical IDENTIFY retry should preserve the session.");
        var reader = new CborReader(reply);
        Check(reader.ReadStartArray() == 4, "Invalid handshake envelope.");
        Session = reader.ReadByteString();
        Check(Session.Length == 8 && Session.Any(b => b != 0) && reader.ReadInt32() == 0 && reader.ReadInt32() == 0,
            "Expected successful IDENTIFY with a nonzero session.");
        Check(reader.ReadStartArray() == 6 && reader.ReadByteString().SequenceEqual(Convert.FromHexString("F0F1F2F3F4F5F6F7")),
            "IDENTIFY must echo our nonce.");
        reader.SkipValue(); // Optional device ID
        Check(Id() == project, "Expected the active project UUID in network byte order.");
        CatalogId = Id();
        Check(CatalogId.HasValue == project.HasValue && reader.ReadInt32() == 0x1DF, "Unexpected read-only service mask or catalog.");
        Check(reader.ReadStartArray() == 9, "Invalid negotiated limits.");
        var limits = Enumerable.Range(0, 9).Select(_ => reader.ReadInt32()).ToArray();
        Check(limits is [2048, 4096, 128, 0, 8, 128, 100, 30000, 4], "Unexpected simulator profile.");
        reader.ReadEndArray();
        reader.ReadEndArray();
        reader.ReadEndArray();
        Check(reader.BytesRemaining == 0, "Trailing handshake data.");

        Guid? Id()
        {
            if (reader.PeekState() != CborReaderState.Null) return new Guid(reader.ReadByteString(), bigEndian: true);
            reader.ReadNull();
            return null;
        }
    }

    internal byte[] Call(int service, object?[] args, int result = 0, bool repeat = false)
    {
        var tx = repeat ? _next - 1 : _next++;
        return Exchange(tx, Encode(Session, tx, service, args), result);
    }

    internal void Reidentify()
    {
        var nonce = Convert.FromHexString("0102030405060708");
        _stream.Write(Frame(Encode(new byte[8], 0, 1, new object[] { nonce })));
        var reader = new CborReader(Receive());
        Check(reader.ReadStartArray() == 4, "Invalid replacement handshake.");
        var next = reader.ReadByteString();
        Check(!next.SequenceEqual(Session) && reader.ReadInt32() == 0 && reader.ReadInt32() == 0 &&
            reader.ReadStartArray() == 6 && reader.ReadByteString().SequenceEqual(nonce), "Expected a new session.");
        next.CopyTo(Session, 0);
        _next = 1;
    }

    internal void InvalidArguments()
    {
        var tx = _next++;
        byte[] valid = Encode(Session, tx, 5, new object[] { 0 });
        byte[] nonminimal = [.. valid[..^1], 0x18, 0];
        Exchange(tx, nonminimal, 2);
        tx = _next++;
        byte[] clearWithTrailingData = [.. Encode(Session, tx, 7, new object[] { 0, Array.Empty<object>() }), 0];
        Exchange(tx, clearWithTrailingData, 2);
    }

    internal void CorruptCrc()
    {
        var frame = Frame(Encode(Session, _next, 2, Array.Empty<object>()));
        frame[^1] ^= 1;
        _stream.Write(frame);
        try { Check(_stream.ReadByte() < 0, "Bad CRC should close TCP without replying."); }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }
    }

    private byte[] Exchange(int tx, byte[] payload, int expected)
    {
        _stream.Write(Frame(payload));
        var reader = new CborReader(Receive());
        Check(reader.ReadStartArray() == 4 && reader.ReadByteString().SequenceEqual(Session) && reader.ReadInt32() == tx,
            $"Mismatched envelope on tx {tx}.");
        var result = reader.ReadInt32();
        Check(result == expected, $"Expected result {expected} on tx {tx}, received {result}.");
        var data = reader.ReadEncodedValue().ToArray();
        reader.ReadEndArray();
        Check(reader.BytesRemaining == 0, "Unexpected trailing reply data.");
        return data;
    }

    private byte[] Receive()
    {
        byte[] header = new byte[6];
        _stream.ReadExactly(header);
        var count = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        Check(header is [0x52, 0x42, 1, 1, _, _] && count is > 0 and <= 4096, "Bad reply frame header.");
        byte[] body = new byte[count + 2];
        _stream.ReadExactly(body);
        Check(Crc(header.Concat(body)) == 0, "Invalid reply CRC.");
        return body[..^2];
    }

    private static byte[] Frame(byte[] payload)
    {
        byte[] frame = [0x52, 0x42, 1, 0, (byte)(payload.Length >> 8), (byte)payload.Length, ..payload];
        var crc = Crc(frame);
        return [..frame, (byte)(crc >> 8), (byte)crc];
    }

    private static ushort Crc(IEnumerable<byte> bytes)
    {
        var crc = 0xffff;
        foreach (var octet in bytes)
        {
            crc ^= octet << 8;
            for (var i = 0; i < 8; i++) crc = (crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021);
        }
        return (ushort)crc;
    }

    internal static byte[] Encode(params object?[] values)
    {
        var writer = new CborWriter();
        Write(values);
        return writer.Encode();

        void Write(object? value)
        {
            switch (value)
            {
                case object?[] array:
                    writer.WriteStartArray(array.Length);
                    foreach (var item in array) Write(item);
                    writer.WriteEndArray();
                    break;
                case int number: writer.WriteInt32(number); break;
                case Half half: writer.WriteHalf(half); break;
                case float single:
                    Span<byte> f32 = stackalloc byte[5];
                    f32[0] = 0xfa;
                    BinaryPrimitives.WriteSingleBigEndian(f32[1..], single);
                    writer.WriteEncodedValue(f32);
                    break;
                case double real:
                    Span<byte> f64 = stackalloc byte[9];
                    f64[0] = 0xfb;
                    BinaryPrimitives.WriteDoubleBigEndian(f64[1..], real);
                    writer.WriteEncodedValue(f64);
                    break;
                case byte[] bytes: writer.WriteByteString(bytes); break;
                case string text: writer.WriteTextString(text); break;
                case bool flag: writer.WriteBoolean(flag); break;
                case null: writer.WriteNull(); break;
                default: throw new ArgumentException("Unsupported fixture value.");
            }
        }
    }

    public void Dispose() => _socket.Dispose();
}
