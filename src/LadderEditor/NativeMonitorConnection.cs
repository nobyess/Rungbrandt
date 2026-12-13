using System.Formats.Cbor;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using LadderEditor.Core;
using Microsoft.Win32.SafeHandles;

namespace LadderEditor;

internal sealed record NativeMonitorStatus(SimulatorMode Mode, uint ScanCount)
{
    public bool Faulted => Mode == SimulatorMode.Fault;
    public bool Running => Mode == SimulatorMode.Run;
}

internal sealed record NativeMonitorDiagnostics(uint UptimeMs, uint PeakScanUs, uint MaxMonitorGapMs,
    uint ScanOverruns, uint PartialFrameTimeouts);

internal sealed class NativeProgramMismatchException() :
    IOException("The controller is running a different build. Flash the selected build before connecting.");

internal sealed class NativeMonitorUnavailableException(string port) :
    TimeoutException($"No native monitor answered on {port}. Check the COM port and flash the selected build.");

internal sealed class NativeMonitorConnection : IDisposable
{
    public const int MaximumValues = NativeMonitorAdapter.MaximumValues;
    private const int UsbReadAttempts = 3;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HandshakeAttempt = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(1);

    private enum FrameState { FirstSync, SecondSync, Length, Payload }

    private sealed class MonitorRequestTimeoutException(string message) : TimeoutException(message);

    private readonly Func<byte[], CancellationToken, ValueTask<int>> _read;
    private readonly Func<byte[], CancellationToken, ValueTask> _write;
    private readonly Action _close;
    private readonly bool _usb;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
    private readonly SemaphoreSlim _requests = new(1);
    private readonly byte[] _input = new byte[NativeMonitorAdapter.MaximumFrame];
    private readonly byte[] _payload = new byte[NativeMonitorAdapter.MaximumFrame];
    private int _inputOffset;
    private int _inputCount;
    private FrameState _frameState;
    private int _frameLength;
    private int _frameOffset;
    private ushort _sequence;
    private int _disposed;
    private NativeMonitorStatus _status = new(SimulatorMode.Stop, 0);

    private NativeMonitorConnection(string port, bool usb, Func<byte[], CancellationToken, ValueTask<int>> read,
        Func<byte[], CancellationToken, ValueTask> write, Action close)
    {
        Port = port;
        _usb = usb;
        _read = read;
        _write = write;
        _close = close;
        _closed = _lifetime.Token;
    }

    public string Port { get; }
    public string BuildId { get; private set; } = "";
    public byte MonitorVersion { get; private set; }
    public int ProjectArchiveLength { get; private set; }
    public bool SupportsProjectUpload => ProjectArchiveLength > 0;
    public bool SupportsRunStop => MonitorVersion >= NativeMonitorAdapter.RunStopVersion;
    public bool SupportsSystemTags => MonitorVersion >= NativeMonitorAdapter.SystemTagsVersion;
    public bool SupportsDiagnostics => MonitorVersion >= NativeMonitorAdapter.DiagnosticsVersion;
    public NativeMonitorStatus Status => Volatile.Read(ref _status);
    private string MonitorName => _usb ? "USB monitor" : "TCP monitor";

