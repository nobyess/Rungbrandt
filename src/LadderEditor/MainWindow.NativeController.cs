using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Threading;
using LadderEditor.Core;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private sealed class NativeSession(NativeMonitorConnection monitor, NativeLadderBuild build, bool usesWifi)
    {
        private readonly Dictionary<LiveReference, ushort> _slots = build.Watches.ToDictionary(
            watch => new LiveReference(watch.RoutineId, watch.Binding), watch => watch.Id, LiveReferenceComparer.Instance);
        private CancellationTokenSource? _commands = new();

        public NativeMonitorConnection Monitor { get; set; } = monitor;
        public bool UsesWifi { get; } = usesWifi;
        public string ConnectionDetail => $"{Monitor.Port} · {(UsesWifi ? "Wi-Fi" : "USB")} monitor v{Monitor.MonitorVersion}";
        public string ProgramSignature { get; } = build.ProgramSignature;
        public IReadOnlyDictionary<Guid, ushort> ButtonSlots { get; } = build.ButtonSlots;
        public Dictionary<ushort, LiveScalar?> Values { get; } = [];
        public ushort[] Requested { get; set; } = [];
        public int Offset { get; set; }
        public bool Reading { get; set; }
        public bool TransferringArchive { get; set; }
        public CancellationTokenSource? Recovery { get; set; }
        public CancellationToken CommandToken => _commands?.Token ?? new CancellationToken(canceled: true);
        public long NextDiagnosticsAt { get; set; }
        public NativeMonitorDiagnostics? Diagnostics { get; set; }

        public void SuspendCommands()
        {
            _commands?.Cancel();
            _commands?.Dispose();
            _commands = null;
        }

        public void ResumeCommands() => _commands ??= new();

        public ushort? Slot(LiveReference reference, out int? bit)
        {
            bit = null;
            if (reference.Binding.TagId == Catalog.SystemTag.Id && !Monitor.SupportsSystemTags) return null;
            if (reference.Binding.Steps.LastOrDefault() is not BitStep step)
                return _slots.TryGetValue(reference, out var direct) ? direct : null;

            var parent = reference with { Binding = reference.Binding with { Steps = [.. reference.Binding.Steps.SkipLast(1)] } };
            if (!_slots.TryGetValue(parent, out var slot)) return null;
            bit = step.Bit;
            return slot;
        }

        public string? Readout(LiveReference reference)
        {
            if (Slot(reference, out var bit) is not ushort slot || Values.GetValueOrDefault(slot) is not { } value) return null;
            return bit is int index ? ((value.Signed & (1L << index)) != 0 ? "true" : "false") : value.ToString();
        }
    }

    private NativeSession? _nativeSession;
    private readonly NanoBootloaderPreferences _nanoBootloaders = new(NanoBootloaderPreferences.DefaultDirectory);

    internal bool IsNativeMonitorConnected => _nativeSession is not null;
    internal bool IsNativeRecovering => _nativeSession?.Recovery is not null;
    internal bool NativeMonitorBusy => IsNativeRecovering || _nativeSession?.TransferringArchive == true;
    internal NativeMonitorDiagnostics? NativeDiagnostics => _nativeSession?.Diagnostics;
    internal bool NativeSupportsProjectUpload => _nativeSession?.Monitor.SupportsProjectUpload == true;
    internal bool NativeModeUpgradeRequired => _nativeSession is { Monitor.SupportsRunStop: false };
    internal const string NativeModeUpgradeMessage = "Flash the updated Native Code firmware to enable Run and Stop.";
    internal string? NativeConnectionDetail => _nativeSession?.ConnectionDetail;
    internal bool IsNativeFlashing { get; private set; }
    internal string? NativeSerialPort => ReadNativeSerialPort(CurrentControllerPath);

    internal static string? ReadNativeSerialPort(string path) =>
        path.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
        ushort.TryParse(path.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? $"COM{number}" : null;

    internal static bool UsesNativeMonitor(ProjectBuildTarget? target) =>
        target is { System: BuildSystem.NativeCode } && NativeLadderCompiler.SupportsTarget(target.Board);

    internal async Task<string?> RememberNanoBootloaderAsync(LadderProject project, Guid targetId, bool oldBootloader)
    {
        if (!ReferenceEquals(Project, project) || _path is null) return null;
        try
        {
            await _nanoBootloaders.RememberAsync(project.Id, targetId, _savedRevision, oldBootloader);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"Could not remember the bootloader choice locally. {exception.Message}";
        }
    }

    internal void SetNativeFlashing(bool flashing)
    {
        IsNativeFlashing = flashing;
        PublishSimulation(Simulation);
    }

    internal async Task ConnectNativeMonitorAsync(ProjectBuildTarget target, string? downloadedBuildId = null,
        string? downloadPort = null)
    {
        if (IsControllerConnected || IsConnectingController || IsNativeFlashing ||
            BuildCenter.ActiveTarget(Project) != target || !UsesNativeMonitor(target)) return;
        var afterDownload = downloadedBuildId is not null;
        // Direct downloads monitor the board we just flashed. A saved monitor
        // address may point to a different device, or may still be blank.
        var path = CurrentControllerPath;
        var port = downloadPort ?? NativeSerialPort;
        var wifi = BuildCenter.UsesNativeWifi(target);
        var endpoint = port is null && wifi ? ReadControllerPath(useSimulatorEndpoint: false) : null;
        if (port is null && endpoint is null)
        {
            Status(wifi ? "Enter the ESP32's IP address or a Windows COM port." :
                "Enter the controller's Windows COM port.");
            _controllerPath.Focus();
            return;
        }
        if (port is not null && !OperatingSystem.IsWindows())
        {
            Status("The native USB monitor requires Windows.");
            return;
        }

        var project = Project;
        var document = ProjectFile.Serialize(project);
        using var cancellation = new CancellationTokenSource();
        _controllerConnectCancellation = cancellation;
        PublishSimulation(null);
        var address = endpoint?.ToString() ?? port!;
        var usesWifi = endpoint is not null;
        Status(afterDownload ? $"Reconnecting to {target.Name} at {address}…" : $"Checking {target.Name} at {address}…");
        try
        {
            NativeLadderBuild? build = null;
            try
            {
                build = await Task.Run(() =>
                {
                    var copy = ProjectFile.Deserialize(document);
                    return BuildCenter.PrepareNativeBuild(copy, copy.BuildTargets.Single(item => item.Id == target.Id));
                }, cancellation.Token);
            }
            catch (Exception exception) when (!afterDownload && IsFileError(exception))
            {
                // The monitor can still offer Upload, and the normal download flow reports a build failure.
            }

            if (!IsCurrentAttempt()) return;
            if (afterDownload && build?.BuildId != downloadedBuildId)
            {
                Status("The project changed after download. Connect again to review the running program.");
                return;
            }
            var monitorFound = false;
            string? uploadBuildId = null;
            var probe = await ProbeAsync(downloadedBuildId);
            try
            {
                if (!IsCurrentAttempt()) return;
                if (probe is not null && build is not null &&
                    string.Equals(probe.BuildId, build.BuildId, StringComparison.OrdinalIgnoreCase))
                {
                    if (downloadPort is not null && path.Length == 0) _controllerPath.Text = downloadPort;
                    AttachNativeMonitor(probe, build, target, usesWifi);
                    if (downloadPort is not null) ShowControllerPath(downloadPort);
                    probe = null;
                    Status($"Connected to {target.Name} at {address}. Live values are available.");
                    return;
                }
                monitorFound = probe is not null;
                if (probe?.SupportsProjectUpload == true) uploadBuildId = probe.BuildId;
            }
            finally { probe?.Dispose(); }

            if (afterDownload) throw new NativeProgramMismatchException();
            if (_workspace.Content is not BuildCenterView view || view.DisplayedTargetId != target.Id) OpenBuildTarget(target.Id);
            if (_buildTargetView is { } buildCenter)
                await buildCenter.ResolveNativeConnectionMismatchAsync(target, port, monitorFound,
                    uploadBuildId is { } storedBuild ? owner => UploadFromMismatchAsync(owner, storedBuild) : null,
                    BeginMismatchDownload, IsCurrentSelection, cancellation.Token);
        }
        catch (Exception exception) when (IsConnectionError(exception) || IsFileError(exception))
        {
            if (!cancellation.IsCancellationRequested)
                Status(ConnectionMessage(exception, afterDownload ? $"Flashed {target.Name}, but could not go online at {address}." :
                    $"Could not monitor {address}."));
        }
        finally { EndConnect(); }

        bool IsCurrentSelection() => ReferenceEquals(Project, project) && Project.ActiveBuildTargetId == target.Id &&
            CurrentControllerPath == path;

        bool IsCurrentAttempt() => !cancellation.IsCancellationRequested &&
            _controllerConnectCancellation == cancellation && IsCurrentSelection();

        bool BeginMismatchDownload()
        {
            if (!IsCurrentAttempt()) return false;
            EndConnect();
            return true;
        }

        void EndConnect()
        {
            if (_controllerConnectCancellation == cancellation)
            {
                _controllerConnectCancellation = null;
                PublishSimulation(null);
            }
        }

        async Task<NativeMonitorConnection?> ProbeAsync(string? expectedBuild)
        {
            try
            {
                if (endpoint is null)
                    return await NativeMonitorConnection.ConnectAsync(port!, expectedBuild, cancellation.Token, afterDownload);
                return afterDownload
                    ? await ReconnectNativeWifiAsync(endpoint, expectedBuild!, cancellation.Token)
                    : await NativeMonitorConnection.ConnectAsync(endpoint, expectedBuild, cancellation.Token);
            }
            catch (NativeMonitorUnavailableException) when (expectedBuild is null) { return null; }
        }

        async Task<string?> UploadFromMismatchAsync(Window owner, string expectedBuild)
        {
            if (!await CanReplaceAsync(owner)) return "Upload canceled.";
            if (!IsCurrentAttempt()) return "The controller connection changed. Connect again to upload.";

            // Reopen the same program on demand so the dialog can sit open without an idle connection.
            NativeMonitorConnection? monitor = await ProbeAsync(expectedBuild)
                ?? throw new IOException("The native monitor did not answer.");
            try
            {
                var error = await ImportNativeArchiveAsync(monitor, project, target, usesWifi, IsCurrentAttempt, cancellation.Token);
                if (error is null) monitor = null;
                return error;
            }
            finally { monitor?.Dispose(); }
        }
    }

    private void AttachNativeMonitor(NativeMonitorConnection monitor, NativeLadderBuild build,
        ProjectBuildTarget target, bool usesWifi)
    {
        _nativeSession?.SuspendCommands();
        _nativeSession = new(monitor, build, usesWifi);
        _controllerConnectCancellation = null;
        PublishSimulation(NativeSnapshot(_nativeSession));
        _controllerMonitor.Interval = TimeSpan.FromMilliseconds(BoardProfiles.Find(target.Board)?.Avr is not null ? 300 : 125);
        _controllerMonitor.Start();
        QueueWatchRefresh();
    }

    private async Task<string?> ImportNativeArchiveAsync(NativeMonitorConnection monitor, LadderProject original,
        ProjectBuildTarget target, bool usesWifi, Func<bool> isCurrent, CancellationToken token = default)
    {
        var archiveBytes = await monitor.ReadProjectArchiveAsync(token);
        var archive = await Task.Run(() => NativeProjectArchive.Unpack(archiveBytes), token);
        if (!isCurrent()) return "The controller connection changed. Connect again to upload.";

        var uploaded = archive.Project;
        if (uploaded.Target != target.Board || usesWifi && !archive.WifiEnabled)
            return "The stored project does not match the selected native controller target.";
        BuildCenter.SetControllerPath(uploaded, monitor.Port);
        if (uploaded.Id == original.Id) uploaded.Network = original.Network;
        BuildCenter.PreserveEditorTargets(original, uploaded, BuildSystem.NativeCode);
        var recovered = BuildCenter.ActiveTarget(uploaded)!;
        recovered.StoreNativeProject = true;
        recovered.DisableNativeWifi = BuildCenter.SupportsNativeWifi(recovered) && !archive.WifiEnabled;
        recovered.ArduinoOldBootloader = archive.ArduinoOldBootloader;

        var build = await Task.Run(() => BuildCenter.PrepareNativeBuild(uploaded, recovered), token);
        if (!isCurrent()) return "The controller connection changed. Connect again to upload.";
        if (!string.Equals(monitor.BuildId, build.BuildId, StringComparison.OrdinalIgnoreCase))
            return "The stored project does not match the running native build.";

        LoadProject(uploaded, path: null, savedRevision: Guid.Empty);
        AttachNativeMonitor(monitor, build, recovered, usesWifi);
        Status($"Uploaded {uploaded.Name} and went online. Use Save or Save As to keep a project file.");
        return null;
    }

    private async Task UploadConnectedNativeProjectAsync(NativeSession native)
    {
        if (BuildCenter.ActiveTarget(Project) is not { } target) return;
        var original = Project;
        _uploading = true;
        PublishSimulation(Simulation);
        try
        {
            if (!await CanReplaceAsync() || !IsCurrent() || IsNativeRecovering) return;
            native.TransferringArchive = true;
            native.SuspendCommands();
            PublishSimulation(Simulation);
            Status("Uploading project…");
            if (await ImportNativeArchiveAsync(native.Monitor, original, target, native.UsesWifi, IsCurrent) is { } error && IsCurrent())
                Status(error);
        }
        catch (Exception exception) when (IsConnectionError(exception) || IsFileError(exception))
        {
            if (IsCurrent()) Status(ConnectionMessage(exception, "The native upload could not be completed."));
        }
        finally
        {
            if (native.TransferringArchive)
            {
                native.TransferringArchive = false;
                if (IsCurrent() && !IsNativeRecovering) native.ResumeCommands();
            }
            _uploading = false;
            PublishSimulation(Simulation);
        }

        bool IsCurrent() => _nativeSession == native && ReferenceEquals(Project, original) && Project.ActiveBuildTargetId == target.Id;
    }

    private static async Task<NativeMonitorConnection> ReconnectNativeWifiAsync(IPEndPoint endpoint, string buildId,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                try { return await NativeMonitorConnection.ConnectAsync(endpoint, buildId, deadline.Token); }
                catch (Exception exception) when (exception is SocketException or TimeoutException or EndOfStreamException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Wi-Fi monitor did not come back online at {endpoint}.");
        }
    }

    private SimulatorSnapshot NativeSnapshot(NativeSession native)
    {
        var status = native.Monitor.Status;
        var fault = status.Faulted
            ? new SimulatorFault(Guid.Empty, Guid.Empty, Guid.Empty, "The native runtime reported a fault. Flash the controller to restart.")
            : null;
        return new(Project.Revision, status.Mode, status.ScanCount,
            fault, [], new Dictionary<Guid, SimulatorInstructionState>(), native.ProgramSignature);
    }

    private async Task<string?> SetNativeModeAsync(NativeSession native, SimulatorMode mode)
    {
        var monitor = native.Monitor;
        var command = native.CommandToken;
        try
        {
            var error = await monitor.SetModeAsync(mode, command);
            if (_nativeSession == native && !command.IsCancellationRequested)
            {
                PublishSimulation(NativeSnapshot(native));
                QueueWatchRefresh();
            }
            return error;
        }
        catch (OperationCanceledException) when (command.IsCancellationRequested)
        { return "The controller connection changed. Check its mode before trying again."; }
        catch (Exception exception) when (IsConnectionError(exception))
        {
            var message = ConnectionMessage(exception, $"The controller did not confirm {mode}.");
            if (!command.IsCancellationRequested) HandleNativeMonitorFailure(native, exception, message);
            return message;
        }
    }

    private async Task<string?> WriteNativeValueAsync(NativeSession native, LiveReference reference, LiveScalar? value, bool toggle)
    {
        if (native.Slot(reference, out var bit) is not ushort slot)
            return "This value is unavailable in the loaded program.";
        var monitor = native.Monitor;
        var command = native.CommandToken;
        try
        {
            var result = await monitor.WriteAsync(slot, value, toggle, bit, command);
            if (_nativeSession != native || command.IsCancellationRequested) return "The controller connection changed.";
            PublishSimulation(NativeSnapshot(native), fromPoll: true);
            QueueWatchRefresh();
            return result;
        }
        catch (OperationCanceledException) when (command.IsCancellationRequested)
        { return "The controller connection changed. Check the value before trying again."; }
        catch (Exception exception) when (IsConnectionError(exception) || IsFileError(exception))
        {
            var message = ConnectionMessage(exception, "The controller did not confirm the write.");
            if (!command.IsCancellationRequested) HandleNativeMonitorFailure(native, exception, message);
            return message;
        }
    }

    private async Task RefreshNativeMonitorAsync(NativeSession native)
    {
        if (native.Reading || native.Recovery is not null || native.TransferringArchive) return;
        native.Reading = true;
        var monitor = native.Monitor;
        var generation = native.CommandToken;
        try
        {
            var visible = (LiveView?.VisibleLiveReferences() ?? [])
                .Select(reference => native.Slot(reference, out _)).OfType<ushort>().Distinct().ToArray();
            if (!visible.SequenceEqual(native.Requested))
            {
                native.Requested = visible;
                native.Offset = 0;
                var wanted = visible.ToHashSet();
                foreach (var slot in native.Values.Keys.Where(slot => !wanted.Contains(slot)).ToArray()) native.Values.Remove(slot);
            }
            var batch = visible.Skip(native.Offset).Take(NativeMonitorConnection.MaximumValues).ToArray();
            if (batch.Length == 0 && monitor.SupportsDiagnostics && _workspace.Content is BuildCenterView view &&
                Environment.TickCount64 >= native.NextDiagnosticsAt)
            {
                native.NextDiagnosticsAt = Environment.TickCount64 + 2000;
                var diagnostics = await monitor.ReadDiagnosticsAsync();
                if (!IsCurrentPoll()) return;
                native.Diagnostics = diagnostics;
                PublishSimulation(NativeSnapshot(native), fromPoll: true);
                if (_workspace.Content == view) view.ShowControllerStatus();
                return;
            }
            var values = await monitor.ReadAsync(batch);
            if (!IsCurrentPoll()) return;

            var changed = false;
            for (var index = 0; index < batch.Length; index++)
                if (!native.Values.TryGetValue(batch[index], out var prior) || prior != values[index])
                {
                    native.Values[batch[index]] = values[index];
                    changed = true;
                }
            native.Offset += batch.Length;
            if (native.Offset >= visible.Length) native.Offset = 0;
            PublishSimulation(NativeSnapshot(native), fromPoll: true);
            if (changed) LiveView?.RefreshLiveValues();
        }
        catch (Exception exception) when (IsConnectionError(exception) || IsFileError(exception))
        {
            if (IsCurrentPoll())
                HandleNativeMonitorFailure(native, exception, ConnectionMessage(exception, "Native monitoring interrupted."));
        }
        finally { native.Reading = false; }

        bool IsCurrentPoll() => !generation.IsCancellationRequested && _nativeSession == native && native.Monitor == monitor &&
            native.Recovery is null && !native.TransferringArchive;
    }
}
