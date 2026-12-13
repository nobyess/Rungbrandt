using System.Buffers.Binary;

namespace LadderEditor.Core;

public static class Esp32ProjectArchive
{
    public static byte[] Pack(byte[] image, byte[] project, int maximumBytes)
    {
        using var stream = new MemoryStream();
        stream.Write("PLCP"u8);
        Span<byte> size = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(size, checked((uint)image.Length));
        stream.Write(size);
        stream.Write(image);
        ProjectArchiveCompression.Compress(stream, project);
        if (stream.Length > maximumBytes)
            throw new InvalidDataException($"The program and editable project require {stream.Length:N0} bytes. This controller accepts up to {maximumBytes:N0} bytes per download.");
        return stream.ToArray();
    }

    public static string UnpackProject(byte[] compressed)
    {
        using var source = new MemoryStream(compressed, writable: false);
        return ProjectArchiveCompression.Decompress(source);
    }
}