    public static Task<NativeMonitorConnection> ConnectAsync(string port, string? expectedBuildId,
        CancellationToken cancellationToken = default, bool afterDownload = false)
    {
        port = port.Trim();
        if (!port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            !ushort.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
            throw new ArgumentException("Choose the controller's COM port before connecting.", nameof(port));
        if (expectedBuildId is not null) ValidateBuildId(expectedBuildId);
        port = $"COM{number}";

        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("USB monitoring requires Windows COM ports.");
            var handle = afterDownload
                ? await ControllerSetupSerial.OpenAfterFlashAsync(port, cancellationToken).ConfigureAwait(false)
                : ControllerSetupSerial.Open(port, returnAvailableBytes: true);
            var transport = new WindowsMonitorPort(port, handle);
            var connection = new NativeMonitorConnection(port, usb: true, transport.ReadAsync, transport.WriteAsync, transport.Dispose);
            try
            {
                await connection.IdentifyAsync(expectedBuildId, cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }, cancellationToken);
    }

    public static async Task<NativeMonitorConnection> ConnectAsync(IPEndPoint endpoint, string? expectedBuildId,
        CancellationToken cancellationToken = default)
    {
        if (expectedBuildId is not null) ValidateBuildId(expectedBuildId);
        cancellationToken.ThrowIfCancellationRequested();
        var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        NativeMonitorConnection? connection = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ConnectTimeout);
            try
            {
                await client.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The native TCP monitor at {endpoint} did not accept the connection in time.");
            }

            var stream = client.GetStream();
            connection = new(endpoint.ToString(), usb: false, ReadAsync,
                (data, token) => stream.WriteAsync(data.AsMemory(), token), client.Dispose);
            await connection.IdentifyAsync(expectedBuildId, cancellationToken).ConfigureAwait(false);
            return connection;

            async ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException($"The native TCP monitor at {endpoint} closed the connection.");
                return count;
            }
        }
        catch
        {
            if (connection is not null) connection.Dispose();
            else client.Dispose();
            throw;
        }
    }

    private static void ValidateBuildId(string expectedBuildId)
    {
        if (!IsBuildId(expectedBuildId))
            throw new ArgumentException("Build the selected target before connecting.", nameof(expectedBuildId));
    }

    private static bool IsBuildId(string buildId) => buildId.Length == 64 && buildId.All(Uri.IsHexDigit);

    public Task ReidentifyAsync(string expectedBuildId, CancellationToken cancellationToken = default)
    {
        ValidateBuildId(expectedBuildId);
        return RequestAsync(token => RefreshIdentityAsync(expectedBuildId, token),
            $"The {MonitorName} on {Port} did not answer the identity check.", cancellationToken);
    }

    public Task<NativeMonitorDiagnostics> ReadDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsDiagnostics)
            throw new InvalidOperationException("The controller does not report monitor timing.");
        return ReadWithRetriesAsync(ReadDiagnosticsReplyAsync, "diagnostics request", cancellationToken);
    }

    public async Task<LiveScalar?[]> ReadAsync(IReadOnlyList<ushort> slots, CancellationToken cancellationToken = default)
    {
        if (slots.Count > MaximumValues) throw new ArgumentOutOfRangeException(nameof(slots), $"Read at most {MaximumValues} slots at once.");
        var selected = slots.ToArray();
        return await ReadWithRetriesAsync(token => ReadBatchAsync(selected, token), "read request", cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> ReadProjectArchiveAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsProjectUpload)
            throw new InvalidOperationException("The controller has no editable project archive.");
        cancellationToken.ThrowIfCancellationRequested();

        var archive = new byte[ProjectArchiveLength];
        for (var offset = 0; offset < archive.Length;)
        {
            var destination = archive.AsMemory(offset, Math.Min(NativeMonitorAdapter.MaximumProjectChunk, archive.Length - offset));
            var length = await ReadWithRetriesAsync(token => ReadProjectChunkAsync(offset, destination, token),
                "project read request", cancellationToken).ConfigureAwait(false);
            offset += length;
        }
        return archive;
    }

    private async Task<T> ReadWithRetriesAsync<T>(Func<CancellationToken, ValueTask<T>> read, string requestName,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Reads can be retried with a fresh sequence. Writes may already have been applied.
                return await RequestAsync(read, $"The {MonitorName} on {Port} did not answer the {requestName}.",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MonitorRequestTimeoutException error) when (_usb && !_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                if (attempt == UsbReadAttempts)
                    throw new TimeoutException($"The {MonitorName} on {Port} did not answer {UsbReadAttempts} consecutive {requestName}s.", error);
            }
        }
    }

    public async Task<string?> WriteAsync(ushort slot, LiveScalar? value, bool toggle, int? bit,
        CancellationToken cancellationToken = default)
    {
        if (bit is < 0 or > 31) return "Choose a fixed DINT bit from 0 to 31.";
        if (toggle && value is not null) return "A toggle does not take a value.";

        uint raw = 0;
        if (!toggle)
        {
            if (value is { Kind: ValueKind.Boolean } boolean) raw = boolean.Boolean ? 1u : 0u;
            else if (bit is null && value is { Kind: ValueKind.SignedInteger, Signed: >= int.MinValue and <= int.MaxValue } integer)
                raw = unchecked((uint)integer.Signed);
            else if (bit is null && value is { Kind: ValueKind.Real, Bits: 32 } real && float.IsFinite(real.Single))
                raw = BitConverter.SingleToUInt32Bits(real.Single);
            else return bit.HasValue ? "Enter a BOOL value for the fixed DINT bit." : "Enter a valid BOOL, DINT, or REAL value.";
        }

        var operation = bit.HasValue ? (toggle ? NativeMonitorAdapter.ToggleBit : NativeMonitorAdapter.SetBit) :
            (toggle ? NativeMonitorAdapter.ToggleValue : NativeMonitorAdapter.SetValue);
        return await RequestAsync(token => WriteValueAsync(slot, operation, raw, bit, token),
            $"The {MonitorName} on {Port} did not confirm the write. Check the live value before trying again.",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> SetMomentaryButtonAsync(ushort slot, uint lease, bool held, CancellationToken beforeSend,
        CancellationToken cancellationToken = default) =>
        RequestAsync(async token =>
        {
            var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.ButtonLease, 3, token, writer =>
            {
                writer.WriteUInt32(slot);
                writer.WriteUInt32(held ? 1u : 0u);
                writer.WriteUInt32(lease);
            }).ConfigureAwait(false);
            return ReadWriteResult(reader, status, button: true);
        }, $"The {MonitorName} on {Port} did not confirm the button request.", cancellationToken, beforeSend);

    public Task<string?> SetModeAsync(SimulatorMode mode, CancellationToken cancellationToken = default)
    {
        if (!SupportsRunStop) return Task.FromResult<string?>("Flash the current native firmware to enable Run and Stop.");
        if (mode is not (SimulatorMode.Run or SimulatorMode.Stop))
            return Task.FromResult<string?>("Choose Run or Stop.");

        var command = mode == SimulatorMode.Run ? NativeMonitorAdapter.ModeRun : NativeMonitorAdapter.ModeStop;
        return RequestAsync(async token =>
        {
            var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.SetMode, 1, token,
                writer => writer.WriteUInt32((uint)command)).ConfigureAwait(false);
            return ReadCommandResult(reader, status, static result => result switch
            {
                NativeMonitorAdapter.WriteAccepted => null,
                NativeMonitorAdapter.WriteInvalid => "The controller rejected the requested mode.",
                NativeMonitorAdapter.WriteFaulted => "The controller is faulted. Reset it before changing modes.",
                _ => throw new InvalidDataException("The controller returned an unknown mode result.")
            });
        }, $"The {MonitorName} on {Port} did not confirm the requested mode.", cancellationToken);
    }

    private async Task<T> RequestAsync<T>(Func<CancellationToken, ValueTask<T>> request, string timeoutMessage,
        CancellationToken cancellationToken, CancellationToken beforeSend = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_closed, cancellationToken);
        using var queued = beforeSend.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, beforeSend) : null;
        await _requests.WaitAsync(queued?.Token ?? lifetime.Token).ConfigureAwait(false);
        try
        {
            return _usb ? await Task.Run(SendAsync, lifetime.Token).ConfigureAwait(false)
                : await SendAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !_closed.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new MonitorRequestTimeoutException(timeoutMessage);
        }
        finally { _requests.Release(); }

        async Task<T> SendAsync()
        {
            beforeSend.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            lifetime.CancelAfter(RequestTimeout);
            return await request(lifetime.Token).ConfigureAwait(false);
        }
    }

    private async Task IdentifyAsync(string? expectedBuildId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(IdentifyTimeout);
        while (!deadline.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            if (_usb) attempt.CancelAfter(HandshakeAttempt);
            try
            {
                await RefreshIdentityAsync(expectedBuildId, attempt.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (_usb) throw new NativeMonitorUnavailableException(Port);
        throw new TimeoutException($"No native monitor answered on {Port}. Check the Wi-Fi address and port and flash the selected build.");
    }

    private async ValueTask<NativeMonitorStatus> RefreshIdentityAsync(string? expectedBuildId, CancellationToken token)
    {
        var (reader, status, legacyStatus) = await ExchangeAsync(NativeMonitorAdapter.Identify, 0, token).ConfigureAwait(false);
        var (version, buildId, projectArchiveLength) = ReadIdentity(reader, legacyStatus);
        if (version == 1)
            throw new InvalidDataException("The controller is running an older read-only monitor. Build and flash the selected target to enable live value writes.");
        if (version is not (NativeMonitorAdapter.LegacyVersion or NativeMonitorAdapter.RunStopVersion or
            NativeMonitorAdapter.SystemTagsVersion or NativeMonitorAdapter.ProjectArchiveVersion or NativeMonitorAdapter.DiagnosticsVersion))
            throw new InvalidDataException("The controller uses a different monitor protocol version. Build and flash the selected target before connecting.");
        if (!IsBuildId(buildId))
            throw new InvalidDataException("The controller returned an invalid monitor build ID.");
        if (expectedBuildId is not null && !buildId.Equals(expectedBuildId, StringComparison.OrdinalIgnoreCase))
            throw new NativeProgramMismatchException();
        BuildId = buildId;
        MonitorVersion = (byte)version;
        ProjectArchiveLength = projectArchiveLength;
        Volatile.Write(ref _status, status);
        return status;
    }

    private async ValueTask<NativeMonitorDiagnostics> ReadDiagnosticsReplyAsync(CancellationToken token)
    {
        var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.ReadDiagnostics, 0, token).ConfigureAwait(false);
        NativeMonitorDiagnostics? diagnostics = null;
        ParseReply(() =>
        {
            if (reader.ReadStartArray() != 5)
                throw new InvalidDataException("The controller returned an invalid monitor diagnostics reply.");
            diagnostics = new(reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
            reader.ReadEndArray();
            EndReply(reader);
        });
        Volatile.Write(ref _status, status);
        return diagnostics!;
    }

    private async ValueTask<int> ReadProjectChunkAsync(int offset, Memory<byte> destination, CancellationToken token)
    {
        var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.ReadProject, 1, token,
            writer => writer.WriteUInt32((uint)offset)).ConfigureAwait(false);
        ParseReply(() =>
        {
            if (!reader.TryReadByteString(destination.Span, out var count) || count != destination.Length)
                throw new InvalidDataException("The controller returned an unexpected project archive chunk size.");
            EndReply(reader);
        });
        Volatile.Write(ref _status, status);
        return destination.Length;
    }

    private async ValueTask<LiveScalar?[]> ReadBatchAsync(ushort[] slots, CancellationToken token)
    {
        var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.ReadValues, 1, token, writer =>
        {
            writer.WriteStartArray(slots.Length);
            foreach (var slot in slots) writer.WriteUInt32(slot);
            writer.WriteEndArray();
        }).ConfigureAwait(false);
        var values = new LiveScalar?[slots.Length];
        ParseReply(() =>
        {
            if (reader.ReadStartArray() != values.Length)
                throw new InvalidDataException("The controller returned an unexpected number of values.");
            for (var index = 0; index < values.Length; index++) values[index] = ReadValue(reader);
            reader.ReadEndArray();
            EndReply(reader);
        });
        Volatile.Write(ref _status, status);
        return values;
    }

    private async ValueTask<string?> WriteValueAsync(ushort slot, int operation, uint raw, int? bit, CancellationToken token)
    {
        var (reader, status, _) = await ExchangeAsync(NativeMonitorAdapter.WriteValue, bit.HasValue ? 4 : 3, token, writer =>
        {
            writer.WriteUInt32(slot);
            writer.WriteUInt32((uint)operation);
            writer.WriteUInt32(raw);
            if (bit is int index) writer.WriteUInt32((uint)index);
        }).ConfigureAwait(false);
        return ReadWriteResult(reader, status, button: false);
    }

    private string? ReadWriteResult(CborReader reader, NativeMonitorStatus status, bool button) =>
        ReadCommandResult(reader, status, result => result switch
        {
            NativeMonitorAdapter.WriteAccepted => null,
            NativeMonitorAdapter.WriteUnavailable => button ? "Choose a momentary button in the loaded program." :
                "The selected tag cannot be written on the controller.",
            NativeMonitorAdapter.WriteInvalid => button ? "The button hold ended or is already held. Release it and press again." :
                "The controller rejected the tag value or operation.",
            NativeMonitorAdapter.WriteFaulted => button ? "The controller is faulted. Momentary buttons are unavailable." :
                "The controller is faulted. Live writes are unavailable.",
            _ => throw new InvalidDataException("The controller returned an unknown write result.")
        });

    private string? ReadCommandResult(CborReader reader, NativeMonitorStatus status, Func<uint, string?> readResult)
    {
        string? error = null;
        ParseReply(() =>
        {
            error = readResult(reader.ReadUInt32());
            EndReply(reader);
        });
        Volatile.Write(ref _status, status);
        return error;
    }

    private async ValueTask<(CborReader Reader, NativeMonitorStatus Status, bool LegacyStatus)> ExchangeAsync(int command,
        int argumentCount, CancellationToken token, Action<CborWriter>? writeArguments = null)
    {
        token.ThrowIfCancellationRequested();
        var sequence = unchecked(++_sequence);
        var frame = EncodeRequest(sequence, command, argumentCount, writeArguments);
        // USB may emit an incomplete reply during a reset. TCP preserves its
        // stream cursor so the next request can discard a late, complete reply.
        if (_usb) _frameState = FrameState.FirstSync;
        try { await _write(frame, token).ConfigureAwait(false); }
        catch when (!_usb)
        {
            // A failed TCP write may have sent only part of the frame. Close
            // the stream before another request can be appended to those bytes.
            Dispose();
            throw;
        }

        while (true)
        {
            var payload = await ReadFrameAsync(token).ConfigureAwait(false);
            if (ReadReply(payload, sequence, command, command == NativeMonitorAdapter.Identify ? 0u : MonitorVersion) is { } reply)
                return reply;
        }
    }

    internal static byte[] EncodeRequest(ushort sequence, int command, int argumentCount, Action<CborWriter>? writeArguments = null)
    {
        var request = new CborWriter();
        request.WriteStartArray(2 + argumentCount);
        request.WriteUInt32(sequence);
        request.WriteUInt32((uint)command);
        writeArguments?.Invoke(request);
        request.WriteEndArray();
        var frame = new byte[3 + request.BytesWritten];
        frame[0] = NativeMonitorAdapter.SyncFirst;
        frame[1] = NativeMonitorAdapter.SyncSecond;
        frame[2] = checked((byte)request.BytesWritten);
        request.Encode(frame.AsSpan(3));
        return frame;
    }

    internal static (uint Version, string BuildId)? ReadIdentityReply(ReadOnlyMemory<byte> payload, ushort sequence)
    {
        if (ReadReply(payload, sequence, NativeMonitorAdapter.Identify) is not { } reply) return null;
        var (version, buildId, _) = ReadIdentity(reply.Reader, reply.LegacyStatus);
        return (version, buildId);
    }

    private static (CborReader Reader, NativeMonitorStatus Status, bool LegacyStatus)? ReadReply(ReadOnlyMemory<byte> payload,
        ushort sequence, int command, uint version = 0)
    {
        var reader = new CborReader(payload);
        NativeMonitorStatus? status = null;
        var legacyStatus = false;
        ParseReply(() =>
        {
            if (reader.ReadStartArray() != 5) throw new InvalidDataException("The controller returned an invalid monitor reply.");
            if (reader.ReadUInt32() != sequence) return;
            if (reader.ReadUInt32() != command) throw new InvalidDataException("The controller returned the wrong monitor command.");
            legacyStatus = reader.PeekState() == CborReaderState.Boolean;
            ValidateStatusFormat(version, legacyStatus);
            var mode = legacyStatus ? (reader.ReadBoolean() ? SimulatorMode.Fault : SimulatorMode.Run) : reader.ReadUInt32() switch
            {
                NativeMonitorAdapter.ModeStop => SimulatorMode.Stop,
                NativeMonitorAdapter.ModeRun => SimulatorMode.Run,
                NativeMonitorAdapter.ModeFault => SimulatorMode.Fault,
                _ => throw new InvalidDataException("The controller returned an unknown mode.")
            };
            status = new(mode, reader.ReadUInt32());
        });
        return status is not null ? (reader, status, legacyStatus) : null;
    }

    private static (uint Version, string BuildId, int ProjectArchiveLength) ReadIdentity(CborReader reader, bool legacyStatus)
    {
        var result = (Version: 0u, BuildId: "", ProjectArchiveLength: 0);
        ParseReply(() =>
        {
            var fields = reader.ReadStartArray();
            if (fields is not (2 or 3)) throw new InvalidDataException("The controller returned an invalid monitor identity.");
            var version = reader.ReadUInt32();
            var buildId = reader.ReadTextString();
            var hasArchiveField = version is NativeMonitorAdapter.ProjectArchiveVersion or NativeMonitorAdapter.DiagnosticsVersion;
            if (fields != (hasArchiveField ? 3 : 2))
                throw new InvalidDataException("The controller returned an invalid monitor identity.");
            var projectArchiveLength = hasArchiveField ? reader.ReadUInt32() : 0;
            if (projectArchiveLength > NativeProjectArchive.MaximumCompressedBytes)
                throw new InvalidDataException("The controller reported a project archive that exceeds the maximum upload size.");
            reader.ReadEndArray();
            EndReply(reader);
            ValidateStatusFormat(version, legacyStatus);
            result = (version, buildId, (int)projectArchiveLength);
        });
        return result;
    }

    private static void ValidateStatusFormat(uint version, bool legacyStatus)
    {
        if (version == NativeMonitorAdapter.LegacyVersion && !legacyStatus || version >= NativeMonitorAdapter.RunStopVersion && legacyStatus)
            throw new InvalidDataException("The controller returned a status format that does not match its monitor version.");
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken token)
    {
        while (true)
        {
            var octet = await ReadByteAsync(token).ConfigureAwait(false);
            switch (_frameState)
            {
                case FrameState.FirstSync:
                    if (octet == NativeMonitorAdapter.SyncFirst) _frameState = FrameState.SecondSync;
                    break;
                case FrameState.SecondSync:
                    if (octet == NativeMonitorAdapter.SyncSecond) _frameState = FrameState.Length;
                    else if (octet != NativeMonitorAdapter.SyncFirst) _frameState = FrameState.FirstSync;
                    break;
                case FrameState.Length:
                    if (octet is > 0 and <= NativeMonitorAdapter.MaximumFrame)
                    {
                        _frameLength = octet;
                        _frameOffset = 0;
                        _frameState = FrameState.Payload;
                    }
                    else _frameState = FrameState.FirstSync;
                    break;
                case FrameState.Payload:
                    _payload[_frameOffset++] = octet;
                    if (_frameOffset != _frameLength) break;
                    _frameState = FrameState.FirstSync;
                    return _payload.AsMemory(0, _frameLength);
            }
        }
    }

    private async ValueTask<byte> ReadByteAsync(CancellationToken token)
    {
        while (_inputOffset == _inputCount)
        {
            token.ThrowIfCancellationRequested();
            _inputCount = await _read(_input, token).ConfigureAwait(false);
            _inputOffset = 0;
        }
        return _input[_inputOffset++];
    }

    private static LiveScalar? ReadValue(CborReader reader)
    {
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
            return null;
        }
        if (reader.ReadStartArray() != 2) throw new InvalidDataException("The controller returned an invalid monitor value.");
        var kind = reader.ReadUInt32();
        var raw = reader.ReadUInt64();
        reader.ReadEndArray();
        return kind switch
        {
            0 when raw <= 1 => LiveScalar.FromBoolean(raw != 0),
            1 => LiveScalar.FromSigned(unchecked((long)raw)),
            2 => LiveScalar.FromUnsigned(raw),
            3 when raw <= uint.MaxValue => LiveScalar.FromSingle(BitConverter.UInt32BitsToSingle((uint)raw)),
            4 => LiveScalar.FromDouble(BitConverter.UInt64BitsToDouble(raw)),
            _ => throw new InvalidDataException("The controller returned an unknown monitor value type.")
        };
    }

    private static void EndReply(CborReader reader)
    {
        reader.ReadEndArray();
        if (reader.BytesRemaining != 0) throw new InvalidDataException("Unexpected data after the native monitor reply.");
    }

    private static void ParseReply(Action read)
    {
        try { read(); }
        catch (Exception error) when (error is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("The controller returned an invalid monitor reply.", error);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _close();
        _lifetime.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsMonitorPort(string port, SafeFileHandle handle) : IDisposable
    {
        public ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!ControllerSetupSerial.ReadFile(handle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero))
                throw ControllerSetupSerial.PortError("read from", port);
            return ValueTask.FromResult((int)read);
        }

        public ValueTask WriteAsync(byte[] buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!ControllerSetupSerial.WriteFile(handle, buffer, (uint)buffer.Length, out var written, IntPtr.Zero))
                throw ControllerSetupSerial.PortError("write to", port);
            if (written != buffer.Length)
            {
                if (written == 0) token.ThrowIfCancellationRequested();
                throw new TimeoutException($"Sending the monitor request to {port} timed out after {written} of {buffer.Length} bytes.");
            }
            return ValueTask.CompletedTask;
        }

        public void Dispose() => handle.Dispose();
    }
}
