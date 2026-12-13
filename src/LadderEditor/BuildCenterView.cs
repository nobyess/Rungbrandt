using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class BuildCenterView : UserControl, IProjectView
{
    private sealed record BuildFailure(string Fingerprint, string Error);

    private const string BuildAndDownloadLabel = "Build & Download";
    private readonly MainWindow _host;
    private readonly ScrollViewer _scroll;
    private readonly Button _targetDetails;
    private readonly TextBlock _platformName = BodyText();
    private readonly Button _switchToNative;
    private readonly Control _connectionControls;
    private readonly Control _inspectedConnection;
    private readonly Button _modeController;
    private readonly TextBlock _controllerState = Ui.Text("", bold: true);
    private readonly TextBox _controllerStatus = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MinLines = 6, MaxLines = 6, BorderThickness = new Thickness(0), Padding = new Thickness(0)
    };
    private readonly TextBox _inspectedPath = ShellStyle.PortField(readOnly: true);
    private readonly Button _inspectedConnect;
    private readonly Button _faultLocation;
    private readonly WrapPanel _faultPanel;
    private readonly Button _download;
    private readonly Button _upload;
    private readonly Control _mappingPanel;
    private readonly Button _configureMapping;
    private readonly TextBlock _mappingSummary = BodyText();
    private readonly ContentControl _pinMap = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Border _programActionsRow = null!;

    private readonly Dictionary<Guid, BuildFailure> _failures = [];
    private ProjectBuildTarget? _target;
    private Guid? _displayedTargetId;
    private string? _restriction;
    private string? _inputFingerprint;
    private bool _building;
    private bool _refreshAfterBuild;

    public BuildCenterView(MainWindow host)
    {
        _host = host;
        _platformName.VerticalAlignment = VerticalAlignment.Center;
        _platformName.TextAlignment = TextAlignment.Center;
        _targetDetails = Ui.Button("Target Details…", () => _host.RunFileAction(ShowTargetDetailsAsync));
        ShellStyle.Command(_targetDetails, "Target Details…", ShellIcon.Edit);
        var metadata = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Center,
            ItemsAlignment = WrapPanelItemsAlignment.Center
        };
        metadata.Children.AddRange([_platformName, _targetDetails]);

        _switchToNative = Ui.Button("Switch to Native Code", SwitchToNative);
        ShellStyle.PrimaryAction(_switchToNative);
        _download = Ui.Button(BuildAndDownloadLabel, () => _host.RunFileAction(_host.ConfirmDownloadAsync));
        _upload = Ui.Button("Upload", _host.RequestUpload);
        ShellStyle.Command(_download, BuildAndDownloadLabel, ShellIcon.Download);
        ShellStyle.PrimaryAction(_download);
        ToolTip.SetShowOnDisabled(_download, true);
        ShellStyle.Command(_upload, "Upload", ShellIcon.Upload);
        ToolTip.SetShowOnDisabled(_upload, true);
        _connectionControls = host.CreateControllerConnectionControls();
        _modeController = Ui.Button("Run", async () =>
        {
            if (IsActive) await _host.ToggleControllerModeAsync();
        });
        _modeController.MinWidth = 72;
        _modeController.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTip.SetShowOnDisabled(_modeController, true);
        _inspectedConnect = Ui.Button("Connect", async () =>
        {
            if (_target is { } target) await ToggleTargetConnectionAsync(target.Id);
        });
        ShellStyle.Command(_inspectedConnect, "Connect", ShellIcon.Connect);
        _inspectedConnect.MinWidth = 108;
        _inspectedConnect.HorizontalAlignment = HorizontalAlignment.Center;
        var inspectedAddress = SettingsLayout.Columns(_inspectedPath, _inspectedConnect, "*,Auto", stackBelow: 270);
        _inspectedConnection = SettingsLayout.Row(SettingsLayout.Field("Port/Address", inspectedAddress));
        _faultLocation = Ui.Button("Show Fault Location", _host.ShowSimulatorFault);
        var clearFault = Ui.Button("Clear Fault", async () =>
        {
            var error = await _host.SendControllerCommandAsync(ControllerCommand.ClearFault);
            _host.Status(error ?? "Controller stopped. Choose Run to resume the scan.");
        });
        _faultPanel = new WrapPanel
        {
            ItemSpacing = 6, LineSpacing = 5, IsVisible = false,
            Children = { clearFault, _faultLocation }
        };
        _configureMapping = Ui.Button("Configure…", OpenMapping);
        ShellStyle.Command(_configureMapping, "Configure…", ShellIcon.Io);
        _mappingSummary.VerticalAlignment = VerticalAlignment.Center;
        _mappingPanel = SettingsLayout.Card("I/O Mapping", _pinMap, Ui.Row(_mappingSummary, _configureMapping));

        AutomationProperties.SetName(_inspectedPath, "Port/Address");
        AutomationProperties.SetName(_controllerStatus, "Controller details");
        _controllerStatus.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        ShellStyle.Muted(_platformName);
        ShellStyle.Muted(_mappingSummary);

        var content = new StackPanel
        {
            Spacing = 9,
            Children =
            {
                metadata, ConnectionPanel(), ProgramPanel(), _mappingPanel
            }
        };
        ShellStyle.BuildPageColumn(content);
        _scroll = new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Content = ShellStyle.Workspace(_scroll);
        AttachedToVisualTree += (_, _) =>
        {
            if (!_refreshAfterBuild) return;
            _refreshAfterBuild = false;
            Refresh();
        };
    }

    internal bool IsBuilding => _building;
    internal Guid? DisplayedTargetId => _target?.Id;

    private bool IsActive => _target is { } target && target.Id == _host.Project.ActiveBuildTargetId;
    private bool CanActivateTarget => !_building && _host.CanEditIoConfiguration;
    private bool CanEditTarget => IsActive && CanActivateTarget;
    private bool CanConfigureMapping => CanEditTarget && _target?.Board is { } board && BoardProfiles.Find(board) is not null;
    private bool OffersNativeSwitch => _target is { System: BuildSystem.VmLimited or BuildSystem.VmAdvanced, Board: not null } target &&
        NativeLadderCompiler.SupportsTarget(target.Board);

    private BuildFailure? CurrentFailure => _target is { } target &&
        _failures.GetValueOrDefault(target.Id) is { } failure && failure.Fingerprint == _inputFingerprint ? failure : null;

    private TargetBuildSummary? CurrentBuild => _target?.LastBuild is { } build &&
        build.System == _target.System && build.InputFingerprint == _inputFingerprint && CurrentFailure is null &&
        (_target.System != BuildSystem.NativeCode || (MainWindow.UsesNativeMonitor(_target) &&
            build.ArduinoFqbn == NativeFqbn(_target))) ? build : null;

    internal void ShowTarget(Guid id)
    {
        var changed = _displayedTargetId != id;
        _displayedTargetId = id;
        Refresh();
        if (changed) _scroll.Offset = default;
    }

    public void Refresh()
    {
        var project = _host.Project;
        _target = project.BuildTargets.FirstOrDefault(target => target.Id == _displayedTargetId);
        _restriction = _target is { } target ? BuildCenter.BuildRestriction(target.System, target.Board) : null;
        _inputFingerprint = _target is { } selected ? BuildCenter.InputFingerprint(project, selected) : null;

        var ids = project.BuildTargets.Select(target => target.Id).ToHashSet();
        foreach (var id in _failures.Keys.Where(id => !ids.Contains(id)).ToArray()) _failures.Remove(id);
        _scroll.IsVisible = _target is not null;
        if (_target is { } current)
        {
            _platformName.Text = PlatformName(current);
            RefreshBuildTools();
            UpdateMapping(project, current);
        }
        ShowController();
    }

    internal void ShowController()
    {
        var connection = _host.Controller;
        var connected = _host.IsControllerConnected;
        var snapshot = _host.Simulation;
        var identity = connection?.Identity;
        var available = _target is not null && _restriction is null;
        var native = MainWindow.UsesNativeMonitor(_target);
        var matchesTarget = IsActive && (identity?.ImageTarget is { } image
            ? _target?.System == BuildSystem.VmLimited && image.Profile == _target.Board
            : identity is not null && (_target?.System == BuildSystem.VmAdvanced || _host.IsSimulatorTarget));

        _configureMapping.IsEnabled = CanConfigureMapping;
        _switchToNative.IsVisible = OffersNativeSwitch;
        _switchToNative.IsEnabled = CanEditTarget;
        _connectionControls.IsVisible = IsActive && available;
        _inspectedConnection.IsVisible = !_connectionControls.IsVisible;
        _inspectedPath.Text = _target?.ControllerPath ?? (_target?.System == BuildSystem.VmAdvanced ? "localhost" : "");
        _inspectedConnect.IsEnabled = available && (connected || CanActivateTarget);
        _download.IsVisible = _target is not null && !native;
        _upload.IsVisible = available && IsActive && (!native || _host.NativeSupportsProjectUpload);
        _download.IsEnabled = _download.IsVisible && available && !_building &&
            (matchesTarget && _host.CanDownload || IsActive && _host.CanStartSimulatorDownload);
        _upload.IsEnabled = _upload.IsVisible && (native || matchesTarget) && _host.CanUpload;
        ToolTip.SetTip(_upload, native ? "Open the editable project stored in controller flash."
            : _target?.System == BuildSystem.VmLimited && identity is { SupportsProjectUpload: false }
            ? "ESP32 firmware 0.9.0 or later is required to upload its stored project."
            : identity?.ImageTarget is not null ? "Open the editable project stored in controller flash."
                : "Open the controller's loaded project and live values.");

        var downloadHelp = !_download.IsVisible || _download.IsEnabled ? null
            : _restriction ?? (_host.Downloading || _building ? "Preparing or downloading the program…"
            : connection is null || !matchesTarget ? "Connect to the selected target to download its program."
            : snapshot?.Mode != SimulatorMode.Stop ? "Stop the controller to download."
            : "Check the controller and project before downloading.");
        SetDownloadHelp(_download, downloadHelp);
        RefreshDeploymentSetup();
        ShowControllerStatus();
    }

    internal void ShowControllerStatus()
    {
        var active = IsActive;
        var mode = active && _restriction is null && _host.IsControllerConnected ? _host.ControllerDisplayMode : null;
        _controllerState.Text = mode switch
        {
            SimulatorMode.Run => "Running",
            SimulatorMode.Stop => "Stopped",
            SimulatorMode.Fault => "Fault",
            _ => _restriction is not null ? "Connection unavailable" : active ? _host.ControllerStatus : "Disconnected"
        };
        ShellStyle.ShowControllerMode(_controllerState, mode);

        var running = mode == SimulatorMode.Run;
        _modeController.IsVisible = mode is SimulatorMode.Run or SimulatorMode.Stop;
        _modeController.IsEnabled = _modeController.IsVisible && _host.CanToggleControllerMode;
        ShellStyle.Command(_modeController, running ? "Stop" : "Run", running ? ShellIcon.Stop : ShellIcon.Run);
        ToolTip.SetTip(_modeController, _modeController.IsVisible ? _host.ControllerModeHelp : null);

        _faultPanel.IsVisible = mode == SimulatorMode.Fault && _host.Controller?.Identity is not null;
        _faultLocation.IsEnabled = _host.IsProjectOnline && _host.Simulation?.Fault is { RoutineId: var routine } && routine != Guid.Empty;
        ShowControllerDetails();
    }

    internal void ShowControllerDetails()
    {
        var active = IsActive;
        var mode = active ? _host.ControllerDisplayMode : null;
        var connection = _host.Controller;
        var runtime = !active ? null : connection?.Identity is { } identity
            ? $"{connection.Endpoint} · Runtime {identity.RuntimeVersion} · Bytecode {identity.BytecodeVersion}"
            : _host.NativeConnectionDetail;
        var fault = mode == SimulatorMode.Fault ? _host.Simulation?.Fault?.Message ?? "The controller reported a fault." : null;
        var hint = !active && _host.IsControllerConnected ? $"Connected to {BuildCenter.ActiveTarget(_host.Project)?.Name}."
            : _restriction is not null ? _restriction
            : active && _host.IsNativeRecovering ? "Live values are unavailable while reconnecting."
            : active && _host.NativeModeUpgradeRequired ? MainWindow.NativeModeUpgradeMessage : null;
        var diagnostics = active && _host.NativeDiagnostics is { } timing
            ? $"Peak scan {timing.PeakScanUs:N0} µs · Longest monitor gap {timing.MaxMonitorGapMs:N0} ms · " +
                $"Scan overruns {timing.ScanOverruns:N0} · Partial frame timeouts {timing.PartialFrameTimeouts:N0} · " +
                $"Uptime {timing.UptimeMs / 1000:N0} s"
            : null;
        var simulatorError = MainWindow.UsesBuiltInSimulator(_target) ? _host.SimulatorStartError ?? _host.SimulatorStorageError : null;
        var scans = active && _host.IsSimulatorTarget && _host.Simulation is { } simulation
            ? $"{simulation.Scans:N0} scans" : null;
        var text = string.Join(Environment.NewLine, new[] { fault, simulatorError, runtime, scans, hint, diagnostics }.Where(line => !string.IsNullOrEmpty(line)));
        if (_controllerStatus.Text != text) _controllerStatus.Text = text;
    }

    private async Task ToggleTargetConnectionAsync(Guid targetId)
    {
        var project = _host.Project;
        if (project.BuildTargets.FirstOrDefault(target => target.Id == targetId) is not { } chosen ||
            !MainWindow.SupportsControllerConnectionFor(chosen)) return;
        if (project.ActiveBuildTargetId != targetId)
        {
            if (_host.IsControllerConnected)
            {
                var activeName = BuildCenter.ActiveTarget(project)?.Name ?? "the current target";
                _host.Status($"Disconnect from {activeName} before connecting to {chosen.Name}.");
                return;
            }
            if (!CanActivateTarget) return;
            _host.EditBuildTargets(() => BuildCenter.Activate(project, targetId), $"Selected {chosen.Name}.");
        }
        if (_host.Project.ActiveBuildTargetId == targetId) await _host.ToggleControllerConnectionAsync();
    }

    private async Task ShowTargetDetailsAsync()
    {
        if (_target is not { } target) return;
        var project = _host.Project;
        var originalName = target.Name;
        var originalDescription = target.Description;
        var editable = CanEditTarget;
        var name = new TextBox { Text = originalName, IsReadOnly = !editable };
        var description = new TextBox
        {
            Text = originalDescription, IsReadOnly = !editable, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 104, PlaceholderText = "Add a target description"
        };
        AutomationProperties.SetName(name, "Target name");
        AutomationProperties.SetName(description, "Description");
        description.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        var nameError = BodyText("Enter a unique target name.");
        nameError.IsVisible = false;
        ShellStyle.ShowControllerMode(nameError, SimulatorMode.Fault);
        var nameField = new StackPanel { Spacing = 4, Children = { Ui.Labeled("Target name", name), nameError } };
        var dialog = new Window
        {
            Title = "Target Details", Width = 430, CanResize = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        var cancel = Ui.Button(editable ? "Cancel" : "Close", () => dialog.Close(false));
        cancel.IsCancel = true;
        var apply = Ui.Button("Apply", () => dialog.Close(true));
        ShellStyle.PrimaryAction(apply);
        apply.IsDefault = editable;
        apply.IsVisible = editable;
        apply.IsEnabled = false;
        name.TextChanged += (_, _) => UpdateApply();
        description.TextChanged += (_, _) => UpdateApply();
        var actions = Ui.Row(cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        dialog.Content = ShellStyle.Section(new StackPanel
        {
            Spacing = 10, Children = { nameField, Ui.Labeled("Description", description), actions }
        }, new Thickness(12), new Thickness(0));
        dialog.Opened += (_, _) =>
        {
            name.Focus();
            if (editable) name.SelectAll();
        };

        if (!await dialog.ShowDialog<bool>(_host) || !editable || !CanEditTarget || !ReferenceEquals(_host.Project, project) ||
            _target != target || target.Name != originalName || target.Description != originalDescription) return;
        var updatedName = name.Text?.Trim() ?? "";
        var updatedDescription = description.Text ?? "";
        var renamed = updatedName != originalName;
        if (!IsValidName(updatedName) || (!renamed && updatedDescription == originalDescription)) return;
        _host.Edit(() =>
        {
            if (renamed) BuildCenter.RenameTarget(project, target.Id, updatedName);
            target.Description = updatedDescription;
        }, $"Updated target details for {updatedName}.", tree: renamed);
        _targetDetails.Focus();

        bool IsValidName(string candidate) => candidate.Length != 0 && !project.BuildTargets.Any(other =>
            other.Id != target.Id && other.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));

        void UpdateApply()
        {
            var candidate = name.Text?.Trim() ?? "";
            var valid = IsValidName(candidate);
            nameError.IsVisible = editable && !valid;
            apply.IsEnabled = editable && valid && (candidate != originalName || (description.Text ?? "") != originalDescription);
        }
    }

    private async void OpenMapping()
    {
        if (CanConfigureMapping) await IoMappingDialog.ShowAsync(_host);
    }

    private void UpdateMapping(LadderProject project, ProjectBuildTarget target)
    {
        var profile = BoardProfiles.Find(target.Board);
        var bindings = IsActive ? project.IoBindings : target.IoBindings;
        _mappingPanel.IsVisible = profile is not null;
        _pinMap.Content = profile is { Pinout: not null } ? new IoPinMapView(profile, bindings, project.GlobalTags) : null;
        _pinMap.IsVisible = _pinMap.Content is not null;
        var total = project.GlobalTags.Count(tag => tag.IoScope.HasValue);
        var assigned = bindings.Count(binding => binding.Pin.HasValue);
        _mappingSummary.Text = total == 0 ? "No I/O tags" : assigned == total ? $"{Count(assigned)} assigned" :
            $"{Count(assigned)} of {Count(total)} assigned";
    }

    private async Task<string?> BuildAsync(OperationProgress progress, bool allowReuse)
    {
        if (_building || _target is not { } target || !MainWindow.UsesNativeMonitor(target) ||
            _restriction is not null || _inputFingerprint is not { } fingerprint)
            return "The selected target is unavailable for building.";
        var project = _host.Project;
        _building = true;
        _host.RefreshBuildTargetsPage();
        ShowController();
        try
        {
            _host.Status($"Building {target.Name}…");
            progress.Report("Checking Arduino CLI and board options…");
            var fqbn = NativeFqbn(target);
            var session = _host.Toolchains.Current;
            var tools = await session.CheckForBuildAsync(fqbn);
            RefreshBuildTools();
            if (session.NeedsDiscovery) _ = _host.DiscoverBuildToolsAsync();
            if (!tools.Ready) throw new InvalidOperationException(tools.Error ?? "Check your installation in Edit → Arduino Setup.");
            await progress.CheckpointAsync();
            if (_target != target || _host.Project != project || _inputFingerprint != fingerprint || NativeFqbn(target) != fqbn)
                return "The selected target changed before building.";
            progress.Report($"Arduino CLI {tools.Installation!.Version} · {tools.Board!.Name} {tools.Board.Version}");
            if (allowReuse && CurrentBuild is not null && FindArtifact(target.Id, fingerprint, fqbn) is not null)
            {
                progress.Report("Using the current build.");
                return null;
            }
            _nativeArtifact = null;
            var document = ProjectFile.Serialize(project);
            var summary = await BuildNativeAsync(document, target.Id, tools, progress);
            _failures.Remove(target.Id);
            _host.RecordBuildSummary(project, target.Id, summary);
            return null;
        }
        catch (Exception exception) when (NativeToolError(exception) || exception is JsonException)
        {
            _failures[target.Id] = new(fingerprint, exception.Message);
            return exception.Message;
        }
        finally
        {
            _building = false;
            _host.RefreshBuildTargetsPage();
            if (ReferenceEquals(project, _host.Project) || IsLoaded) Refresh();
            else _refreshAfterBuild = true;
        }
    }

    private void SwitchToNative()
    {
        if (!OffersNativeSwitch || !CanEditTarget || _target is not { } target) return;
        _failures.Remove(target.Id);
        var project = _host.Project;
        _host.EditBuildTargets(() => BuildCenter.ChangeSystem(project, target.Id, BuildSystem.NativeCode),
            $"Switched {target.Name} to Native Code. Choose Build & Download to deploy.");
    }

    private static void SetDownloadHelp(Button button, string? text)
    {
        ToolTip.SetTip(button, text);
        AutomationProperties.SetHelpText(button, text);
    }

    private Control ProgramPanel()
    {
        var setup = DeploymentSetupPanel();
        ShellStyle.PrimaryAction(_flashNative);
        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.AddRange([_switchToNative, _upload, _buildOnly, _flashNative, _download]);

        _programActionsRow = SettingsLayout.Row(actions);
        return SettingsLayout.Card("Program & Deploy", SettingsLayout.Group(_nativeDeployment, setup, _programActionsRow));
    }

    private Control ConnectionPanel()
    {
        var header = Ui.Grid("Auto,*,Auto");
        header.ColumnSpacing = 6;
        header.MinHeight = 20;
        header.Place(ShellStyle.StatusDot(_controllerState), 0);
        header.Place(_controllerState, 1);
        header.Place(_modeController, 2);
        var status = ShellStyle.Card(new StackPanel
        {
            Spacing = 4, Children = { header, _faultPanel, _controllerStatus }
        }, new Thickness(8, 5));
        return SettingsLayout.Card("Connect & Monitor", SettingsLayout.Group(_connectionControls, _inspectedConnection,
            SettingsLayout.Row(SettingsLayout.Field("Controller Status", status, VerticalAlignment.Top), divider: true)));
    }

    private static string PlatformName(ProjectBuildTarget target)
    {
        var board = BuildCenter.Boards.FirstOrDefault(item => item.Target == target.Board)?.Name ?? target.Board?.ProfileId;
        var system = BuildCenter.SystemName(target.System);
        return board is null ? system : $"{board} · {system}";
    }

    private static TextBlock BodyText(string? text = null) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string Count(int count) => count.ToString("N0", CultureInfo.CurrentCulture);
}
