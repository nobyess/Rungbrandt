using System.Diagnostics;
using LadderEditor.Core;
using Rbp.Client;
using RbpTag = Rbp.Client.Tag;

namespace LadderEditor;

// One verified RBP session. The editor knows the compiled slots, while the
// public directory must be bound anew by key on every connection.
internal sealed class RbpEditorMonitor : IDisposable
{
    private readonly Connection _client;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    internal CancellationToken Closed { get; }
    internal bool CanWrite => _client.SupportsEngineeringWrites;
    internal bool CanSetMode => _client.SupportsModeControl;
    internal bool CanPress => _client.SupportsButtonLeases;
    internal bool CanUpload => _client.SupportsProjectUpload;
    private readonly Dictionary<ushort, RbpTag> _slots = [];
    private readonly HashSet<ushort> _engineering = [];
    private readonly record struct Reading(LiveScalar Value, long SentAt, bool AwaitingReadback = false);
    private readonly Dictionary<ushort, Reading> _values = [];
    private Reading? _uptime;
    private bool _watchUptime;
    private sealed record Group(RbpTag[] Tags, int? WatchId, bool Engineering)
    {
        public bool Started { get; set; }
    }
    private readonly List<Group> _groups = [];
    private readonly HashSet<ushort> _visible = [];
    private Group? _readback;
    private bool _regularPollDue;
    private int _next;
    private long _nextDiagnostics;
    internal Peer Peer { get; }
    internal SimulatorMode Mode { get; private set; }
    internal uint Scan { get; private set; }
    internal Diagnostics? Diagnostics { get; private set; }

    private RbpEditorMonitor(Connection client, Peer peer)
    {
        _client = client;
        Peer = peer;
        Closed = _closed.Token;
    }

    // A native USB device can briefly disappear after the uploader resets it.
    // Wait only for the selected port, before opening the first session. Never
    // probe another board or repeat a handshake, write or mode change here.
    internal static async Task WaitForDownloadPortAsync(string port, Func<string[]> availablePorts, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        token.ThrowIfCancellationRequested();
        while (!availablePorts().Contains(port, StringComparer.OrdinalIgnoreCase))
        {
            if (clock.Elapsed >= TimeSpan.FromSeconds(4))
                throw new IOException($"The download finished but {port} did not return. Check the board’s USB port and choose Connect.");
            await Task.Delay(200, token).ConfigureAwait(false);
        }
    }

