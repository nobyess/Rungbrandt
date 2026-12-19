using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LadderEditor.Core;
using LadderEditor.Rbp;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private static readonly Routine GlobalLiveScope = new() { Id = Guid.Empty, Name = "Global" };
    private readonly DispatcherTimer _controllerMonitor = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Dictionary<LiveReference, WatchValue> _watchedValues = new(LiveReferenceComparer.Instance);
    private readonly Dictionary<int, LiveReference> _watchReferences = [];
    private readonly TextBox _controllerPath = ShellStyle.PortField("IP address");
    private readonly Button _controllerPortPicker = NewPortPicker();
    private readonly TextBlock _controllerSummary = Ui.Text("", bold: true);
    private readonly Control _controllerConnectionControls;
    private readonly string _simulatorStoragePath;
    private Button _connectController = null!;
    private bool _restoringControllerPath;
    private (ControllerConnection Connection, TaskCompletionSource Completion)? _controllerRefresh;
    private bool _watchRefreshQueued;
    private bool _watchRefreshPending;
    private CancellationTokenSource? _controllerConnectCancellation;
    private object? _changingControllerMode;
    private SimulatorSession? _simulator;
    private RbpServer? _rbp;
    private (LadderProject Project, Guid Revision, string Signature)? _programSignature;
    private (LadderProject Project, Guid Revision, int BytecodeVersion, string? Error)? _hardwareIoValidation;

    internal ControllerConnection? Controller { get; private set; }
    internal IPEndPoint? SimulatorEndpoint => _simulator?.Transport.Endpoint;
    private bool IsBuiltInSimulatorConnection(ControllerConnection connection) =>
        connection.Identity is { ImageTarget: null } && connection.Endpoint.Equals(SimulatorEndpoint);
    internal bool IsSimulatorTarget => Controller is { } controller && IsBuiltInSimulatorConnection(controller);
    internal IPEndPoint? SharedSimulatorEndpoint => _rbp?.Endpoint;
    internal bool CanShareSimulator => IsSimulatorTarget && IsProjectOnline && !Downloading && !_uploading;
    internal SimulatorSnapshot? Simulation { get; private set; }
    internal string? SimulatorStartError { get; private set; }
    internal string? SimulatorStorageError => _simulator?.CheckpointError ??
        (_simulator?.Runtime.Revision == Guid.Empty ? _simulator.RestoreError : null);
    internal bool Downloading { get; private set; }
    internal bool IsConnectingController => _controllerConnectCancellation is not null;
    private bool _preparingDownload;
    private bool _uploading;

    internal bool SupportsControllerConnection => BuildCenter.ActiveTarget(Project) is { } target &&
        SupportsControllerConnectionFor(target);

    internal static bool SupportsControllerConnectionFor(ProjectBuildTarget target) =>
        BuildCenter.BuildRestriction(target.System, target.Board) is null;

    internal static bool UsesBuiltInSimulator(ProjectBuildTarget? target) =>
        target is { System: BuildSystem.VmAdvanced, Board: null };

    internal object? LiveConnection => (object?)Controller ?? (object?)_rbpSession?.Monitor ?? _rbpSession;
    internal bool IsControllerConnected => LiveConnection is not null;
    internal string ControllerStatus => IsNativeRecovering ? "Reconnecting…" : IsConnectingController ? "Connecting…" :
        IsControllerConnected ? "Connected" : "Disconnected";
    internal SimulatorMode? ControllerDisplayMode => IsNativeRecovering ? null : Simulation?.Mode;
    internal bool CanToggleControllerConnection => !IsConnectingController && !IsNativeFlashing &&
        (IsControllerConnected || SupportsControllerConnection);

    internal bool CanToggleControllerMode => LiveConnection is { } connection && _changingControllerMode != connection && !Downloading &&
        (_rbpSession is null || _rbpSession.Monitor is { CanSetMode: true }) && !NativeMonitorBusy &&
        (Simulation?.Mode == SimulatorMode.Run || Simulation?.Mode == SimulatorMode.Stop && IsProjectOnline && !RunBlockedByErrors);

    internal string? ControllerModeHelp => ControllerDisplayMode == SimulatorMode.Stop && IsProjectOnline && RunBlockedByErrors
            ? "Resolve project errors before running." : null;

    private bool RunBlockedByErrors => DiagnosticsFor(Project).Any(diagnostic => diagnostic.Level == DiagnosticLevel.Error &&
        (diagnostic.TargetId is null || diagnostic.TargetId == Project.ActiveBuildTargetId));

    internal bool IsProjectOnline => IsControllerConnected && Simulation is { } snapshot && MatchesControllerProject(snapshot, Project);
    internal bool CanWriteLiveValues => IsProjectOnline && !Downloading && !NativeMonitorBusy &&
        (_rbpSession is null || _rbpSession.Monitor is { CanWrite: true, Mode: not SimulatorMode.Fault } && _changingControllerMode is null);

    private bool MatchesControllerProject(SimulatorSnapshot snapshot, LadderProject project) => snapshot.Revision != Guid.Empty &&
        (snapshot.ProgramSignature is { } signature
            ? signature == (ReferenceEquals(project, Project) ? EditorProgramSignature() : ProjectFile.ProgramSignature(project))
            : snapshot.Revision == project.Revision);

    private string EditorProgramSignature()
    {
        if (_programSignature is { } cache && cache.Project == Project && cache.Revision == Project.Revision) return cache.Signature;
        var signature = ProjectFile.ProgramSignature(Project);
        _programSignature = (Project, Project.Revision, signature);
        return signature;
    }

    internal Control CreateControllerConnectionControls()
    {
        if (_controllerConnectionControls.Parent is Panel panel) panel.Children.Remove(_controllerConnectionControls);
        return _controllerConnectionControls;
    }

    private Control BuildControllerConnectionControls()
    {
        AutomationProperties.SetName(_controllerPath, "Port/Address");
        _controllerPath.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && !_restoringControllerPath) RememberControllerPath();
        };
        _controllerPath.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter || IsControllerConnected || IsConnectingController || IsNativeFlashing) return;
            args.Handled = true;
            await ConnectControllerAsync();
        };
        _connectController = Ui.Button("Connect", async () => await ToggleControllerConnectionAsync());
        _connectController.MinWidth = 108;
        _connectController.HorizontalAlignment = HorizontalAlignment.Center;
        ShellStyle.Command(_connectController, "Connect", ShellIcon.Connect);
        var address = CreateControllerPortField(_controllerPath, "Choose a connected COM port", ControllerPortSelection,
            _controllerPortPicker);
        var portAndConnect = SettingsLayout.Columns(address, _connectController, "*,Auto", stackBelow: 270);
        return SettingsLayout.Row(SettingsLayout.Field("Port/Address", portAndConnect));
    }

    private static Button NewPortPicker() => new()
    {
        Content = "▾", Width = 30, Padding = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
    };

    internal Control CreateControllerPortField(TextBox input, string pickerName, Func<Action<string>> selectPort, Button? picker = null)
    {
        picker ??= NewPortPicker();
        var items = new AvaloniaList<MenuItem>();
        var ports = new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedRight };
        ports.Opening += (_, _) =>
        {
            items.Clear();
            items.AddRange(ControllerPortMenuItems(selectPort()));
        };
        picker.Flyout = ports;
        AutomationProperties.SetName(picker, pickerName);
        ToolTip.SetTip(picker, pickerName);
        var field = Ui.Grid("*,Auto");
        field.ColumnSpacing = 4;
        field.Place(input, 0);
        field.Place(picker, 1);
        return field;
    }

    private Action<string> ControllerPortSelection()
    {
        var project = Project;
        var targetId = project.ActiveBuildTargetId;
        return name =>
        {
            if (!_controllerPath.IsReadOnly && ReferenceEquals(project, Project) && targetId == Project.ActiveBuildTargetId)
                _controllerPath.Text = name;
        };
    }

    private static IEnumerable<MenuItem> ControllerPortMenuItems(Action<string> selectPort)
    {
        IReadOnlyList<string> names;
        try { names = ControllerFlashService.AvailablePorts(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [new MenuItem { Header = "Could not read COM ports", IsEnabled = false }];
        }

        if (names.Count == 0)
            return [new MenuItem { Header = "No COM ports connected", IsEnabled = false }];

        return names.Select(name =>
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => selectPort(name);
            return item;
        });
    }

    private bool EnsureSimulatorStarted()
    {
        try
        {
            _simulator ??= new SimulatorSession(_simulatorStoragePath);
            SimulatorStartError = null;
            return true;
        }
        catch (Exception exception) when (IsFileError(exception) || exception is SocketException)
        {
            SimulatorStartError = $"Could not start the simulator. {exception.Message}";
            Status(SimulatorStartError);
            RefreshVisibleControllerView();
            return false;
        }
    }

    private string CurrentControllerPath => _controllerPath.Text?.Trim() ?? "";

    private void RememberControllerPath()
    {
        // While monitoring a direct download the read-only field can show
        // its USB port instead of the user's preferred monitor address.
        if (IsNativeMonitorConnected) return;
        var path = CurrentControllerPath;
        if (Project.ControllerPath == path) return;
        BuildCenter.SetControllerPath(Project, path);
        UpdateTitle();
    }

    internal void SetDownloadPath(ProjectBuildTarget target, string? path)
    {
        path = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        if (!CanEditIoConfiguration || BuildCenter.ActiveTarget(Project) != target || target.DownloadPath == path) return;
        target.DownloadPath = path;
        UpdateTitle();
    }

    internal void NotifyWifiDraftChanged()
    {
        _wifiDraftVersion++;
        UpdateTitle();
    }

    internal void CommitWifiSettings(IReadOnlyDictionary<ProjectBuildTarget, ControllerNetworkSettings> settings)
    {
        var changes = settings.Where(item => item.Key.Network != item.Value).ToArray();
        if (changes.Length == 0) return;
        _undo.Push(ProjectFile.Serialize(Project));
        _redo.Clear();
        foreach (var (target, network) in changes)
        {
            target.Network = network;
            if (target.Id == Project.ActiveBuildTargetId) Project.Network = network;
        }
        Refresh(false);
    }

    private void RestoreControllerPath()
    {
        var target = BuildCenter.ActiveTarget(Project);
        var fallback = UsesBuiltInSimulator(target) ? "localhost" :
            target is not null && !UsesNativeMonitor(target) && SupportsControllerConnectionFor(target)
                ? Environment.GetEnvironmentVariable("LADDEREDITOR_CONTROLLER_PATH")?.Trim() : null;
        var path = Project.ControllerPath ?? fallback ?? "";
        if (UsesNativeMonitor(target) && !BuildCenter.UsesRbpSecureTcp(target) && ReadNativeSerialPort(path) is null)
            path = "";
        ShowControllerPath(path);
    }

    private void ShowControllerPath(string path)
    {
        _restoringControllerPath = true;
        try { _controllerPath.Text = path; }
        finally { _restoringControllerPath = false; }
    }

    private int HardwareControllerPort => Project.Network is { TcpPort: > 0 and <= ushort.MaxValue } network
        ? network.TcpPort : BuildCenter.UsesRbpSecureTcp(BuildCenter.ActiveTarget(Project))
            ? BuildCenter.DefaultSecurePort : ControllerNetworkSettings.DefaultTcpPort;

    private IPEndPoint? ReadControllerPath(bool useSimulatorEndpoint = true)
    {
        var text = CurrentControllerPath;
        const string localHost = "localhost";
        if (text.Equals(localHost, StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith(localHost + ":", StringComparison.OrdinalIgnoreCase))
            text = IPAddress.Loopback + text[localHost.Length..];

        if (!text.Contains('.') && !text.Contains(':')) return null;
        if (IPAddress.TryParse(text, out var address))
        {
            if (useSimulatorEndpoint && SimulatorEndpoint is { } local && local.Address.Equals(address)) return local;
            return new IPEndPoint(address, HardwareControllerPort);
        }
        return IPEndPoint.TryParse(text, out var endpoint) && endpoint.Port > 0 ? endpoint : null;
    }

    internal Task<bool> ConnectFlashedControllerAsync(IPEndPoint endpoint, Window owner, IProgress<string>? progress = null)
    {
        if (IsControllerConnected || IsConnectingController || IsNativeFlashing)
        {
            progress?.Report("Another controller connection is active.");
            return Task.FromResult(false);
        }
        if (BuildCenter.ActiveTarget(Project) is not { System: BuildSystem.VmLimited, Board: not null } target ||
            !SupportsControllerConnectionFor(target))
        {
            const string message = "Select a supported hardware target before connecting to the flashed controller.";
            progress?.Report(message);
            Status(message);
            return Task.FromResult(false);
        }
        _controllerPath.Text = endpoint.Port == ControllerNetworkSettings.DefaultTcpPort && endpoint.Port == HardwareControllerPort
            ? endpoint.Address.ToString() : endpoint.ToString();
        RememberControllerPath();
        return ConnectToControllerAsync(target, endpoint, owner, progress);
    }

    private async Task ConnectControllerAsync(bool downloadToSimulator = false)
    {
        if (IsControllerConnected || IsConnectingController || IsNativeFlashing) return;
        if (BuildCenter.ActiveTarget(Project) is not { } target || !SupportsControllerConnectionFor(target))
        {
            Status("Select a supported target in Build and Connect before connecting.");
            return;
        }
        if (UsesNativeMonitor(target))
        {
            await ConnectRbpEditorAsync(target);
            return;
        }
        if (UsesBuiltInSimulator(target) && !EnsureSimulatorStarted()) return;
        if (ReadControllerPath() is not { } endpoint)
        {
            Status(UsesBuiltInSimulator(target) ? "Enter localhost for the built-in simulator." :
                "Enter the board's IP address or IP:port in Address.");
            _controllerPath.Focus();
            return;
        }

        await ConnectToControllerAsync(target, endpoint, this, downloadToSimulator: downloadToSimulator);
    }

    internal async Task ToggleControllerConnectionAsync()
    {
        if (!CanToggleControllerConnection) return;
        if (!IsControllerConnected) await ConnectControllerAsync();
        else DisconnectController("Disconnected from the controller.");
    }

    private string? ConnectionEndpointError(ProjectBuildTarget target, IPEndPoint endpoint)
    {
        if (UsesBuiltInSimulator(target))
        {
            if (SimulatorEndpoint is not { } local) return "The built-in simulator is unavailable.";
            return endpoint.Equals(local) ? null : $"Expected the built-in simulator at {local} for {target.Name}. Found address {endpoint}.";
        }
        if (target.Board is { } board && endpoint.Equals(SimulatorEndpoint))
            return $"Expected {DescribeProfile(board)} for {target.Name}. Found the built-in simulator. " +
                "Enter the board's IP address or explicit IP:port.";
        return null;
    }

    private static string DescribeProfile(ControllerTarget profile) =>
        $"{BoardProfiles.Find(profile)?.Name ?? profile.ProfileId} revision {profile.Revision}";

    private string? ConnectionTargetError(ProjectBuildTarget target, IPEndPoint endpoint, ControllerIdentity identity)
    {
        if (ConnectionEndpointError(target, endpoint) is { } restriction) return restriction;
        if (identity.ImageTarget?.Profile == target.Board) return null;

        var expected = target.Board is { } board ? DescribeProfile(board) : "the built-in simulator";
        var found = identity.ImageTarget is { } image ? DescribeProfile(image.Profile) :
            $"runtime {identity.RuntimeVersion} without a hardware profile";
        return $"Expected {expected} for {target.Name}. Found {found}.";
    }

    private static string? UploadedProjectTargetError(ControllerIdentity identity, LadderProject project)
    {
        var profile = identity.ImageTarget?.Profile;
        if (profile == project.Target) return null;
        var expected = profile is null ? "the built-in simulator" : DescribeProfile(profile);
        var found = project.Target is { } board ? DescribeProfile(board) : "the built-in simulator";
        return $"The controller's saved project targets {found}. This connection expects {expected}. " +
            "Download a project for the selected target to replace it.";
    }

    private async Task<bool> ConnectToControllerAsync(ProjectBuildTarget target, IPEndPoint endpoint, Window owner,
        IProgress<string>? progress = null, bool downloadToSimulator = false)
    {
        if (Controller is not null || _controllerConnectCancellation is not null) return false;
        if (ConnectionEndpointError(target, endpoint) is { } restriction)
        {
            progress?.Report(restriction);
            Status(restriction);
            return false;
        }
        using var cancellation = new CancellationTokenSource();
        var connection = new ControllerConnection(endpoint);
        _controllerConnectCancellation = cancellation;
        PublishSimulation(null);
        Status($"Checking the project at {endpoint}…");
        var verified = false;
        var promoted = false;
        try
        {
            await connection.ConnectAsync();
            if (cancellation.IsCancellationRequested) return false;
            var identity = connection.Identity!;
            if (ConnectionTargetError(target, endpoint, identity) is { } targetError)
                throw new InvalidDataException(targetError);
            var snapshot = await connection.ReadAsync();
            if (cancellation.IsCancellationRequested) return false;
            verified = true;
            ObserveOnlineRevision(snapshot, endpoint);
            var runSimulator = false;
            if (downloadToSimulator || !MatchesControllerProject(snapshot, Project))
            {
                progress?.Report("The controller responded. Resolve the project mismatch to go online.");
                var resolved = await ReconcileProjectAsync(owner, connection, snapshot, cancellation.Token, downloadToSimulator);
                if (cancellation.IsCancellationRequested) return verified;
                if (resolved is not { } transfer || !MatchesControllerProject(transfer.Snapshot, Project))
                {
                    if (!downloadToSimulator) Status("Stayed offline. Connect again to upload or download a matching project.");
                    return verified;
                }
                (snapshot, runSimulator) = transfer;
            }

            if (BuildCenter.ActiveTarget(Project) is not { } active || !SupportsControllerConnectionFor(active))
                throw new InvalidDataException("Select a supported build target before going online.");
            if (ConnectionTargetError(active, endpoint, identity) is { } activeTargetError)
                throw new InvalidDataException(activeTargetError);
            _controllerConnectCancellation = null;
            Controller = connection;
            promoted = true;
            PublishSimulation(snapshot);
            _controllerMonitor.Interval = TimeSpan.FromMilliseconds(identity.Limits.DefaultPollMilliseconds);
            _controllerMonitor.Start();
            QueueWatchRefresh();
            var compatibility = identity.ImageTarget is not null
                ? Esp32ProgramImage.CompatibilityError(Project, identity.BytecodeVersion) : null;
            Status(compatibility ?? $"Connected to {endpoint}.");
            if (runSimulator) await RunDownloadedSimulatorAsync(connection, snapshot.Revision);
            return verified;
        }
        catch (Exception exception) when (IsConnectionError(exception))
        {
            var message = ConnectionMessage(exception, $"Could not go online with {endpoint}.");
            progress?.Report(message);
            if (Controller == connection) DisconnectController(message);
            else if (_controllerConnectCancellation == cancellation) Status(message);
            return verified;
        }
        finally
        {
            if (!promoted) connection.Dispose();
            if (_controllerConnectCancellation == cancellation)
            {
                _controllerConnectCancellation = null;
                PublishSimulation(null);
            }
        }
    }

    internal void ToggleSimulatorSharing()
    {
        if (_rbp is not null)
        {
            StopSimulatorSharing();
            Status("Stopped sharing simulator tags.");
        }
        else if (CanShareSimulator && _simulator is { } simulator)
        {
            try
            {
                _rbp = new RbpServer(simulator.Runtime, RbpServer.DefaultPort, static _ => true, Project.Id);
                Status($"Sharing global simulator tags read-only on this PC at {_rbp.Endpoint}.");
            }
            catch (SocketException error)
            {
                Status($"Could not share simulator tags on port {RbpServer.DefaultPort}. {error.Message}");
            }
            catch (InvalidDataException error) { Status(error.Message); }
        }
        RefreshVisibleControllerView();
    }

    private void StopSimulatorSharing()
    {
        _rbp?.Dispose();
        _rbp = null;
    }

    internal void DisconnectController(string? message = null)
    {
        _controllerMonitor.Stop();
        StopSimulatorSharing();
        var connecting = _controllerConnectCancellation;
        _controllerConnectCancellation = null;
        connecting?.Cancel();
        var connection = Controller;
        Controller = null;
        var rbp = _rbpSession;
        _rbpSession = null;
        rbp?.Dispose();
        ReleaseMomentaryButtons();
        connection?.Dispose();
        if (rbp is not null) RestoreControllerPath();
        PublishSimulation(null);
        if (message is not null) Status(message);
    }

    private ILiveValuesView? LiveView => _workspace.Content as ILiveValuesView;

    internal string? WatchedValue(LiveReference reference, bool forDisplay = false) =>
        _rbpSession is { } rbp ? rbp.Readout(reference, forDisplay) :
        _watchedValues.TryGetValue(reference, out var sample) ? sample.Value?.ToString() : null;

    internal bool SupportsLiveReference(OperandBinding binding) => binding.TagId != Catalog.SystemTag.Id ||
        Controller?.Identity is not { ImageTarget: not null } identity ||
        Esp32ProgramImage.SupportsSystemReference(binding, identity.BytecodeVersion);

    internal void QueueWatchRefresh()
    {
        if (_watchRefreshQueued || !IsControllerConnected || Simulation is null) return;
        _watchRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _watchRefreshQueued = false;
            RefreshSimulation(watchOnly: true);
        }, DispatcherPriority.Background);
    }

    private async void RefreshSimulation(bool watchOnly = false)
    {
        if (_rbpSession is { } rbp)
        {
            await RefreshRbpEditorAsync(rbp);
            return;
        }
        if (Downloading || Controller is not { Identity: { } identity } connection || Simulation is not { } current) return;
        if (_controllerRefresh?.Connection == connection)
        {
            _watchRefreshPending |= watchOnly;
            return;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controllerRefresh = (connection, completion);
        try
        {
            var comparer = LiveReferenceComparer.Instance;
            var limits = identity.Limits;
            var references = (LiveView?.VisibleLiveReferences() ?? [])
                .Where(reference => reference.Binding.Steps.Count <= limits.MaximumReferenceDepth &&
                    SupportsLiveReference(reference.Binding))
                .Distinct(comparer).Take(limits.MaximumWatches).ToArray();
            var desired = references.ToHashSet(comparer);
            var removals = _watchReferences.Where(watch => !desired.Contains(watch.Value)).Select(watch => watch.Key).ToArray();
            var additions = references.Where(reference => !_watchedValues.ContainsKey(reference)).ToArray();
            var updating = removals.Length > 0 || additions.Length > 0;
            if (watchOnly || updating) LiveView?.RefreshLiveValues();
            if (watchOnly && !updating) return;

            var reply = updating
                ? await connection.UpdateWatchAsync(current.Revision, removals, additions.Select(reference => new WatchReference(reference)).ToArray(),
                    limits.DefaultPollMilliseconds)
                : await connection.ReadChangesAsync();
            if (!CurrentConnection()) return;
            var snapshot = reply.Status ?? await connection.ReadAsync();
            if (!CurrentConnection()) return;
            if (ProgramChanged(current, snapshot))
            {
                PublishSimulation(snapshot, fromPoll: true);
                if (!IsProjectOnline && !Downloading && !_uploading && !_onlineEditBusy)
                    DisconnectController("The controller project changed. Connect again to upload or download.");
                else QueueWatchRefresh();
                return;
            }
            if (reply.Error is { } error)
            {
                PublishSimulation(snapshot, fromPoll: true);
                Status(error);
                return;
            }

            if (updating) ApplyWatchUpdate(removals, additions, reply.Values);
            else
                foreach (var change in reply.Values)
                    if (_watchReferences.TryGetValue(change.Handle, out var reference))
                        _watchedValues[reference] = change;

            PublishSimulation(snapshot, fromPoll: true);
            if (updating || reply.Values.Count > 0) LiveView?.RefreshLiveValues();
        }
        catch (Exception exception) when (IsConnectionError(exception))
        {
            if (CurrentConnection())
                DisconnectController(ConnectionMessage(exception, "Controller connection lost."));
        }
        finally
        {
            if (_controllerRefresh?.Completion == completion)
            {
                _controllerRefresh = null;
                if (_watchRefreshPending)
                {
                    _watchRefreshPending = false;
                    QueueWatchRefresh();
                }
            }
            completion.SetResult();
        }

        bool CurrentConnection() => Controller == connection;
    }

    private void ApplyWatchUpdate(IReadOnlyList<int> removals, IReadOnlyList<LiveReference> additions, IReadOnlyList<WatchValue> values)
    {
        if (values.Count != additions.Count) throw new InvalidDataException("The controller returned an unexpected watch count.");
        foreach (var handle in removals)
            if (_watchReferences.Remove(handle, out var reference)) _watchedValues.Remove(reference);

        for (var index = 0; index < additions.Count; index++)
        {
            var reference = additions[index];
            var value = values[index];
            if (!_watchReferences.TryAdd(value.Handle, reference))
                throw new InvalidDataException("The controller returned a duplicate watch handle.");
            _watchedValues.Add(reference, value);
        }
    }

    internal Task<string?> SendControllerCommandAsync(ControllerCommand command,
        string? value = null, Guid targetId = default)
        => SendControllerRequestAsync(connection => connection.ExecuteAsync(command, value: value, targetId: targetId));

    internal Task<string?> SendLiveWritesAsync(Guid revision, IReadOnlyList<LiveWrite> writes)
    {
        if (Downloading || Simulation?.Revision != revision)
            return Task.FromResult<string?>("The loaded program changed. Refresh the controller before writing live values.");
        if (!IsSimulatorTarget && writes.Any(write => Project.GlobalTags.Any(tag =>
            tag.Id == write.Reference.Binding.TagId && tag.IoScope == IoDirection.Input)))
            return Task.FromResult<string?>("The hardware supplies this input's value.");
        return SendControllerRequestAsync(connection => connection.WriteValuesAsync(revision, writes));
    }

    private async Task<string?> SendControllerRequestAsync(Func<ControllerConnection, Task<string?>> execute)
    {
        if (Controller is not { } connection || Simulation is null) return "Connect to the controller to send a command.";
        try
        {
            var result = await execute(connection);
            if (Controller == connection) RefreshSimulation();
            return result;
        }
        catch (Exception exception) when (IsConnectionError(exception))
        {
            var message = ConnectionMessage(exception, "The controller did not confirm the command.");
            if (Controller == connection) DisconnectController(message);
            return message;
        }
    }

    internal string? LiveValueWriteError(LadderProject project, OperandBinding reference) =>
        _rbpSession?.Monitor is { CanWrite: false } ? "RBP monitoring is read-only." :
        _rbpSession?.Monitor?.Mode == SimulatorMode.Fault ? "Live writes are unavailable while the controller is faulted." :
        TagReferences.ValueWriteError(project, reference) ??
        (!IsSimulatorTarget && project.GlobalTags.Any(tag => tag.Id == reference.TagId && tag.IoScope == IoDirection.Input)
            ? "The hardware supplies this input's value." : null);

    // A local copy changes the next build's initial data, never the running program
    // or its watch bindings. Older controllers matching only by revision cannot do this.
    internal bool CanCopyLiveValueToProject => CanWriteLiveValues && Simulation?.ProgramSignature is not null &&
        !_fileAction && !_uploading && !_preparingDownload && !IsConnectingController && !IsNativeFlashing &&
        !IsBuildingTarget && _changingControllerMode is null && OnlineDraft is null && !_onlineEditBusy && _pendingOnlineChange is null;

    internal void CopyLiveValueToInitialValue(Guid routineId, OperandBinding reference, string displayed)
    {
        var routine = routineId == Guid.Empty ? GlobalLiveScope : Project.Routines.Find(item => item.Id == routineId);
        if (!CanCopyLiveValueToProject || routine is null || LiveValueWriteError(Project, reference) is not null ||
            TagReferences.ResolveValueTarget(Project, routine, reference) is not { } target ||
            target.Resolved.Type.IsArray || Catalog.Scalar(target.Resolved.Type.TypeId) is not { } type ||
            string.IsNullOrWhiteSpace(displayed) || !LiveScalar.TryParse(type, displayed, out var value))
        {
            Status("This live value cannot be copied to the project.");
            return;
        }
        var normalized = value.ToString();
        if (TimerValues.WriteError(reference.Steps, normalized) is { } error)
        {
            Status(error);
            return;
        }
        var label = TagReferences.Display(Project, routine, reference);
        if (LiveScalar.TryParse(type, TagReferences.ReadScalarValue(Project, routine, reference), out var initial) && initial == value)
        {
            Status($"{label} already has this initial value.");
            return;
        }
        var message = $"Copied {displayed} to the initial value of {label}. Download to apply it at startup.";
        if (target.BitStorage is not null)
        {
            // Change only the selected bit in the saved word, leaving other initial bits alone.
            if (BooleanOperandValue.For(Project, routine, reference) is { } bit && bit.Value != value.Boolean)
                ApplyProjectEdit(bit.Toggle, message);
            return;
        }
        ApplyProjectEdit(() => target.Root.Value.AtPath(reference.Steps, create: true)!.Scalar = normalized, message);
    }

    internal Task<string?> WriteLiveValueAsync(Guid routineId, OperandBinding reference, string? value, bool toggle = false)
    {
        if (NativeMonitorBusy) return Task.FromResult<string?>("Wait for RBP monitoring to resume before writing live values.");
        var project = OnlineDraft is { } draft && draft.RoutineId == routineId ? draft.Project : Project;
        if (LiveValueWriteError(project, reference) is { } restriction) return Task.FromResult<string?>(restriction);
        if (!CanWriteLiveValues || Simulation is not { } snapshot)
            return Task.FromResult<string?>("Connect to a matching project before writing live values.");
        var routine = routineId == Guid.Empty ? GlobalLiveScope : project.Routines.Find(item => item.Id == routineId);
        if (routine is null || TagReferences.ResolveValueTarget(project, routine, reference) is not { } target ||
            Catalog.Scalar(target.Resolved.Type.TypeId) is not { } type)
            return Task.FromResult<string?>("Choose a scalar live tag value.");

        LiveScalar? parsed = null;
        if (!toggle)
        {
            if (!LiveScalar.TryParse(type, value, out var scalar)) return Task.FromResult<string?>($"Enter a valid {type.Name} value.");
            parsed = scalar;
        }
        var liveReference = LiveReferenceComparer.Scoped(project, routineId, reference);
        return _rbpSession is { } rbp ? WriteRbpValueAsync(rbp, liveReference, parsed, toggle) :
            SendLiveWritesAsync(snapshot.Revision, [new(liveReference, parsed, toggle)]);
    }

    private bool CanTransferProject => Controller is not null && Simulation is not null && !Downloading && !_uploading &&
        _changingControllerMode is null && OnlineDraft is null && _pendingOnlineChange is null && !_onlineEditBusy;

    internal bool CanStartSimulatorDownload => !OnlineEditingLocked && !_preparingDownload && !Downloading &&
        !_uploading && !_onlineEditBusy && !IsBuildingTarget && UsesBuiltInSimulator(BuildCenter.ActiveTarget(Project));

    internal bool CanDownload => !_preparingDownload && CanTransferProject && Simulation?.Mode == SimulatorMode.Stop &&
        HardwareDownloadError() is null;
    internal bool CanUpload => NativeSupportsProjectUpload && !_uploading && !NativeMonitorBusy && _changingControllerMode is null ||
        CanTransferProject && Controller?.Identity?.SupportsProjectUpload == true &&
        Simulation is { Revision: var revision } && revision != Guid.Empty;

    internal void RequestUpload() => RunFileAction(UploadProjectAsync);

    private string? HardwareDownloadError()
    {
        if (Controller is null || IsSimulatorTarget) return null;
        if (Controller.Identity?.ImageTarget is { Profile: var profile } && Project.Target != profile)
        {
            var name = BoardProfiles.Find(profile)?.Name ?? profile.ProfileId;
            return $"Select {name} profile revision {profile.Revision} before downloading to this controller.";
        }
        var bytecodeVersion = Controller.Identity?.BytecodeVersion ?? 0;
        if (_hardwareIoValidation is { } check && check.Project == Project && check.Revision == Project.Revision &&
            check.BytecodeVersion == bytecodeVersion) return check.Error;
        var error = (Controller.Identity?.ImageTarget is not null ? Esp32ProgramImage.CompatibilityError(Project, bytecodeVersion) : null)
            ?? IoConfiguration.HardwareError(Project);
        _hardwareIoValidation = (Project, Project.Revision, bytecodeVersion, error);
        return error;
    }

    private async Task UploadProjectAsync()
    {
        if (!CanUpload) return;
        if (_rbpSession is { } rbp)
        {
            await UploadConnectedRbpProjectAsync(rbp);
            return;
        }
        if (Controller is not { } connection) return;
        _uploading = true;
        PublishSimulation(Simulation);
        try
        {
            if (!await CanReplaceAsync() || Controller != connection) return;
            Status("Uploading project…");
            (string? Project, string? Error) reply;
            SimulatorSnapshot snapshot;
            try
            {
                reply = await connection.UploadAsync();
                if (Controller != connection) return;
                snapshot = await connection.ReadAsync();
            }
            catch (Exception exception) when (IsConnectionError(exception))
            {
                if (Controller == connection)
                    DisconnectController(ConnectionMessage(exception, "The controller upload was interrupted."));
                return;
            }
            if (Controller != connection) return;
            if (reply.Project is null)
            {
                Status(reply.Error ?? "The controller returned an empty upload.");
                return;
            }

            var project = ProjectFile.Deserialize(reply.Project);
            if (UploadedProjectTargetError(connection.Identity!, project) is { } targetError)
            {
                Status(targetError);
                return;
            }
            if (!MatchesControllerProject(snapshot, project))
            {
                Status("The controller project changed during upload. Try again with the current program.");
                return;
            }
            LoadUploadedProject(project);
            PublishSimulation(snapshot);
            Status($"Uploaded {project.Name}. Use Save or Save As to keep a project file.");
        }
        finally
        {
            _uploading = false;
            PublishSimulation(Simulation);
        }
    }

    private void LoadUploadedProject(LadderProject project)
    {
        BuildCenter.SetControllerPath(project, CurrentControllerPath);
        if (project.Id == Project.Id)
        {
            project.Network = Project.Network;
            BuildCenter.PreserveEditorTargets(Project, project);
        }
        LoadProject(project, path: null, savedRevision: Guid.Empty);
    }

    internal async Task ConfirmDownloadAsync()
    {
        if (CanStartSimulatorDownload)
        {
            await ConnectControllerAsync(downloadToSimulator: true);
            return;
        }
        if (!CanDownload || Controller is not { } connection || Simulation is not { } snapshot) return;
        var project = Project;
        var projectRevision = project.Revision;
        bool IsCurrentDownload() => CanTransferProject && Controller == connection && Project == project &&
            project.Revision == projectRevision && Simulation is { Mode: SimulatorMode.Stop } current &&
            !ProgramChanged(snapshot, current);

        ProjectDownload? download;
        _preparingDownload = true;
        PublishSimulation(Simulation);
        try
        {
            download = await PrepareConfirmedDownloadAsync(this, connection, project, IsCurrentDownload);
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            if (IsCurrentDownload()) Status(exception.Message);
            return;
        }
        finally
        {
            _preparingDownload = false;
            PublishSimulation(Simulation);
        }
        if (download is null || !IsCurrentDownload() || !CanDownload) return;

        var result = await OperationProgressDialog.DownloadAsync(this, project.Name, TransferAsync);
        if (result == OperationProgressResult.Canceled) Status("Download canceled.");
        else if (result == OperationProgressResult.Failed && Controller == connection) Status("Download failed.");
        else if (result == OperationProgressResult.Accepted && Project == project)
            await RunDownloadedSimulatorAsync(connection, projectRevision);

        async Task<string?> TransferAsync(OperationProgress progress)
        {
            Downloading = true;
            PublishSimulation(Simulation);
            try
            {
                progress.Report("Checking the controller state…");
                // A watch update may already have changed the controller's handles. Let its reply finish before downloading.
                if (_controllerRefresh is { } refresh && refresh.Connection == connection)
                    await refresh.Completion.Task;
                await progress.CheckpointAsync();
                if (Controller != connection) return "The controller disconnected before download.";
                var current = await connection.ReadAsync();
                if (Controller != connection) return "The controller disconnected before download.";
                if (Project != project || project.Revision != projectRevision)
                    return "The open project changed. Review it before downloading again.";
                var programChanged = ProgramChanged(snapshot, current);
                if (programChanged && !MatchesControllerProject(current, project))
                {
                    const string message = "The controller project changed. Connect again to upload or download.";
                    DisconnectController(message);
                    return message;
                }
                if (programChanged || current.Mode != SimulatorMode.Stop)
                {
                    PublishSimulation(current);
                    return "The controller program or mode changed. Review the controller before downloading again.";
                }

                await progress.CheckpointAsync();
                progress.Report("Downloading the project…");
                Status("Downloading project…");
                var error = await SendControllerRequestAsync(active => SendProjectDownloadAsync(active, download, current.Revision));
                if (Controller != connection) return error is null ? "The controller disconnected during download." :
                    $"{error} Reconnect to check the loaded project.";
                if (error is not null) return error;

                await progress.CheckpointAsync();
                progress.Report("Verifying the downloaded project…");
                var downloaded = await connection.ReadAsync();
                if (Controller != connection) return "The controller disconnected before the download could be verified.";
                if (!MatchesControllerProject(downloaded, Project))
                {
                    const string message = "The controller project changed after download. Connect again to review it.";
                    DisconnectController(message);
                    return message;
                }
                PublishSimulation(downloaded);
                if (IsSimulatorTarget)
                {
                    Status("Download complete. The simulator is stopped.");
                    progress.SuccessNextStep = SimulatorDownloadNextStep;
                }
                else
                {
                    Status("Download complete. The controller is stopped. Choose Run to start scanning.");
                    progress.SuccessNextStep = "Click OK to return to monitoring.";
                }
                return null;
            }
            catch (Exception exception) when (IsConnectionError(exception) &&
                !(exception is OperationCanceledException && progress.StopRequested))
            {
                var message = ConnectionMessage(exception, "Reconnect to check the downloaded project.");
                if (Controller == connection) DisconnectController(message);
                return message;
            }
            finally
            {
                Downloading = false;
                PublishSimulation(Simulation);
                QueueWatchRefresh();
            }
        }
    }

    private Task RunDownloadedSimulatorAsync(ControllerConnection connection, Guid revision)
    {
        if (Controller != connection || !IsSimulatorTarget || !UsesBuiltInSimulator(BuildCenter.ActiveTarget(Project)))
            return Task.CompletedTask;

        return ChangeControllerModeAsync(connection, () => SendControllerRequestAsync(async active =>
        {
            // The completion dialog can stay open while another client changes the simulator.
            var current = await active.ReadAsync();
            if (Controller != connection || Project.Revision != revision || current.Revision != revision ||
                !MatchesControllerProject(current, Project) || current.Mode != SimulatorMode.Stop || current.Scans != 0)
                return "Download complete. The simulator state changed. Check its status before running.";
            if (RunBlockedByErrors) return "Download complete. Resolve project errors before running.";
            return await active.ExecuteAsync(ControllerCommand.Run);
        }), "Download complete. Simulator started.");
    }

    internal Task ToggleControllerModeAsync()
    {
        if (LiveConnection is not { } connection || !CanToggleControllerMode) return Task.CompletedTask;
        var mode = Simulation?.Mode == SimulatorMode.Run ? SimulatorMode.Stop : SimulatorMode.Run;
        if (_rbpSession is { Monitor: { } monitor } rbp)
            return ChangeControllerModeAsync(connection,
                () => SendRbpCommandAsync(rbp, monitor, ct => monitor.SetModeAsync(mode, ct), mode.ToString()),
                $"{mode} command accepted.");
        return ChangeControllerModeAsync(connection,
            () => SendControllerCommandAsync(mode == SimulatorMode.Run ? ControllerCommand.Run : ControllerCommand.Stop),
            $"{mode} command accepted.");
    }

    private async Task ChangeControllerModeAsync(object connection, Func<Task<string?>> change, string success)
    {
        _changingControllerMode = connection;
        PublishSimulation(Simulation);
        try
        {
            var error = await change();
            if (LiveConnection == connection) Status(error ?? success);
        }
        finally
        {
            if (_changingControllerMode == connection) _changingControllerMode = null;
            PublishSimulation(Simulation);
        }
    }

    private static string ConnectionMessage(Exception exception, string context) =>
        exception is OperationCanceledException ? $"{context} The request timed out." : $"{context} {exception.Message}";

    private static bool IsConnectionError(Exception exception) => exception is IOException or InvalidDataException or
        System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException or
        SocketException or OperationCanceledException or TimeoutException or CborContentException or InvalidOperationException or OverflowException;

    private static bool ProgramChanged(SimulatorSnapshot? previous, SimulatorSnapshot? current) =>
        previous?.Revision != current?.Revision || previous?.ProgramSignature != current?.ProgramSignature;

    private void PublishSimulation(SimulatorSnapshot? snapshot, bool fromPoll = false)
    {
        var previous = Simulation;
        var programChanged = ProgramChanged(previous, snapshot);
        var statusChanged = programChanged || previous?.Mode != snapshot?.Mode || previous?.Fault != snapshot?.Fault;
        if (programChanged)
        {
            _watchReferences.Clear();
            _watchedValues.Clear();
        }
        Simulation = snapshot;
        if (_buttonPresses.Count > 0 && !CanPressMomentaryButton) ReleaseMomentaryButtons();
        ObserveOnlineRevision(snapshot, Controller?.Endpoint);
        if (fromPoll && !statusChanged)
        {
            if (IsSimulatorTarget && _workspace.Content is BuildCenterView view) view.ShowControllerDetails();
            return;
        }

        UpdateControllerPanel();
        _undoItem.IsEnabled = !OnlineEditingLocked && _undo.Count > 0;
        _redoItem.IsEnabled = !OnlineEditingLocked && _redo.Count > 0;
        RefreshVisibleControllerView();
        if (programChanged) LiveView?.RefreshLiveValues();
    }

    private void RefreshVisibleControllerView()
    {
        switch (_workspace.Content)
        {
            case LadderView ladder:
                ladder.ShowSimulation();
                UpdateWorkspaceHeaderDivider();
                break;
            case TagsView tags: tags.ShowSimulation(); break;
            case BuildCenterView buildCenter: buildCenter.ShowController(); break;
            case BuildTargetsView targets: targets.RefreshActions(); break;
            case ProjectView project: project.RefreshEditingState(); break;
            case RoutinesView routines: routines.RefreshEditingState(); break;
            case TypesView types: types.RefreshEditingState(); break;
        }
    }

    internal void ShowControllerModeCommand(Button button, SimulatorMode? mode)
    {
        var running = mode == SimulatorMode.Run;
        button.IsVisible = !RbpMonitorOnly && mode is SimulatorMode.Run or SimulatorMode.Stop;
        button.IsEnabled = button.IsVisible && CanToggleControllerMode;
        ShellStyle.Command(button, running ? "Stop" : "Run", running ? ShellIcon.Stop : ShellIcon.Run);
        ToolTip.SetTip(button, button.IsVisible ? ControllerModeHelp : null);
    }

    private void SetSidebarActionsExpanded(bool expanded)
    {
        _sidebarActions.IsVisible = expanded;
        _sidebarChevron.RenderTransform = expanded ? new RotateTransform(180) : null;
        var label = expanded ? "Hide controller actions" : "Show controller actions";
        AutomationProperties.SetName(_sidebarControllerToggle, label);
        ToolTip.SetTip(_sidebarControllerToggle, label);
    }

    private void UpdateControllerPanel()
    {
        UpdateBackButton();
        var controller = Controller;
        var connecting = _controllerConnectCancellation is not null;
        var supported = SupportsControllerConnection;
        var activeTarget = BuildCenter.ActiveTarget(Project);
        foreach (var item in _navigation.Items.OfType<ListBoxItem>())
            if (item.Tag is Page { Kind: PageKind.BuildTarget } page)
                UpdateTargetAvailability(item, page.TargetId);
        var nativeTarget = UsesNativeMonitor(activeTarget);
        var secure = BuildCenter.UsesRbpSecureTcp(activeTarget);
        _controllerPath.PlaceholderText = secure ? $"COM3 or 192.168.1.50:{HardwareControllerPort}" :
            nativeTarget ? "COM port (e.g. COM3)"
            : UsesBuiltInSimulator(activeTarget) ? "localhost or 127.0.0.1" : "IP address (e.g. 192.168.1.50)";
        ToolTip.SetTip(_controllerPath, secure ? "Select a USB COM port or enter the ESP32 address for paired Secure TCP." :
            nativeTarget ? "Enter the controller's Windows COM port." :
            "Use localhost for Simulator. For hardware, enter the board's IP address or IP:port.");
        _controllerPath.IsReadOnly = IsControllerConnected || connecting || IsNativeFlashing || !supported;
        _controllerPortPicker.IsVisible = nativeTarget && OperatingSystem.IsWindows();
        _controllerPortPicker.IsEnabled = !_controllerPath.IsReadOnly;
        _connectController.IsEnabled = CanToggleControllerConnection;
        var disconnect = IsControllerConnected;
        ShellStyle.Command(_connectController, disconnect ? "Disconnect" : "Connect",
            disconnect ? ShellIcon.Disconnect : ShellIcon.Connect);
        var connectionStatus = ControllerStatus;
        var mode = ControllerDisplayMode;
        _controllerSummary.IsVisible = disconnect || connecting;
        var target = BuildCenter.ActiveTarget(Project)?.Name ?? "Controller";
        _controllerSummary.Text = $"{target} · {(mode?.ToString() ?? connectionStatus)}";
        ShellStyle.ShowControllerMode(_controllerSummary, mode);
        _sidebarController.Text = disconnect ? target : "Offline";
        _sidebarControllerMode.Text = mode?.ToString() ?? connectionStatus;
        _sidebarControllerToggle.IsVisible = disconnect;
        if (!disconnect && _sidebarActions.IsVisible) SetSidebarActionsExpanded(false);
        ShowControllerModeCommand(_sidebarModeCommand, disconnect ? mode : null);
        _sidebarDisconnect.IsEnabled = disconnect && CanToggleControllerConnection;
        ShellStyle.ShowSidebarControllerMode(_sidebarControllerHeader, disconnect ? mode : null);
        ShellStyle.ShowSidebarControllerMode(_sidebarControllerToggle, disconnect ? mode : null);
        AutomationProperties.SetName(_sidebarControllerHeader, disconnect ? $"Open {_controllerSummary.Text}" : "Open Build and Connect · Offline");
        ToolTip.SetTip(_sidebarControllerHeader, disconnect ? $"{_controllerSummary.Text}\nOpen target" : "Open Build and Connect");
        var tip = controller?.Identity is { } identity
            ? $"{controller.Endpoint} · Runtime {identity.RuntimeVersion} · Protocol {ControllerProtocol.Version} · Bytecode {identity.BytecodeVersion}"
            : NativeConnectionDetail ?? controller?.Endpoint.ToString();
        var summaryTip = string.IsNullOrEmpty(tip) ? _controllerSummary.Text : $"{_controllerSummary.Text}\n{tip}";
        ToolTip.SetTip(_controllerSummary, Simulation?.Fault is { } fault ? $"{summaryTip}\n{fault.Message}" : summaryTip);
    }
}
