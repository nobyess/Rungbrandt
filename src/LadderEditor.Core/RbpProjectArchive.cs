using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace LadderEditor.Core;

/// <summary>
/// A versioned envelope around the controller project, target ID, monitor
/// settings and classic Nano bootloader selection. No local paths or secrets.
/// </summary>
public static class RbpProjectArchive
{
    public const int MaximumCompressedBytes = ProjectArchiveCompression.MaximumProjectBytes + 16 * 1024;
    // RPA1 includes a five-byte payload header before the compressed JSON.
    private static ReadOnlySpan<byte> PayloadMagic => "LPN1"u8;
    private static ReadOnlySpan<byte> Magic => "RPA1"u8;
    private const int HeaderLength = 4 + 16 + 1 + 2 + 2;
    private const int DigestLength = SHA256.HashSizeInBytes;
    private const byte Usb = 1, UsbAndSecure = 3;
    private const byte SecureOption = 1, NanoOldBootloaderOption = 2;

    // Keep full-width inputs while the user edits the port settings. The UI
    // needs a fingerprint even for an incomplete configuration. Packing and
    // unpacking both validate before converting or using any of these fields.
    internal sealed record Metadata(Guid TargetId, byte Profile, int Port, int ReaderPort, bool NanoOldBootloader)
    {
        // Bind the monitor metadata to the canonical project fingerprint. A save
        // revision or a change in gzip encoding must not change the build ID.
        internal string Identity => FormattableString.Invariant($"rbp-archive/1/{TargetId:N}/{Profile}/{Port}/{ReaderPort}/")
            + (NanoOldBootloader ? "nano-old/" : "");

        internal byte Options => NanoOldBootloader ? NanoOldBootloaderOption : Profile == UsbAndSecure ? SecureOption : (byte)0;

        internal void Validate()
        {
            if (TargetId == Guid.Empty || !ValidPorts(Profile, Port, ReaderPort) || NanoOldBootloader && Profile != Usb)
                throw new InvalidDataException("Invalid stored RBP target or monitor settings. Choose valid, distinct TCP ports.");
        }
    }

    internal static Metadata Settings(ProjectBuildTarget target, ControllerNetworkSettings? network,
        bool secure, bool reader)
    {
        byte profile = secure ? UsbAndSecure : Usb;
        int port = secure ? network?.TcpPort ?? BuildCenter.DefaultSecurePort : 0;
        return new(target.Id, profile, port, reader ? target.RbpReaderPort : 0,
            target.Board == BuildCenter.ArduinoNano && target.ArduinoOldBootloader);
    }

    private static bool ValidPorts(byte profile, int port, int readerPort) => profile switch
    {
        Usb => port == 0 && readerPort == 0,
        UsbAndSecure => port is > 0 and <= ushort.MaxValue && readerPort is >= 0 and <= ushort.MaxValue &&
                        port != readerPort,
        _ => false
    };

    internal static byte[] Pack(Metadata settings, LadderProject project)
    {
        settings.Validate();
        using var payload = new MemoryStream();
        payload.Write(PayloadMagic);
        payload.WriteByte(settings.Options);
        ProjectArchiveCompression.Compress(payload, ProjectFile.PrepareFullDownload(project));
        if (payload.Length > MaximumCompressedBytes - HeaderLength - DigestLength)
            throw new InvalidDataException("The editable RBP project exceeds the maximum upload size.");
        var archive = new byte[HeaderLength + (int)payload.Length + DigestLength];
        Magic.CopyTo(archive);
        settings.TargetId.TryWriteBytes(archive.AsSpan(4, 16), bigEndian: true, out _);
        archive[20] = settings.Profile;
        BinaryPrimitives.WriteUInt16BigEndian(archive.AsSpan(21), (ushort)settings.Port);
        BinaryPrimitives.WriteUInt16BigEndian(archive.AsSpan(23), (ushort)settings.ReaderPort);
        payload.GetBuffer().AsSpan(0, (int)payload.Length).CopyTo(archive.AsSpan(HeaderLength));
        SHA256.HashData(archive.AsSpan(..^DigestLength), archive.AsSpan(^DigestLength..));
        return archive;
    }

    /// <summary>Validate the transfer and reconstruct the exact running build.
    /// The caller must obtain expectedBuildId on the same trusted editor link.</summary>
    public static LadderProject Unpack(byte[] archive, string expectedBuildId, LadderProject? current = null) =>
        UnpackAndVerify(archive, expectedBuildId, current).Project;

    public static (LadderProject Project, NativeLadderBuild Build) UnpackAndVerify(
        byte[] archive, string expectedBuildId, LadderProject? current = null)
    {
        var offset = HeaderLength + PayloadMagic.Length;
        if (archive.Length <= offset + 1 + DigestLength || archive.Length > MaximumCompressedBytes ||
            !archive.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("Invalid RBP project archive.");
        if (!SHA256.HashData(archive.AsSpan(..^DigestLength)).AsSpan().SequenceEqual(archive.AsSpan(^DigestLength..)))
            throw new InvalidDataException("RBP project archive checksum failed. Upload again.");

        var id = new Guid(archive.AsSpan(4, 16), bigEndian: true);
        byte profile = archive[20];
        int port = BinaryPrimitives.ReadUInt16BigEndian(archive.AsSpan(21));
        int readerPort = BinaryPrimitives.ReadUInt16BigEndian(archive.AsSpan(23));
        var metadata = new Metadata(id, profile, port, readerPort, archive[offset] == NanoOldBootloaderOption);
        metadata.Validate();
        if (!archive.AsSpan(HeaderLength, PayloadMagic.Length).SequenceEqual(PayloadMagic) ||
            archive[offset] != metadata.Options)
            throw new InvalidDataException("Invalid RBP project payload.");
        using var source = new MemoryStream(archive, offset + 1, archive.Length - DigestLength - offset - 1, writable: false);
        LadderProject project;
        try { project = ProjectFile.Deserialize(ProjectArchiveCompression.Decompress(source)); }
        catch (JsonException error) { throw new InvalidDataException("The archived RBP project is not valid JSON.", error); }
        if (project.SavedBuildTargets is not null || project.ActiveBuildTargetId is not null ||
            project.Network is not null || project.ControllerPath is not null)
            throw new InvalidDataException("The RBP project archive contains editor-only settings.");
        if (!NativeLadderCompiler.SupportsRbpProjectArchive(project.Target) ||
            metadata.NanoOldBootloader && project.Target != BuildCenter.ArduinoNano ||
            profile == UsbAndSecure && !NativeLadderCompiler.SupportsWifi(project.Target))
            throw new InvalidDataException("The archived RBP connection is incompatible with the board.");

        var target = BuildCenter.RestoreRbpTarget(project, id, current);
        target.ArduinoOldBootloader = metadata.NanoOldBootloader;
        target.RbpSecureTcp = profile == UsbAndSecure;
        target.RbpReaderPort = readerPort;
        target.StoreRbpProject = true;
        project.Network = target.RbpSecureTcp
            ? (target.Network ?? new ControllerNetworkSettings()) with { TcpPort = port }
            : target.Network;
        BuildCenter.SynchronizeActiveTarget(project);

        var verified = BuildCenter.PrepareNativeBuild(project, target);
        if (verified.ProjectArchiveBytes == 0 ||
            !string.Equals(verified.BuildId, expectedBuildId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The stored project does not match the running RBP build.");
        return (project, verified);
    }
}