    internal static async Task<RbpEditorMonitor> OpenAsync(NativeLadderBuild build, Guid project,
        Func<Connection, CancellationToken, Task<Peer>> open, CancellationToken token, string? expectedDevice = null,
        bool? usb = null, bool secure = false)
    {
        var network = build.RbpStandardTcp || build.RbpSecureTcp;
        var serial = usb ?? (!secure && build.RbpSerial && network
            ? throw new InvalidDataException("Select USB or TCP for this RBP build.") : !secure && build.RbpSerial);
        if (!(serial ? build.RbpSerial && !secure : secure ? build.RbpSecureTcp : build.RbpStandardTcp))
            throw new InvalidDataException("The selected RBP transport is unavailable in this build.");
        var client = new Connection();
        try
        {
            var peer = await open(client, token).ConfigureAwait(false);
            return await AttachAsync(client, peer, build, project, serial, expectedDevice, token, secure).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // A mismatch upload keeps the original USB handle. Reopening the port
    // can reset a stopped controller into Run.
    internal static async Task<RbpEditorMonitor> AttachAsync(Connection client, Peer peer, NativeLadderBuild build,
        Guid project, bool usb, string? expectedDevice, CancellationToken token, bool secure)
    {
        if ((build.RbpStandardTcp || build.RbpSecureTcp) && peer.Device is null)
            throw new InvalidDataException("The ESP32 did not report its device identity.");
        if (!(usb ? build.RbpSerial && !secure : secure ? build.RbpSecureTcp : build.RbpStandardTcp))
            throw new InvalidDataException("The running build does not support this connection.");
        await VerifyAsync(client, peer, build.BuildId, project, build.RbpCatalogId, usb, expectedDevice, token, secure)
            .ConfigureAwait(false);
        var result = new RbpEditorMonitor(client, peer);
        await result.BindAsync(build, token).ConfigureAwait(false);
        var status = await client.StatusAsync(token).ConfigureAwait(false);
        result.SetStatus(status.Mode, status.Scan);
        return result;
    }

    internal static async Task VerifyAsync(Connection client, Peer peer, string buildId, Guid project, Guid? catalog,
        bool usb, string? expectedDevice, CancellationToken token, bool secure = false)
    {
        if (usb && !secure && !peer.SupportsBuildId)
            throw new InvalidDataException("This USB firmware cannot verify its build. Use RBP Explorer for read-only monitoring or download a current RBP USB build.");
        if (peer.Project != project.ToString("N") || catalog is null || peer.Catalog != catalog.Value.ToString("N"))
            throw new InvalidDataException("The RBP project or tag catalog differs. Check the target and download the matching build.");
        if (!usb && peer.Device is null || expectedDevice is not null && peer.Device != expectedDevice)
            throw new InvalidDataException("The RBP controller identity changed. Check the address before connecting again.");
        // Check the transport before enabling compiled commands with a build ID.
        // An advertised service or a matching firmware ID alone conveys no trust.
        if (usb && secure || client.IsSecureEngineering != secure || (peer.Services & 0x20) != 0 ||
            (usb || secure) != client.SupportsEngineeringReads || !usb && !secure && (peer.Services & 0x7C00) != 0)
            throw new InvalidDataException("The controller does not match the selected RBP transport.");
        await client.VerifyBuildAsync(buildId, token).ConfigureAwait(false);
    }

    internal async Task<byte[]> ReadArchiveAsync(string buildId, CancellationToken token)
    {
        byte[] bytes = [];
        await ExchangeAsync(async ct =>
        {
            await _client.VerifyBuildAsync(buildId, ct);
            bytes = await _client.ReadProjectArchiveAsync(RbpProjectArchive.MaximumCompressedBytes, ct);
            await _client.VerifyBuildAsync(buildId, ct);
        }, token);
        return bytes;
    }

    private async Task BindAsync(NativeLadderBuild build, CancellationToken token)
    {
        var remaining = build.RbpPublishedTags.ToDictionary(t => t.Key.ToString("N"));
        await foreach (var tag in _client.BrowseAsync(token).ConfigureAwait(false))
        {
            if (!remaining.Remove(tag.Key, out var expected) || tag.Path != expected.Path ||
                (int)tag.Type != expected.Type || tag.Writable || tag.Slot != expected.Slot)
                throw new InvalidDataException("The published RBP directory differs from the compiled program.");
            _slots.Add(expected.Slot, tag);
        }
        if (remaining.Count != 0 || _slots.Count != build.Watches.Count)
            throw new InvalidDataException("The RBP controller omitted expected tags.");

        if (!_client.SupportsEngineeringReads) return;
        foreach (var watch in build.RbpEngineeringWatches)
        {
            var type = WireType(watch.Type.Kind);
            _engineering.Add(watch.Id);
            _slots.Add(watch.Id, new(watch.Id, "", watch.Name, type, false));
        }
    }

    private static Scalar WireType(ValueKind kind) => kind switch
    {
        ValueKind.Boolean => Scalar.BOOL,
        ValueKind.SignedInteger => Scalar.DINT,
        ValueKind.UnsignedInteger => Scalar.UDINT,
        ValueKind.Real => Scalar.REAL,
        _ => throw new InvalidDataException("Unexpected RBP engineering type.")
    };

    private void SetStatus(string mode, uint scan)
    {
        var current = mode switch
        {
            "Run" => SimulatorMode.Run, "Stop" => SimulatorMode.Stop, "Fault" => SimulatorMode.Fault,
            _ => throw new InvalidDataException("Unknown controller mode.")
        };
        if (Mode != current) ClearReadings();
        Mode = current;
        Scan = scan;
    }

    private void ClearReadings()
    {
        _values.Clear();
        _uptime = null;
        _readback = null;
        _regularPollDue = false;
    }

    // Replacing a WATCH gives us a complete baseline, even if this group
    // number was previously used for a different page or set of visible rows.
    private void Select(ushort[] visible, bool watchUptime)
    {
        _watchUptime = watchUptime;
        _visible.Clear();
        _visible.UnionWith(visible);
        ClearReadings();
        _groups.Clear();
        _next = 0;
        var published = visible.Where(id => !_engineering.Contains(id)).Select(id => _slots[id]).ToArray();
        int cursor = 0;
        for (int group = 0; group < Peer.WatchGroups && cursor < published.Length && _client.WatchBatch > 0; group++)
        {
            var batch = published.Skip(cursor).Take(_client.WatchBatch).ToArray();
            _groups.Add(new(batch, group, false));
            cursor += batch.Length;
        }
        foreach (var batch in published.Skip(cursor).Chunk(Peer.Batch)) _groups.Add(new(batch, null, false));
        foreach (var batch in visible.Where(_engineering.Contains).Select(id => _slots[id]).Chunk(Peer.Batch))
            _groups.Add(new(batch, null, true));
        // Programs compiled without an OnTime slot still report uptime in STATUS.
        // Schedule it as one ordinary poll only while the value is visible.
        if (watchUptime) _groups.Add(new([], null, false));
    }

    internal LiveScalar? StatusUptime => _uptime is { } sample ? FreshValue(sample) : null;

    internal LiveScalar? Value(ushort slot, bool forDisplay = false)
    {
        // An acknowledged write invalidates the value for edits and copies. Rendering
        // alone can use the previous reading, with its original expiry, until readback.
        if (!_values.TryGetValue(slot, out var sample) ||
            sample.AwaitingReadback && !forDisplay) return null;
        return FreshValue(sample);
    }

    private LiveScalar? FreshValue(Reading sample)
    {
        if (Closed.IsCancellationRequested) return null;
        var maxAge = 3L * Math.Max(1, _groups.Count) * _client.Metrics.PollMs;
        return Stopwatch.GetElapsedTime(sample.SentAt).TotalMilliseconds < maxAge ? sample.Value : null;
    }

    internal Task<string?> WriteAsync(ushort slot, LiveScalar? value, bool toggle, int? bit, CancellationToken token)
    {
        if (!CanWrite) return Task.FromResult<string?>("RBP monitoring is read-only.");
        if (!_slots.TryGetValue(slot, out var tag)) return Task.FromResult<string?>("This value is unavailable.");
        if (NativeLiveWrite.Prepare(value, toggle, bit, out var write) is { } error) return Task.FromResult<string?>(error);
        if (bit.HasValue ? tag.Type is not (Scalar.DINT or Scalar.UDINT) :
            tag.Type != WireType(value?.Kind ?? ValueKind.Boolean))
            return Task.FromResult<string?>("The live value type does not match the tag.");
        return CommandAsync(ct => _client.WriteEngineeringAsync(slot, tag.Type, write.Operation, write.Raw, bit ?? 0, ct),
            token, changedSlot: slot);
    }

    internal Task<string?> SetModeAsync(SimulatorMode mode, CancellationToken token) =>
        CanSetMode && mode is SimulatorMode.Run or SimulatorMode.Stop
            ? CommandAsync(ct => _client.SetModeAsync(mode == SimulatorMode.Run, ct), token, mode: mode)
            : Task.FromResult<string?>("Run and Stop are unavailable on this connection.");

    internal Task<string?> SetButtonAsync(ushort slot, bool held, uint lease, CancellationToken beforeSend, CancellationToken token) =>
        CanPress ? CommandAsync(ct => _client.SetButtonLeaseAsync(slot, held, lease, ct), token, beforeSend,
            releasedButton: held ? null : slot)
            : Task.FromResult<string?>("Momentary buttons are unavailable on this connection.");

    private async Task<string?> CommandAsync(Func<CancellationToken, Task<CommandResult>> send,
        CancellationToken token, CancellationToken beforeSend = default, ushort? changedSlot = null,
        ushort? releasedButton = null, SimulatorMode? mode = null)
    {
        var started = false;
        try
        {
            await ExchangeAsync(async ct =>
            {
                started = true;
                var result = await send(ct);
                SetStatus(result.Mode, result.Scan);
                if (mode.HasValue && Mode != mode) throw new InvalidDataException("The controller did not confirm the requested mode.");
                if (mode.HasValue) ClearReadings();
                // A released momentary button must never keep showing a held state.
                if (releasedButton is ushort button) _values.Remove(button);
                if (changedSlot is ushort slot)
                {
                    if (_values.TryGetValue(slot, out var last))
                        _values[slot] = last with { AwaitingReadback = true };
                    _readback = _groups.Find(group => group.Tags.Any(tag => tag.Slot == slot));
                }
            }, token, beforeSend);
            return null;
        }
        catch (CommandRejectedException ex)
        {
            return $"The controller rejected the command. {ex.Message}";
        }
        catch (OperationCanceledException) when (!started && Closed.IsCancellationRequested)
        {
            return "The RBP connection changed. The queued command was not sent.";
        }
    }

    // A single RBP session permits one transaction at a time. Cancel a queued
    // button renewal on release, but always finish reading an in-flight reply.
    private async Task ExchangeAsync(Func<CancellationToken, Task> exchange, CancellationToken token,
        CancellationToken beforeSend = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Closed);
        using var waiting = beforeSend.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(beforeSend, linked.Token) : null;
        var queued = waiting?.Token ?? linked.Token;
        await _requests.WaitAsync(queued);
        try
        {
            queued.ThrowIfCancellationRequested();
            try { await exchange(linked.Token); }
            catch (CommandRejectedException) { throw; }
            catch
            {
                // Abandon pending commands before unlocking a failed session.
                if (!Closed.IsCancellationRequested) _closed.Cancel();
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task PollAsync(ushort[] visible, bool diagnostics, CancellationToken token, bool watchUptime = false)
    {
        // Leave the serial link free for a press or release between samples.
        await _client.WaitForPollAsync(token);
        await ExchangeAsync(ct => PollCoreAsync(visible, diagnostics, watchUptime, ct), token);
    }

    private Group NextGroup()
    {
        // Prefer the written tag at the next scheduled poll. Between priority reads,
        // advance the sweep so rapid toggles cannot starve other visible values.
        var group = _groups[_next];
        if (!_regularPollDue && _readback is { } preferred && preferred != group)
        {
            _readback = null;
            _regularPollDue = true;
            return preferred;
        }
        if (_readback == group) _readback = null;
        _regularPollDue = false;
        _next = (_next + 1) % _groups.Count;
        return group;
    }

    private async Task PollCoreAsync(ushort[] visible, bool diagnostics, bool watchUptime, CancellationToken token)
    {
        // Opening or closing a tag editor can move its row to the front of the list.
        if (_watchUptime != watchUptime || !_visible.SetEquals(visible)) Select(visible, watchUptime);
        var group = _groups.Count == 0 ? null : NextGroup();
        if (group is null || group.Tags.Length == 0)
        {
            if (group is null && diagnostics && (Peer.Services & 0x100) != 0 && Environment.TickCount64 >= _nextDiagnostics)
            {
                Diagnostics = await _client.DiagnosticsAsync(token);
                _nextDiagnostics = Environment.TickCount64 + 2000;
                return;
            }
            var sent = Stopwatch.GetTimestamp();
            var status = await _client.StatusAsync(token);
            SetStatus(status.Mode, status.Scan);
            if (watchUptime) _uptime = new(LiveScalar.FromUnsigned(status.UptimeMs), sent);
            return;
        }

        ReadBatch batch;
        if (group.Engineering) batch = await _client.ReadEngineeringAsync(group.Tags, token);
        else if (group.WatchId is not { } id) batch = await _client.ReadAsync(group.Tags, token);
        else if (group.Started) batch = await _client.ChangesAsync(id, token);
        else
        {
            batch = await _client.WatchAsync(id, group.Tags.Select(t => new WatchItem(t)).ToArray(), token);
            group.Started = true;
        }

        token.ThrowIfCancellationRequested();
        SetStatus(batch.Mode, batch.Scan);
        foreach (var sample in batch.Samples)
        {
            LiveScalar? value = sample.Value switch
            {
                bool bit => LiveScalar.FromBoolean(bit),
                int integer => LiveScalar.FromSigned(integer),
                uint word => LiveScalar.FromUnsigned(word),
                float real => LiveScalar.FromSingle(real),
                _ => null
            };
            if (batch.IsStale || value is null) _values.Remove(sample.Tag.Slot);
            else _values[sample.Tag.Slot] = new(value.Value, batch.SentAt);
        }
    }

    public void Dispose()
    {
        if (!Closed.IsCancellationRequested) _closed.Cancel();
        _client.Dispose();
        _closed.Dispose();
    }
}
