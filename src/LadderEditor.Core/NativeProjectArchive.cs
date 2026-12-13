using System.Text.Json;

namespace LadderEditor.Core;

public sealed record NativeArchivedProject(LadderProject Project, bool WifiEnabled, bool ArduinoOldBootloader);

public static class NativeProjectArchive
{
    // Allow gzip framing and compression overhead for a project near the decoded size limit.
    public const int MaximumCompressedBytes = ProjectArchiveCompression.MaximumProjectBytes + 16 * 1024;
    private static ReadOnlySpan<byte> Header => "LPN1"u8;
    private const byte Wifi = 1;
    private const byte OldBootloader = 2;

    internal static byte[] Pack(LadderProject project, bool wifiEnabled, bool oldBootloader)
    {
        using var output = new MemoryStream();
        output.Write(Header);
        output.WriteByte((byte)((wifiEnabled ? Wifi : 0) | (oldBootloader ? OldBootloader : 0)));
        ProjectArchiveCompression.Compress(output, ProjectFile.PrepareFullDownload(project));
        return output.ToArray();
    }

    public static NativeArchivedProject Unpack(byte[] archive)
    {
        var contentOffset = Header.Length + 1;
        if (archive.Length <= contentOffset || archive.Length > MaximumCompressedBytes ||
            !archive.AsSpan().StartsWith(Header))
            throw new InvalidDataException("The controller returned an invalid native project archive.");

        var options = archive[Header.Length];
        var wifiEnabled = (options & Wifi) != 0;
        var oldBootloader = (options & OldBootloader) != 0;
        if ((options & ~(Wifi | OldBootloader)) != 0)
            throw new InvalidDataException("The native project archive has unsupported options.");

        using var source = new MemoryStream(archive, contentOffset, archive.Length - contentOffset, writable: false);
        LadderProject project;
        try { project = ProjectFile.Deserialize(ProjectArchiveCompression.Decompress(source)); }
        catch (JsonException error) { throw new InvalidDataException("The archived native project is not valid JSON.", error); }

        if (project.SavedBuildTargets is not null || project.ActiveBuildTargetId is not null ||
            project.Network is not null || project.ControllerPath is not null)
            throw new InvalidDataException("The native project archive contains editor-only settings.");
        if (!NativeLadderCompiler.SupportsTarget(project.Target) || wifiEnabled && !NativeLadderCompiler.SupportsWifi(project.Target) ||
            oldBootloader && project.Target != BuildCenter.ArduinoNano)
            throw new InvalidDataException("The native project archive has incompatible target settings.");
        return new(project, wifiEnabled, oldBootloader);
    }
}
