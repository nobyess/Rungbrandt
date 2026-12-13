using System.Diagnostics;
using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LadderEditor.Core;
using static LadderEditor.ControllerProtocol;

namespace LadderEditor;

internal sealed class SimulatorTransport : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    private readonly SimulatorRuntime _runtime;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new();
    private readonly object _connections = new();
    private readonly Task _server;
    private int _connectedClients;

    public SimulatorTransport(SimulatorRuntime runtime)
    {
        _runtime = runtime;
        _listener.Start(DefaultLimits.MaximumClients);
        Endpoint = (IPEndPoint)_listener.LocalEndpoint;
        _server = Task.Run(ServeAsync);
    }

    public IPEndPoint Endpoint { get; }

    private async Task ServeAsync()
    {
        var lifetime = _closed.Token;
        var clients = new Task[DefaultLimits.MaximumClients];
        Array.Fill(clients, Task.CompletedTask);
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var slot = Array.FindIndex(clients, task => task.IsCompleted);
                if (slot < 0)
                {
                    var finished = await Task.WhenAny(clients).WaitAsync(lifetime).ConfigureAwait(false);
                    slot = Array.IndexOf(clients, finished);
                }
                await clients[slot].ConfigureAwait(false);
                var client = await _listener.AcceptTcpClientAsync(lifetime).ConfigureAwait(false);
                clients[slot] = ServeClientAsync(client, lifetime);
            }
        }
        catch (Exception ex) when (lifetime.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException or InvalidOperationException) { }
        finally
        {
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task ServeClientAsync(TcpClient client, CancellationToken lifetime)
    {
        using var connection = client;
        var connected = false;
        try
        {
            connection.NoDelay = true;
            using var stream = connection.GetStream();
            lock (_connections)
            {
                _connectedClients++;
                connected = true;
            }
            var watch = new WatchSession();
            while (!lifetime.IsCancellationRequested)
            {
                using var timeout = Deadline(lifetime, IdleTimeout);
                var request = await ReceiveAsync(stream, timeout.Token).ConfigureAwait(false);
                var reply = Process(request, watch);
                await SendAsync(stream, reply, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or
            OperationCanceledException or CborContentException or InvalidOperationException or OverflowException) { }
        finally
        {
            if (connected)
            {
                lock (_connections)
                    if (--_connectedClients == 0) _runtime.Stop();
            }
        }
    }

    private byte[] Process(CborReader request, WatchSession watch)
    {
        var count = request.ReadStartArray();
        if (count is not >= 2) throw new InvalidDataException("Invalid simulator request.");
        var id = request.ReadInt32();
        var command = (ControllerCommand)request.ReadInt32();
        if (count != RequestLength(command)) throw new InvalidDataException("Invalid simulator arguments.");
        if (count == 2) EndRequest(request);

        var reply = new CborWriter();
        switch (command)
        {
            case ControllerCommand.Identify:
                Header(true, 7);
                reply.WriteInt32(ControllerProtocol.Version);
                reply.WriteTextString(SimulatorRuntime.RuntimeVersion);
                reply.WriteInt32(SimulatorRuntime.BytecodeVersion);
                WriteGuid(reply, _runtime.Revision);
                WriteLimits(reply, DefaultLimits);
                break;
            case ControllerCommand.Read:
            {
                var status = _runtime.Status();
                watch.Synchronize(status);
                Header(true, 3);
                EncodeStatus(reply, status);
                break;
            }
            case ControllerCommand.Upload:
                if (_runtime.Upload() is { } project)
                {
                    Header(true, 3);
                    reply.WriteTextString(project);
                }
                else Error("Download a project to the controller before uploading.");
                break;
            case ControllerCommand.ReadValues:
            {
                var references = ReadReferences(request, DefaultLimits.MaximumBatchValues);
                EndRequest(request);
                var (_, values) = _runtime.ReadLive(references);
                Header(true, 3);
                reply.WriteStartArray(values.Length);
                foreach (var value in values) WriteScalar(reply, value);
                reply.WriteEndArray();
                break;
            }
            case ControllerCommand.WriteValues:
            {
                var revision = ReadGuid(request);
                var writes = ReadWrites(request);
                EndRequest(request);
                if (_runtime.TryWriteValues(revision, writes, out var failedIndex, out var error)) Header(true, 2);
                else
                {
                    Header(false, 4);
                    reply.WriteTextString(error);
                    reply.WriteInt32(failedIndex);
                }
                break;
            }
            case ControllerCommand.UpdateWatch:
            {
                var revision = ReadGuid(request);
                var interval = request.ReadInt32();
                var removals = ReadWatchHandles(request);
                var additions = ReadWatchReferences(request);
                EndRequest(request);
                var (status, values, error) = watch.Update(_runtime, revision, interval, removals, additions);
                if (error is null) SendChanges(status, values);
                else Error(error);
                break;
            }
            case ControllerCommand.SetMomentaryButton:
            {
                var revision = ReadGuid(request);
                var instruction = ReadGuid(request);
                var lease = ReadGuid(request);
                var held = request.ReadBoolean();
                EndRequest(request);
                if (_runtime.SetMomentaryButton(revision, instruction, lease, held) is { } error) Error(error);
                else Header(true, 2);
                break;
            }
            case ControllerCommand.ReadChanges:
            {
                var (status, values) = watch.ReadChanges(_runtime);
                SendChanges(status, values);
                break;
            }
            case ControllerCommand.VerifyOnlineChange:
            case ControllerCommand.ApplyOnlineChange:
            case ControllerCommand.Download:
            {
                var targetId = command == ControllerCommand.Download ? ReadGuid(request) : Guid.Empty;
                var document = request.ReadTextString();
                EndRequest(request);
                try
                {
                    var updateError = command == ControllerCommand.Download
                        ? _runtime.Download(targetId, ProjectFile.Deserialize(document))
                        : _runtime.ChangeProgram(ProjectFile.DeserializeOnlineChange(document), apply: command == ControllerCommand.ApplyOnlineChange);
                    if (updateError is null) Header(true, 2);
                    else Error(updateError);
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
                {
                    Error(exception.Message);
                }
                break;
            }
            case ControllerCommand.Run:
                if (_runtime.Run()) Header(true, 2);
                else if (_runtime.Revision == Guid.Empty) Error("Download a project before running.");
                else Error("Run is available while the controller is stopped.");
                break;
            case ControllerCommand.Stop:
                _runtime.Stop();
                Header(true, 2);
                break;
            case ControllerCommand.ClearFault:
                if (_runtime.ClearFault()) Header(true, 2);
                else Error("The controller has no active fault.");
                break;
            default:
                Error("Unknown simulator command.");
                break;
        }
        reply.WriteEndArray();
        var payload = reply.Encode();
        if (payload.Length <= MaximumFrame) return payload;
        reply.Reset();
        Error(command == ControllerCommand.Upload ? "The controller project exceeds the upload size limit." : "The live value response is too large.");
        reply.WriteEndArray();
        return reply.Encode();

        void Header(bool success, int length)
        {
            reply.WriteStartArray(length);
            reply.WriteInt32(id);
            reply.WriteBoolean(success);
        }
        void Error(string message)
        {
            Header(false, 3);
            reply.WriteTextString(message);
        }

        void SendChanges(SimulatorSnapshot status, IReadOnlyList<WatchValue> values)
        {
            Header(true, 4);
            EncodeStatus(reply, status);
            WriteWatchValues(reply, values);
        }
    }

    private static void EndRequest(CborReader request)
    {
        request.ReadEndArray();
        if (request.BytesRemaining != 0) throw new InvalidDataException("Unexpected data after the request.");
    }

    private sealed class WatchSession
    {
        private sealed class Entry(int handle, SimulatorRuntime.LiveReader reader, double? deadband, LiveScalar? initial)
        {
            public int Handle { get; } = handle;
            public SimulatorRuntime.LiveReader Reader { get; } = reader;
            public LiveScalar? LastReported { get; set; } = initial;

            public bool ShouldReport(LiveScalar? value)
            {
                if (value == LastReported) return false;
                return deadband is not double threshold ||
                    LastReported is not { Kind: ValueKind.Real } previous ||
                    value is not { Kind: ValueKind.Real } current || Math.Abs(current.Double - previous.Double) >= threshold;
            }
        }

        private readonly List<Entry> _entries = [];
        private SimulatorRuntime.LiveReader[] _readers = [];
        private Guid _revision;
        private string? _signature;
        private long? _lastPoll;
        private int _nextHandle = 1;

        public (SimulatorSnapshot Status, IReadOnlyList<WatchValue> Values, string? Error) Update(SimulatorRuntime runtime,
            Guid revision, int interval, IReadOnlyList<int> removals, IReadOnlyList<WatchReference> additions)
        {
            if (interval < DefaultLimits.MinimumPollMilliseconds || interval > DefaultLimits.MaximumPollMilliseconds)
                return (runtime.Status(), [], $"Choose a watch interval from {DefaultLimits.MinimumPollMilliseconds} to {DefaultLimits.MaximumPollMilliseconds} ms.");

            var newReaders = additions.Select(addition => new SimulatorRuntime.LiveReader(addition.Reference)).ToArray();
            var (status, initialValues) = runtime.ReadWatches(newReaders, revision);
            var knownRevision = _revision == revision && _signature is not null;
            var reset = Synchronize(status);
            if (status.Revision != revision || (reset && (knownRevision || removals.Count != 0))) return (status, [], null);

            var removalSet = removals.ToHashSet();
            if (removalSet.Count != removals.Count || _entries.Count(entry => removalSet.Contains(entry.Handle)) != removals.Count)
                return (status, [], "A removed watch handle is duplicated or unavailable.");
            if (_entries.Count - removals.Count + additions.Count > DefaultLimits.MaximumWatches)
                return (status, [], $"This controller allows {DefaultLimits.MaximumWatches} watches per connection.");
            if (additions.Count > int.MaxValue - _nextHandle)
                return (status, [], "Reconnect to reset the watch handles.");
            for (var index = 0; index < additions.Count; index++)
            {
                if (additions[index].Deadband is not double threshold) continue;
                if (!double.IsFinite(threshold) || threshold <= 0 || initialValues[index] is { Kind: not ValueKind.Real })
                    return (status, [], "A deadband must be positive and can be used only for a real value.");
            }

            if (removalSet.Count != 0) _entries.RemoveAll(entry => removalSet.Contains(entry.Handle));
            var changes = new WatchValue[additions.Count];
            for (var index = 0; index < changes.Length; index++)
            {
                var handle = _nextHandle++;
                var initial = initialValues[index];
                _entries.Add(new(handle, newReaders[index], additions[index].Deadband, initial));
                changes[index] = new(handle, initial);
            }
            if (removalSet.Count != 0 || additions.Count != 0)
                _readers = _entries.Select(entry => entry.Reader).ToArray();
            return (status, changes, null);
        }

        public (SimulatorSnapshot Status, IReadOnlyList<WatchValue> Values) ReadChanges(SimulatorRuntime runtime)
        {
            var now = Stopwatch.GetTimestamp();
            if (_readers.Length == 0 || _lastPoll is long last &&
                Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < DefaultLimits.MinimumPollMilliseconds)
            {
                var current = runtime.Status();
                Synchronize(current);
                return (current, []);
            }

            var (status, values) = runtime.ReadWatches(_readers, _revision);
            if (Synchronize(status)) return (status, []);
            _lastPoll = now;
            List<WatchValue>? changes = null;
            for (var index = 0; index < values.Length; index++)
            {
                var entry = _entries[index];
                var value = values[index];
                if (!entry.ShouldReport(value)) continue;
                entry.LastReported = value;
                (changes ??= []).Add(new(entry.Handle, value));
            }
            return (status, changes is null ? [] : changes);
        }

        public bool Synchronize(SimulatorSnapshot status)
        {
            if (status.Revision == _revision && status.ProgramSignature == _signature) return false;
            _revision = status.Revision;
            _signature = status.ProgramSignature;
            _entries.Clear();
            _readers = [];
            _lastPoll = null;
            _nextHandle = 1;
            return true;
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        _listener.Stop();
        _server.GetAwaiter().GetResult();
        _closed.Dispose();
    }
}
