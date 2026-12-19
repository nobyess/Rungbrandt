using System.Net.Sockets;
using LadderEditor.Core;
using RbpConnection = global::Rbp.Client.Connection;
using RbpPeer = global::Rbp.Client.Peer;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private RbpSession? _rbpSession;

    private sealed class RbpSession(Guid projectId, NativeLadderBuild build, string address, bool usb,
        Func<RbpConnection, CancellationToken, Task<RbpPeer>> open, RbpPairing? pairing) : IDisposable
    {
        private readonly NativeSlotMap _slots = new(build.Watches.Concat(build.RbpEngineeringWatches));
        private readonly CancellationTokenSource _lifetime = new();
        private string? _device;

        public RbpEditorMonitor? Monitor { get; private set; }
        public required Guid VerifiedRevision { get; set; }
        public string Address => address;
        public string Signature => build.ProgramSignature;
        public IReadOnlyDictionary<Guid, ushort> ButtonSlots => build.ButtonSlots;
        public bool Usb => usb;
        public bool Secure => pairing is not null;
        public string Detail => $"{address} · RBP {(Usb ? "USB" : "Secure TCP · TLS 1.2")}" +
            (Monitor is { CanWrite: false } ? " · Read-only" : "");
        public bool Reading { get; set; }
        public bool TransferringArchive { get; set; }
        public string BuildId => build.BuildId;
        public CancellationToken Token => _lifetime.Token;
        public ushort? Slot(LiveReference reference) => _slots.Slot(reference, out _);
        public ushort? Slot(LiveReference reference, out int? bit) => _slots.Slot(reference, out bit);
        public string? Readout(LiveReference reference, bool forDisplay)
        {
            if (_slots.Slot(reference, out var bit) is ushort slot)
                return NativeSlotMap.Format(Monitor?.Value(slot, forDisplay), bit);
            return Catalog.IsOnTime(reference.Binding) ? NativeSlotMap.Format(Monitor?.StatusUptime, bit) : null;
        }

        public async Task OpenAsync(CancellationToken token)
        {
            var monitor = await RbpEditorMonitor.OpenAsync(build, projectId, open, token, _device, Usb, Secure);
            if (token.IsCancellationRequested)
            {
                monitor.Dispose();
                token.ThrowIfCancellationRequested();
            }
            Adopt(monitor);
        }

        public void Adopt(RbpEditorMonitor monitor)
        {
            _device = monitor.Peer.Device;
            Monitor = monitor;
        }

        public void CloseLink()
        {
            Monitor?.Dispose();
            Monitor = null;
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            CloseLink();
            pairing?.Dispose();
            _lifetime.Dispose();
        }
    }

    internal async Task ConnectRbpEditorAsync(ProjectBuildTarget target, string? downloadedBuildId = null,
        string? downloadPort = null, string? downloadedDevice = null)
    {
        if (IsControllerConnected || IsConnectingController || IsNativeFlashing ||
            BuildCenter.ActiveTarget(Project) != target || !UsesNativeMonitor(target)) return;

        var path = CurrentControllerPath;
        // After download, verify over the very same USB port. A saved paired
        // address is for the user's next explicit connection.
        var port = ReadNativeSerialPort(downloadPort ?? path);
        var secure = downloadPort is null && port is null && BuildCenter.UsesRbpSecureTcp(target);
        var endpoint = secure ? ReadControllerPath(useSimulatorEndpoint: false) : null;
        if (port is null && endpoint is null)
        {
            Status(secure ? "Select a USB COM port or enter the ESP32 address for Secure TCP." :
                "Select the USB COM port running the RBP firmware.");
            _controllerPath.Focus();
            return;
        }
        if (secure && endpoint!.Port == target.RbpReaderPort)
        {
            Status("That port is reserved for read-only Explorer access. Enter the Secure TCP port or just the IP address.");
            return;
        }
        var address = endpoint?.ToString() ?? port!;
        var project = Project;
        var revision = project.Revision;
        var document = ProjectFile.Serialize(project);
        using var cancellation = new CancellationTokenSource();
        _controllerConnectCancellation = cancellation;
        PublishSimulation(null);
        Status($"Checking the RBP build and tag catalog at {address}…");
        var link = new RbpConnection();
        RbpPairing? pairing = null;
        var attached = false;
        try
        {
            NativeLadderBuild? build = null;
            try
            {
                build = await Task.Run(() =>
                {
                    var copy = ProjectFile.Deserialize(document);
                    return BuildCenter.PrepareNativeBuild(copy, copy.BuildTargets.Single(t => t.Id == target.Id));
                }, cancellation.Token);
            }
            catch (Exception ex) when (downloadedBuildId is null && IsFileError(ex))
            {
                // A new project can be empty or incomplete before uploading a stored RBP project.
            }
            if (!Current()) return;
            if (downloadedBuildId is not null && build?.BuildId != downloadedBuildId)
                throw new InvalidDataException("The project changed after download. Check the selected build.");
            if (downloadedBuildId is not null && port is not null &&
                BoardProfiles.Find(target.Board)?.Esp32 is Esp32Family.C3 or Esp32Family.S3)
            {
                await RbpEditorMonitor.WaitForDownloadPortAsync(port, RbpConnection.SerialPorts, cancellation.Token);
                if (!Current()) return;
            }
            pairing = secure ? RbpPairing.Load(project.Id, target.Id) : null;
            // Standard TCP is exclusively for external readers. Reconnect using
            // the same explicit USB port or paired TLS identity as the first open.
            Task<RbpPeer> Open(RbpConnection client, CancellationToken token) => port is not null
                ? client.OpenAsync(port, token)
                : client.OpenAsync(pairing!.Endpoint(endpoint!.Address.ToString(), endpoint.Port), token);
            var peer = await Open(link, cancellation.Token);
            if (!Current()) return;
            if (downloadedBuildId is null && link.SupportsProjectUpload)
            {
                var running = await link.ReadBuildIdAsync(cancellation.Token);
                if (!Current()) return;
                if (build?.BuildId != running)
                {
                    await ResolveRbpArchiveAsync(target, address, port, link, peer, running, Current, SameSelection, BeginDownload,
                        (uploaded, recovered) => AttachAsync(recovered, uploaded), cancellation.Token);
                    return;
                }
            }
            if (build is null)
                throw new InvalidDataException("The open project cannot be built and the controller has no editable project to upload.");
            await AttachAsync(build, null);

            async Task AttachAsync(NativeLadderBuild verified, LadderProject? uploaded)
            {
                var monitor = await RbpEditorMonitor.AttachAsync(link, peer, verified, uploaded?.Id ?? project.Id,
                    port is not null, downloadedDevice, cancellation.Token, secure);
                if (!Current())
                {
                    monitor.Dispose();
                    throw new OperationCanceledException("The selected controller changed.");
                }
                if (uploaded is not null) LoadProject(uploaded, path: null, savedRevision: Guid.Empty);
                if (downloadPort is not null && path.Length == 0) _controllerPath.Text = address;
                var session = _rbpSession = new(Project.Id, verified, address, port is not null, Open, pairing)
                {
                    VerifiedRevision = Project.Revision
                };
                session.Adopt(monitor);
                attached = true;
                if (downloadPort is not null) ShowControllerPath(address);
                _controllerConnectCancellation = null;
                PublishSimulation(RbpSnapshot(session));
                _controllerMonitor.Interval = TimeSpan.FromMilliseconds(100);
                _controllerMonitor.Start();
                QueueWatchRefresh();
                Status(uploaded is null ? $"Connected to {target.Name} at {session.Detail}." : UploadedRbpStatus(uploaded));
            }
        }
        catch (Exception ex) when (IsConnectionError(ex) || IsFileError(ex))
        {
            if (Current()) Status(ConnectionMessage(ex, $"Could not monitor {address}."));
        }
        finally
        {
            if (!attached)
            {
                link.Dispose();
                pairing?.Dispose();
            }
            if (_controllerConnectCancellation == cancellation)
            {
                _controllerConnectCancellation = null;
                PublishSimulation(null);
            }
        }

        bool BeginDownload()
        {
            if (!Current()) return false;
            link.Dispose();
            _controllerConnectCancellation = null;
            PublishSimulation(null);
            return true;
        }

        bool Current() => _controllerConnectCancellation == cancellation && !cancellation.IsCancellationRequested && SameSelection();
        bool SameSelection() => Project == project && Project.Revision == revision && BuildCenter.ActiveTarget(Project) == target &&
            CurrentControllerPath == path;
    }

    private SimulatorSnapshot RbpSnapshot(RbpSession session)
    {
        var monitor = session.Monitor!;
        var fault = monitor.Mode == SimulatorMode.Fault
            ? new SimulatorFault(Guid.Empty, Guid.Empty, Guid.Empty, "The RBP controller reported a fault.") : null;
        return new(session.VerifiedRevision, monitor.Mode, monitor.Scan, fault, [],
            new Dictionary<Guid, SimulatorInstructionState>(), session.Signature);
    }

    internal bool RbpControlsRestricted => _rbpSession is { Monitor.CanWrite: false };
    internal bool RbpMonitorOnly => _rbpSession is { Monitor.CanSetMode: false };

    private Task<string?> WriteRbpValueAsync(RbpSession session, LiveReference reference, LiveScalar? value, bool toggle)
    {
        if (session.Monitor is not { CanWrite: true } monitor ||
            session.Slot(reference, out var bit) is not ushort slot)
            return Task.FromResult<string?>("This value is unavailable in the loaded program.");
        if (TimerValues.WriteError(reference.Binding.Steps, value?.ToString(), toggle) is { } error)
            return Task.FromResult<string?>(error);
        return SendRbpCommandAsync(session, monitor, ct => monitor.WriteAsync(slot, value, toggle, bit, ct), "write");
    }

    private async Task<string?> SendRbpCommandAsync(RbpSession session, RbpEditorMonitor monitor,
        Func<CancellationToken, Task<string?>> send, string action, CancellationToken beforeSend = default)
    {
        if (_rbpSession != session || session.Monitor != monitor || monitor.Closed.IsCancellationRequested)
            return "The RBP connection changed. The command was not sent.";
        try
        {
            var error = await send(session.Token);
            if (_rbpSession != session || session.Monitor != monitor || monitor.Closed.IsCancellationRequested)
                return error ?? "The RBP connection changed. Check the controller before trying again.";
            PublishSimulation(RbpSnapshot(session), fromPoll: true);
            QueueWatchRefresh();
            return error;
        }
        catch (OperationCanceledException) when (beforeSend.IsCancellationRequested && !monitor.Closed.IsCancellationRequested)
        {
            throw; // A released button no longer needs its queued renewal.
        }
        catch (Exception ex) when (IsConnectionError(ex) || IsFileError(ex))
        {
            var message = $"RBP {action} outcome unknown. Check the controller before trying again.";
            if (_rbpSession == session && session.Monitor == monitor)
                _ = RecoverRbpEditorAsync(session, message);
            return message;
        }
    }

    private async Task RefreshRbpEditorAsync(RbpSession session)
    {
        if (session.Monitor is not { } monitor || session.TransferringArchive) return;
        if (session.Reading)
        {
            // A stalled link must age out the last values even while waiting for a reply.
            LiveView?.RefreshLiveValues();
            return;
        }
        session.Reading = true;
        try
        {
            var references = LiveView?.VisibleLiveReferences() ?? [];
            var visible = references.Select(session.Slot).OfType<ushort>().Distinct().ToArray();
            var watchUptime = references.Any(r => Catalog.IsOnTime(r.Binding) && session.Slot(r) is null);
            await monitor.PollAsync(visible, _workspace.Content is BuildCenterView, session.Token, watchUptime);
            if (_rbpSession != session || session.Monitor != monitor) return;
            PublishSimulation(RbpSnapshot(session), fromPoll: true);
            LiveView?.RefreshLiveValues();
            if (_workspace.Content is BuildCenterView page) page.ShowControllerDetails();
        }
        catch (OperationCanceledException) when (monitor.Closed.IsCancellationRequested)
        {
            // A command failure canceled this queued poll. The command owns recovery.
        }
        catch (Exception ex) when (IsConnectionError(ex) || IsFileError(ex))
        {
            if (_rbpSession != session || session.Monitor != monitor) return;
            if (TransientRbpError(ex)) await RecoverRbpEditorAsync(session);
            else DisconnectController(ConnectionMessage(ex, "RBP monitoring stopped."));
        }
        finally { session.Reading = false; }
    }

    private static bool TransientRbpError(Exception error) =>
        error is IOException or SocketException or TimeoutException or UnauthorizedAccessException;

    private async Task RecoverRbpEditorAsync(RbpSession session, string? commandWarning = null)
    {
        // Reopening a serial port may reset the board into Run. Never do that
        // automatically after Stop, Fault, or an unconfirmed USB command.
        if (session.Usb && (commandWarning is not null || session.Monitor?.Mode != SimulatorMode.Run ||
            _changingControllerMode is not null))
        {
            DisconnectController($"{commandWarning ?? "RBP USB connection lost."} Reopening USB may restart the board in Run. Reconnect manually.");
            return;
        }
        var token = session.Token;
        session.CloseLink();
        // Keep the ladder in live mode with unavailable values while the link recovers.
        PublishSimulation(Simulation);
        Status($"{commandWarning ?? "RBP connection lost."} Rechecking the controller at {session.Address}…");
        try
        {
            // A silent interruption can leave the single TLS slot occupied
            // until the controller's 30-second idle timeout. Retry only an
            // early socket closure, never rejected credentials or commands.
            var handshakeDeadline = Environment.TickCount64 + 35_000;
            while (_rbpSession == session)
            {
                await Task.Delay(750, token);
                try { await session.OpenAsync(token); }
                catch (global::Rbp.Client.RbpHandshakeClosedException) when (session.Secure &&
                    Environment.TickCount64 < handshakeDeadline) { continue; }
                catch (Exception ex) when (TransientRbpError(ex)) { continue; }
                if (_rbpSession != session) return;
                PublishSimulation(RbpSnapshot(session));
                Status($"Reconnected to {session.Address}. {commandWarning ?? "Verified the RBP build and tag keys."}");
                QueueWatchRefresh();
                return;
            }
        }
        catch (Exception ex) when (IsConnectionError(ex) || IsFileError(ex))
        {
            if (_rbpSession == session) DisconnectController(ConnectionMessage(ex, "RBP reconnect stopped."));
        }
    }
}
