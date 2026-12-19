using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Rbp.Client;

public sealed partial class Connection
{
    private byte[]? _verifiedBuild;

    /// <summary>Verify the build before reading. A remote peer advertising
    /// engineering services cannot elevate an ordinary reader connection.</summary>
    public bool SupportsEngineeringReads => !_disposed &&
        (IsSecureEngineering || Serial && _stream is not (NetworkStream or SslStream)) &&
        _peer is { SupportsBuildId: true } && (_services & 0x400) != 0;

    // Match READ_PROJECT on the 128-byte Lite profile without relaxing exact chunk validation.
    private int ProjectChunk => _maxReply == 128 ? 96 : 192;
    public bool SupportsProjectUpload => SupportsEngineeringReads && (_services & 0x4000) != 0 &&
        _maxReply >= 29 + ProjectChunk;

    /// <summary>Read the reported firmware ID without authorizing compiled-slot access.</summary>
    public async Task<string> ReadBuildIdAsync(CancellationToken token) =>
        Convert.ToHexStringLower(await ReadBuildHashAsync(token).ConfigureAwait(false));

    private Task<byte[]> ReadBuildHashAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_peer == null) throw new InvalidOperationException("Open a connection first.");
        if (!_peer.SupportsBuildId)
            throw new InvalidDataException("This firmware cannot report its build ID. Download a compatible build first.");
        return RequestAsync(10, 0, null, r =>
        {
            Begin(r, 1);
            var bytes = r.ReadByteString();
            if (bytes.Length != 32) throw new InvalidDataException("The controller returned an invalid build ID.");
            r.ReadEndArray();
            return bytes;
        }, token);
    }

    /// <summary>Require the controller's exact 32-byte firmware build ID on this session.
    /// A project or catalog match alone cannot verify compiled slot numbers.</summary>
    public async Task VerifyBuildAsync(string expectedBuildId, CancellationToken token)
    {
        _verifiedBuild = null;
        if (expectedBuildId is not { Length: 64 } || !expectedBuildId.All(Uri.IsHexDigit))
            throw new ArgumentException("The expected build ID must contain 64 hexadecimal digits.", nameof(expectedBuildId));

        var expected = Convert.FromHexString(expectedBuildId);
        var actual = await ReadBuildHashAsync(token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new InvalidDataException("The controller is running a different build. Download the selected build before monitoring.");
        _verifiedBuild = expected;
    }

    /// <summary>Recover an opaque archive over USB or paired Secure TCP. The caller
    /// validates its contents and build identity before opening it as a project.</summary>
    public async Task<byte[]> ReadProjectArchiveAsync(int maximumBytes, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_peer == null) throw new InvalidOperationException("Open a connection first.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (!SupportsProjectUpload)
            throw new InvalidDataException("Upload requires an archived project on USB or paired Secure TCP.");

        // Grow only for data actually received. Never allocate based solely
        // on a remote length or carry partially read bytes across sessions.
        using var archive = new MemoryStream();
        uint total = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            var offset = (uint)archive.Length;
            var chunk = await RequestAsync(15, 1, w => w.WriteUInt32(offset), r =>
            {
                Begin(r, 3);
                var length = r.ReadUInt32();
                if (length == 0 || length > maximumBytes || length > Array.MaxLength)
                    throw new InvalidDataException("The controller returned an invalid project archive size.");
                if (total != 0 && total != length || r.ReadUInt32() != offset)
                    throw new InvalidDataException("The project archive size or offset changed during upload.");
                total = length;
                var bytes = r.ReadByteString();
                r.ReadEndArray();
                if (bytes.Length != Math.Min((uint)ProjectChunk, total - offset))
                    throw new InvalidDataException("The controller returned an incomplete or oversized project chunk.");
                return bytes;
            }, token).ConfigureAwait(false);
            archive.Write(chunk);
        }
        while (archive.Length < total);
        return archive.ToArray();
    }

    /// <summary>Read locally compiled slots over the engineering link. These tags never enter the public
    /// directory and cannot be reused as READ or WATCH bindings.</summary>
    public async Task<ReadBatch> ReadEngineeringAsync(Tag[] tags, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (_peer == null) throw new InvalidOperationException("Open a connection first.");
        if (!SupportsEngineeringReads)
            throw new InvalidDataException("Engineering reads require USB or paired Secure TCP with compatible firmware.");
        if (_verifiedBuild is not { } build)
            throw new InvalidOperationException("Verify the controller build on this connection before reading engineering slots.");
        if (tags.Length == 0 || tags.Length > _peer.Batch)
            throw new ArgumentException($"Choose 1 to {_peer.Batch} distinct engineering slots.", nameof(tags));
        var selection = tags.ToArray();
        if (selection.Any(t => t == null || t.Type is not (Scalar.BOOL or Scalar.DINT or Scalar.UDINT or Scalar.REAL) ||
                ReferenceEquals(t, _slots.GetValueOrDefault(t.Slot))) ||
            selection.DistinctBy(t => t.Slot).Count() != selection.Length)
            throw new ArgumentException("Choose distinct locally compiled BOOL, DINT, UDINT or REAL slots.", nameof(tags));

        try
        {
            return await RequestAsync(11, 2, w =>
            {
                w.WriteByteString(build);
                w.WriteStartArray(selection.Length);
                foreach (var tag in selection) w.WriteUInt32(tag.Slot);
                w.WriteEndArray();
            }, r => Snapshot(r, selection), token).ConfigureAwait(false);
        }
        catch
        {
            _verifiedBuild = null;
            throw;
        }
    }
}
