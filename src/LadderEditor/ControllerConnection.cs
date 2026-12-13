using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using LadderEditor.Core;
using static LadderEditor.ControllerProtocol;

namespace LadderEditor;

internal sealed record FirmwareImageTarget(ControllerTarget Profile, int MaximumBytes);
internal sealed record ControllerIdentity(string RuntimeVersion, int BytecodeVersion, ControllerLimits Limits,
    FirmwareImageTarget? ImageTarget)
{
    private static readonly System.Version Esp32ProjectArchiveVersion = new(0, 9, 0);
    public bool SupportsProjectUpload => ImageTarget is null ||
        System.Version.TryParse(RuntimeVersion.Split('-', 2)[0], out var version) && version >= Esp32ProjectArchiveVersion;
}

internal sealed class ControllerConnection : IDisposable
{
    private readonly TcpClient _client;
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _requests = new(1);
    private NetworkStream? _stream;
    private int _nextRequest;

    public ControllerConnection(IPEndPoint endpoint)
    {
        Endpoint = endpoint;
        _client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
    }

    public IPEndPoint Endpoint { get; }
    public ControllerIdentity? Identity { get; private set; }

    public async Task ConnectAsync()
    {
        using var timeout = Deadline(_closed.Token, ConnectTimeout);
        await _requests.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            await _client.ConnectAsync(Endpoint.Address, Endpoint.Port, timeout.Token).ConfigureAwait(false);
            _stream = _client.GetStream();

            var hello = await ExchangeAsync(ControllerCommand.Identify, timeout.Token).ConfigureAwait(false);
            if (!hello.ReadBoolean() || hello.ReadInt32() != ControllerProtocol.Version)
                throw new InvalidDataException("The controller uses an incompatible protocol version.");
            var runtimeVersion = hello.ReadTextString();
            var bytecodeVersion = hello.ReadInt32();
            ReadGuid(hello);
            var limits = ReadLimits(hello);
            var imageTarget = hello.PeekState() == CborReaderState.EndArray ? null : ReadImageTarget(hello);
            EndReply(hello);
            Identity = new(runtimeVersion, bytecodeVersion, limits, imageTarget);
        }
        finally { _requests.Release(); }
    }

    private static FirmwareImageTarget ReadImageTarget(CborReader reader)
    {
        if (reader.ReadStartArray() != 4 || reader.ReadTextString() != Esp32ProgramImage.Capability)
            throw new InvalidDataException("The controller advertised an unsupported program image format.");
        var profileId = reader.ReadTextString();
        var profileRevision = reader.ReadInt32();
        var maximumBytes = reader.ReadInt32();
        reader.ReadEndArray();
        if (string.IsNullOrWhiteSpace(profileId) || profileRevision <= 0 ||
            maximumBytes is < Esp32ProgramImage.HeaderSize or > MaximumFrame - 64)
            throw new InvalidDataException("The controller reported invalid program image capabilities.");
        return new(new(profileId, profileRevision), maximumBytes);
    }

    public async Task<SimulatorSnapshot> ReadAsync()
    {
        var reply = await RequestAsync(ControllerCommand.Read).ConfigureAwait(false);
        if (!reply.ReadBoolean()) throw new InvalidDataException(reply.ReadTextString());
        var status = DecodeStatus(reply);
        EndReply(reply);
        return status;
    }

    public async Task<(string? Project, string? Error)> UploadAsync()
    {
        var reply = await RequestAsync(ControllerCommand.Upload).ConfigureAwait(false);
        var success = reply.ReadBoolean();
        var text = success && Identity?.ImageTarget is not null
            ? Esp32ProjectArchive.UnpackProject(reply.ReadByteString()) : reply.ReadTextString();
        EndReply(reply);
        return success ? (text, null) : (null, text);
    }

    public async Task<LiveScalar?[]?> ReadValuesAsync(IReadOnlyList<LiveReference> references)
    {
        if (references.Count > Limits.MaximumBatchValues)
            throw new ArgumentException("The read exceeds the controller's batch limit.", nameof(references));
        var reply = await RequestAsync(ControllerCommand.ReadValues, writer => WriteReferences(writer, references)).ConfigureAwait(false);
        if (!reply.ReadBoolean())
        {
            reply.ReadTextString();
            EndReply(reply);
            return null;
        }
        if (reply.ReadStartArray() != references.Count)
            throw new InvalidDataException("The controller returned an unexpected value count.");
        var values = new LiveScalar?[references.Count];
        for (var index = 0; index < values.Length; index++)
            values[index] = ReadScalar(reply);
        reply.ReadEndArray();
        EndReply(reply);
        return values;
    }

    public async Task<string?> WriteValuesAsync(Guid revision, IReadOnlyList<LiveWrite> writes)
    {
        if (writes.Count == 0 || writes.Count > Limits.MaximumBatchValues)
            return $"Send between 1 and {Limits.MaximumBatchValues} live values per write.";
        var reply = await RequestAsync(ControllerCommand.WriteValues, writer =>
        {
            WriteGuid(writer, revision);
            WriteWrites(writer, writes);
        }).ConfigureAwait(false);
        string? error = null;
        if (!reply.ReadBoolean())
        {
            error = reply.ReadTextString();
            var index = reply.ReadInt32();
            if (index < -1 || index >= writes.Count)
                throw new InvalidDataException("The controller returned an invalid write entry.");
            if (index >= 0 && writes.Count > 1) error = $"Entry {index + 1}. {error}";
        }
        EndReply(reply);
        return error;
    }

    public Task<WatchReply> UpdateWatchAsync(Guid revision, IReadOnlyList<int> removals,
        IReadOnlyList<WatchReference> additions, int intervalMilliseconds = 100) =>
        RequestWatchAsync(ControllerCommand.UpdateWatch, writer =>
        {
            WriteGuid(writer, revision);
            writer.WriteInt32(intervalMilliseconds);
            WriteWatchHandles(writer, removals);
            WriteWatchReferences(writer, additions);
        });

    public Task<WatchReply> ReadChangesAsync() => RequestWatchAsync(ControllerCommand.ReadChanges);

    private async Task<WatchReply> RequestWatchAsync(ControllerCommand command, Action<CborWriter>? write = null)
    {
        var reply = await RequestAsync(command, write).ConfigureAwait(false);
        WatchReply result = reply.ReadBoolean()
            ? new(DecodeStatus(reply), ReadWatchValues(reply, Limits.MaximumWatches))
            : new(null, [], reply.ReadTextString());
        EndReply(reply);
        return result;
    }

    private ControllerLimits Limits => Identity?.Limits ?? DefaultLimits;

    public async Task<string?> ExecuteAsync(ControllerCommand command, string? value = null, Guid targetId = default)
    {
        Action<CborWriter>? arguments = command switch
        {
            ControllerCommand.Download => writer =>
            {
                WriteGuid(writer, targetId);
                writer.WriteTextString(value ?? "");
            },
            ControllerCommand.VerifyOnlineChange or ControllerCommand.ApplyOnlineChange =>
                writer => writer.WriteTextString(value ?? ""),
            _ => null
        };
        return await SendCommandAsync(command, arguments).ConfigureAwait(false);
    }

    public Task<string?> DownloadImageAsync(Guid expectedRevision, ReadOnlyMemory<byte> image)
    {
        if (Identity?.ImageTarget is not { } target || image.Length > target.MaximumBytes)
            throw new InvalidDataException("The controller cannot accept this program image.");
        return SendCommandAsync(ControllerCommand.Download, writer =>
        {
            WriteGuid(writer, expectedRevision);
            writer.WriteByteString(image.Span);
        });
    }

    public Task<string?> SetMomentaryButtonAsync(Guid revision, Guid instructionId, Guid leaseId, bool held,
        CancellationToken beforeSend = default) =>
        SendCommandAsync(ControllerCommand.SetMomentaryButton, writer =>
        {
            WriteGuid(writer, revision);
            WriteGuid(writer, instructionId);
            WriteGuid(writer, leaseId);
            writer.WriteBoolean(held);
        }, beforeSend);

    private async Task<string?> SendCommandAsync(ControllerCommand command, Action<CborWriter>? arguments,
        CancellationToken beforeSend = default)
    {
        var reply = await RequestAsync(command, arguments, beforeSend).ConfigureAwait(false);
        var error = reply.ReadBoolean() ? null : reply.ReadTextString();
        EndReply(reply);
        return error;
    }

    private async Task<CborReader> RequestAsync(ControllerCommand command, Action<CborWriter>? write = null,
        CancellationToken beforeSend = default)
    {
        using var timeout = Deadline(_closed.Token, ReplyTimeout);
        using var queued = beforeSend.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, beforeSend) : null;
        await _requests.WaitAsync(queued?.Token ?? timeout.Token).ConfigureAwait(false);
        try
        {
            beforeSend.ThrowIfCancellationRequested();
            // Once sent, consume the reply before letting another exchange use the stream.
            return await ExchangeAsync(command, timeout.Token, write).ConfigureAwait(false);
        }
        finally { _requests.Release(); }
    }

    private async Task<CborReader> ExchangeAsync(ControllerCommand command, CancellationToken token, Action<CborWriter>? write = null)
    {
        var stream = _stream ?? throw new InvalidOperationException("Connect to the controller first.");
        var id = unchecked(++_nextRequest);
        var request = new CborWriter();
        request.WriteStartArray(RequestLength(command));
        request.WriteInt32(id);
        request.WriteInt32((int)command);
        write?.Invoke(request);
        request.WriteEndArray();
        await SendAsync(stream, request.Encode(), token).ConfigureAwait(false);
        var reply = await ReceiveAsync(stream, token).ConfigureAwait(false);
        if (reply.ReadStartArray() is not >= 2 || reply.ReadInt32() != id)
            throw new InvalidDataException("The controller reply does not match its request.");
        return reply;
    }

    public void Dispose()
    {
        _closed.Cancel();
        _client.Dispose();
        _requests.Wait();
        _stream?.Dispose();
        _closed.Dispose();
        _requests.Release();
    }
}
