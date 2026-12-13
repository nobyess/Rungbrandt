using System.IO.Compression;
using System.Text;

namespace LadderEditor.Core;

internal static class ProjectArchiveCompression
{
    public const int MaximumProjectBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static void Compress(Stream output, ReadOnlySpan<byte> project)
    {
        if (project.Length > MaximumProjectBytes)
            throw new InvalidDataException("The editable project exceeds the maximum upload size.");

        using var compressed = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true);
        compressed.Write(project);
    }

    public static string Decompress(Stream source)
    {
        using var reader = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        Span<byte> chunk = stackalloc byte[4096];
        int count;
        while ((count = reader.Read(chunk)) != 0)
        {
            if (output.Length + count > MaximumProjectBytes)
                throw new InvalidDataException("The uploaded project exceeds the maximum decoded size.");
            output.Write(chunk[..count]);
        }
        try { return Utf8.GetString(output.GetBuffer(), 0, checked((int)output.Length)); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("The uploaded project is not valid UTF-8.", error); }
    }
}
