using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class BuildCenterView
{
    private sealed record NativeArtifact(Guid TargetId, string Fingerprint, string BuildId, NativeBuildArtifact File,
        Guid? TcpCatalogId);
    private (Guid Project, Guid Target, string Fingerprint, string Address, string Device)? _verifiedTcp;

    private readonly CheckBox _storeNativeProject = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _nativeBootloader = new()
    {
        ItemsSource = new[] { "Standard", "Old Bootloader" }, HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBox _fixedNativeBootloader = new() { IsReadOnly = true, IsTabStop = false };
    private readonly TextBox _nativePort = ShellStyle.PortField("USB COM port (e.g. COM3)");
    private Control _nativeDeployment = null!;
    private Control _nativePortField = null!;
    private Button _buildOnly = null!;
    private Button _flashNative = null!;
    private NativeArtifact? _nativeArtifact;
    private bool _syncingNativePort;

    internal static string NativeFqbn(ProjectBuildTarget target) =>
        (target.Board is { } board ? ArduinoTargets.Fqbn(board, target.ArduinoOldBootloader) : null)
        ?? throw new InvalidOperationException("This target has no Arduino build profile.");

    private bool CanBuildNative => CanEditTarget && MainWindow.UsesNativeMonitor(_target) && _restriction is null;
    private bool CanFlashNative => CanBuildNative && OperatingSystem.IsWindows();
    private string? NativeFlashPort => MainWindow.ReadNativeSerialPort(_target?.DownloadPath?.Trim() ?? "");

    private Control NativeDeploymentPanel()
    {
        const string storeLabel = "Store Project In Download";
        AutomationProperties.SetName(_storeNativeProject, storeLabel);
        AutomationProperties.SetName(_nativeBootloader, "Bootloader");
        AutomationProperties.SetName(_fixedNativeBootloader, "Bootloader");
        AutomationProperties.SetName(_nativePort, "Download USB port");
        ToolTip.SetShowOnDisabled(_storeNativeProject, true);
        _storeNativeProject.Click += (_, _) =>
        {
            if (!CanEditTarget || _target is not { } target || !MainWindow.UsesNativeMonitor(target)) return;
            if (!BuildCenter.SupportsRbpProjectUpload(target)) return;
            var store = _storeNativeProject.IsChecked == true;
            if (store != BuildCenter.UsesNativeProject(target))
                _host.EditBuildTargets(() => target.StoreRbpProject = store,
                    $"Project storage {(store ? "enabled" : "disabled")} for {target.Name}. Choose Build & Download to apply.");
        };
        _nativeBootloader.SelectionChanged += (_, _) =>
        {
            if (!CanEditTarget || _target is not { } target || target.Board != BuildCenter.ArduinoNano ||
                _nativeBootloader.SelectedIndex is not (0 or 1)) return;
            var oldBootloader = _nativeBootloader.SelectedIndex == 1;
            if (target.ArduinoOldBootloader != oldBootloader)
                _host.EditBuildTargets(() => target.ArduinoOldBootloader = oldBootloader, "Updated Nano bootloader.");
        };
        _nativePort.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty && !_syncingNativePort && CanFlashNative && _target is { } target)
            {
                _host.SetDownloadPath(target, _nativePort.Text?.Trim());
                UpdateNativeFlashControls();
            }
        };
        _nativePortField = _host.CreateControllerPortField(_nativePort, "Choose a deployment COM port", () =>
        {
            var project = _host.Project;
            var target = _target;
            return port =>
            {
                if (CanFlashNative && ReferenceEquals(project, _host.Project) && ReferenceEquals(target, _target))
                    _nativePort.Text = port;
            };
        });
        _buildOnly = Ui.Button("Build", () => _host.RunFileAction(BuildOnlyAsync));
        ToolTip.SetShowOnDisabled(_buildOnly, true);
        _flashNative = Ui.Button(BuildAndDownloadLabel, () => _host.RunFileAction(DownloadNativeAsync));
        ShellStyle.Command(_flashNative, BuildAndDownloadLabel, ShellIcon.Download);
        ToolTip.SetShowOnDisabled(_flashNative, true);
        var storage = Ui.Grid("*,Auto");
        storage.Place(Ui.Text(storeLabel), 0);
        storage.Place(_storeNativeProject, 1);
        var bootloader = new Grid { Children = { _nativeBootloader, _fixedNativeBootloader } };
        return new StackPanel
        {
            Children =
            {
                SettingsLayout.Row(BuildToolsField()),
                SettingsLayout.Row(storage, divider: true),
                SettingsLayout.Row(SettingsLayout.Field("Bootloader", bootloader), divider: true),
                SettingsLayout.Row(SettingsLayout.Field("USB port", _nativePortField), divider: true)
            }
        };
    }

    private void SetNativePortText(string port)
    {
        _syncingNativePort = true;
        try { _nativePort.Text = port; }
        finally { _syncingNativePort = false; }
    }

    private void ShowNativeDeployment(bool native)
    {
        _nativeDeployment.IsVisible = native;
        if (!native || _target is null) _secureOptions.IsVisible = false;
        if (native && _target is { } target)
        {
            var path = target.DownloadPath ?? "";
            if ((_nativePort.Text?.Trim() ?? "") != path) SetNativePortText(path);
            ShowSecureOptions(target);
            _storeNativeProject.IsChecked = BuildCenter.UsesNativeProject(target);
            var supportsArchive = BuildCenter.SupportsRbpProjectUpload(target);
            _storeNativeProject.IsEnabled = CanEditTarget && supportsArchive;
            ToolTip.SetTip(_storeNativeProject, !supportsArchive
                ? "This target does not support uploading an editable project."
                : _host.IsControllerConnected
                    ? "Disconnect to change project storage. Choose Build & Download to apply the change."
                : BuildCenter.UsesRbpSecureTcp(target)
                    ? "Include an editable copy in flash. Anyone with USB access or the paired PC can upload it."
                    : "Include an editable copy in flash. Anyone with USB access can upload it.");
            var nano = target.Board == BuildCenter.ArduinoNano;
            _nativeBootloader.IsVisible = nano;
            _fixedNativeBootloader.IsVisible = !nano;
            if (nano) _nativeBootloader.SelectedIndex = target.ArduinoOldBootloader ? 1 : 0;
            else _fixedNativeBootloader.Text = BoardProfiles.Find(target.Board)?.Avr is null ? "ESP32 default" : "Standard";
            _nativeBootloader.IsEnabled = CanEditTarget;
            _nativePortField.IsEnabled = CanFlashNative;
        }
        UpdateNativeFlashControls();
    }

    private void UpdateNativeFlashControls()
    {
        _buildOnly.IsVisible = _flashNative.IsVisible = MainWindow.UsesNativeMonitor(_target);
        _toolDetails.IsEnabled = !_building && !_host.IsNativeFlashing;
        var unavailable = _building ? "A build is in progress."
            : _host.IsNativeFlashing ? "Preparing or flashing the controller…"
            : _host.IsControllerConnected ? "Disconnect before building or downloading."
            : !IsActive ? "Select this target before building."
            : !CanBuildNative ? "Check the controller and project before building."
            : null;
        _buildOnly.IsEnabled = unavailable is null;
        SetDownloadHelp(_buildOnly, unavailable ?? "Compile this program without connecting to a controller.");
        var help = !OperatingSystem.IsWindows() ? "USB downloads are available on Windows."
            : unavailable ?? (NativeFlashPort is null ? "Choose a download COM port." : null);
        _flashNative.IsEnabled = help is null;
        SetDownloadHelp(_flashNative, help);
    }

    private async Task<TargetBuildSummary> BuildNativeAsync(string document, Guid targetId, ToolchainCheck tools,
        OperationProgress progress)
    {
        await progress.CheckpointAsync();
        progress.Report("Generating the firmware sketch…");
        var (build, fingerprint, fqbn) = await Task.Run(() =>
        {
            var snapshot = ProjectFile.Deserialize(document);
            var target = snapshot.BuildTargets.Single(item => item.Id == targetId);
            return (BuildCenter.PrepareNativeBuild(snapshot, target), BuildCenter.InputFingerprint(snapshot, target), NativeFqbn(target));
        });
        foreach (var warning in build.Warnings) progress.Report($"Warning: {warning}");
        var artifact = await _host.Toolchains.Provider.BuildAsync(tools, build.SketchSource, fqbn, progress: progress,
            checkpoint: progress.CheckpointAsync, projectArchiveBytes: build.ProjectArchiveBytes);
        _nativeArtifact = new(targetId, fingerprint, build.BuildId, artifact, build.RbpSecureTcp ? build.RbpCatalogId : null);
        return new(BuildSystem.NativeCode, fingerprint, DateTimeOffset.UtcNow, artifact.FlashBytes, 0,
            build.Rungs, build.Instructions, null, null, null, build.Warnings)
        {
            MappedPins = build.MappedPins, MaximumPayloadBytes = artifact.MaximumFlashBytes,
            StaticRamBytes = artifact.StaticRamBytes, MaximumStaticRamBytes = artifact.MaximumStaticRamBytes,
            ArduinoFqbn = artifact.Fqbn, ProjectArchiveBytes = build.ProjectArchiveBytes
        };
    }

    private async Task BuildOnlyAsync()
    {
        if (!CanBuildNative || _target is not { } target) return;
        var result = await OperationProgressDialog.BuildAsync(_host, target.Name,
            progress => BuildAsync(progress, allowReuse: false), offerDownload: false);
        _host.Status(result switch
        {
            OperationProgressResult.Canceled => "Build canceled.",
            OperationProgressResult.Failed => CurrentFailure?.Error ?? $"Could not build {target.Name}.",
            _ => $"Build complete for {target.Name}."
        });
    }

    private async Task DownloadNativeAsync()
    {
        if (!CanFlashNative || _target is not { } target) return;
        if (NativeFlashPort is not { } port)
        {
            _host.Status("Select or enter the controller's Windows COM port first.");
            _nativePort.Focus();
            return;
        }
        await BuildAndDownloadNativeAsync(target, port);
    }

    private async Task BuildAndDownloadNativeAsync(ProjectBuildTarget target, string port,
        bool rememberPort = false, Func<bool>? monitorSelectionIsCurrent = null,
        CancellationToken cancellationToken = default)
    {
        if (!_provisioning.TryPrepareNativeDownloadNetwork(out var network))
        {
            _host.Status("Check the Wi-Fi settings before downloading.");
            return;
        }
        if (BuildCenter.UsesRbpSecureTcp(target) && network is null)
        {
            _host.Status("Configure Wi-Fi before downloading RBP network firmware.");
            return;
        }
        var project = _host.Project;
        // Use the selected port for later connections by IP and for the archive's
        // build fingerprint. Keep Wi-Fi credentials in the draft until Save.
        if (network is { } selected && selected.Settings.TcpPort != (project.Network?.TcpPort ?? BuildCenter.DefaultSecurePort))
        {
            var settings = (project.Network ?? new ControllerNetworkSettings()) with { TcpPort = selected.Settings.TcpPort };
            _host.CommitWifiSettings(new Dictionary<ProjectBuildTarget, ControllerNetworkSettings> { [target] = settings });
            Refresh();
        }
        var downloadPath = target.DownloadPath;
        var originalNetwork = project.Network;
        var fingerprint = _inputFingerprint;
        var fqbn = NativeFqbn(target);
        if (!IsCurrentSelection()) return;
        var buildResult = await OperationProgressDialog.BuildAsync(_host, target.Name, async progress =>
        {
            if (!IsCurrentSelection()) return "The selected target changed before building.";
            return await BuildAsync(progress, allowReuse: true);
        }, cancellationToken);
        if (buildResult != OperationProgressResult.Accepted)
        {
            _host.Status(buildResult switch
            {
                OperationProgressResult.Canceled => "Build canceled.",
                OperationProgressResult.Failed => CurrentFailure?.Error ?? $"Could not build {target.Name}.",
                _ => $"Build complete for {target.Name}."
            });
            return;
        }
        if (!IsCurrentSelection()) return;
        if (CurrentBuild is not { } build || MatchingArtifact() is not { } image)
        {
            _host.Status(CurrentFailure?.Error ?? $"Could not build {target.Name}.");
            return;
        }

        _host.Status($"Build complete for {target.Name}.");
        var message = $"Download {target.Name} to {port}? This takes the controller offline and replaces its firmware and running program." +
            " The program starts on reset. Anyone with USB access can read values, write eligible tags, " +
            "operate buttons and switch between Run and Stop. " +
            (BuildCenter.UsesNativeProject(target)
                ? BuildCenter.UsesRbpSecureTcp(target)
                    ? "Anyone with USB access or the paired PC can upload the editable project. "
                    : "Anyone with USB access can upload the editable project. "
                : "Project upload is unavailable. ") +
            (NativeLadderCompiler.SupportsWifi(target.Board)
                ? "RBP stores a restart counter in its own NVS namespace."
                : "RBP reserves the last 128 EEPROM bytes for a restart counter. If other data is already there, USB stays read-only.");
        if (BuildCenter.UsesRbpSecureTcp(target))
        {
            message += " The editor will apply the Wi-Fi settings over USB and pair this PC for live control, replacing any earlier pairing.";
            if (target.RbpReaderPort > 0)
                message += $" Anyone on this subnet can also read all global tags without authentication or encryption on port {target.RbpReaderPort}.";
        }
        var hasWarnings = _host.HasDownloadWarnings(build.Warnings);
        if (!await DownloadConfirmationDialog.ConfirmAsync(_host, _host, message, hasWarnings, cancellationToken) ||
            !IsCurrentSelection() || CurrentBuild != build || MatchingArtifact() != image) return;

        var (downloadResult, firmwareVerified) = await RunNativeFlashAsync(project, target, image, port,
            network?.Settings, network?.Password, cancellationToken);
        // Check before remembering a port, which can itself change the download selection.
        var resume = firmwareVerified && downloadResult == OperationProgressResult.Accepted && IsCurrentSelection();
        if (rememberPort && firmwareVerified && _host.Project == project && target.DownloadPath == downloadPath)
        {
            _host.SetDownloadPath(target, port);
            if (_target == target) SetNativePortText(target.DownloadPath ?? "");
        }
        if (downloadResult == OperationProgressResult.Canceled)
        {
            _host.Status(firmwareVerified ? $"Download canceled after firmware was verified on {port}." : "Download canceled.");
            return;
        }
        if (downloadResult == OperationProgressResult.Failed)
        {
            _host.Status(firmwareVerified ? $"Downloaded {target.Name} to {port}. Wi-Fi setup or verification failed." : $"Download failed for {target.Name}.");
            return;
        }

        if (resume)
            await _host.ConnectRbpEditorAsync(target, image.BuildId, port, image.TcpCatalogId.HasValue ? _verifiedTcp?.Device : null);
        else _host.Status($"Downloaded {target.Name} to {port}. Choose Connect to go online.");

        bool IsCurrentSelection() => !cancellationToken.IsCancellationRequested && CanFlashNative &&
            _host.Project == project && _target == target && _inputFingerprint == fingerprint && NativeFqbn(target) == fqbn &&
            target.DownloadPath == downloadPath && project.Network == originalNetwork &&
            (monitorSelectionIsCurrent is null || monitorSelectionIsCurrent());

        NativeArtifact? MatchingArtifact() => FindArtifact(target.Id, fingerprint, fqbn);
    }

    private NativeArtifact? FindArtifact(Guid targetId, string? fingerprint, string fqbn) =>
        _nativeArtifact is { } built && built.TargetId == targetId && built.Fingerprint == fingerprint &&
        built.File.Fqbn == fqbn && _host.Toolchains.Current.MatchesCheckedTools(fqbn, built.File.Tools) &&
        built.File.IsAvailable ? built : null;

    internal async Task ResolveNativeConnectionMismatchAsync(ProjectBuildTarget target, string? connectionPort,
        Func<Window, Task<string?>> upload, Func<bool> beginDownload, Func<bool> monitorSelectionIsCurrent,
        CancellationToken cancellationToken)
    {
        if (!IsActive || _target?.Id != target.Id || !MainWindow.UsesNativeMonitor(target)) return;

        var project = _host.Project;
        var downloadPath = target.DownloadPath;
        var downloadPort = connectionPort ?? MainWindow.ReadNativeSerialPort(downloadPath?.Trim() ?? "");
        var description = $"{target.Name} is running a different project.\n\n" +
            "Upload opens the controller’s stored project. Download replaces the program on the controller.";
        var choice = await ProjectMismatchDialog.ShowAsync(_host, "Project Mismatch", () =>
        {
            var restriction = !OperatingSystem.IsWindows() ? "USB downloads are available on Windows."
                : _restriction ?? (_building || _host.IsControllerConnected || _host.IsNativeFlashing
                    ? "The target is busy. Try connecting again when it is ready."
                    : downloadPort is null ? "Set the download COM port in Program & Deploy." : null);
            return new ProjectMismatchOptions(description, null, restriction);
        }, upload, cancellationToken);
        if (choice == ProjectMismatchChoice.Upload) return;
        if (choice != ProjectMismatchChoice.Download || downloadPort is not { } port)
        {
            if (!cancellationToken.IsCancellationRequested) _host.Status($"Connection canceled for {target.Name}.");
            return;
        }
        if (!beginDownload() || !CanFlashNative || _host.Project != project || _target != target || target.DownloadPath != downloadPath)
        {
            _host.Status("The selected target changed. Connect again to download the current build.");
            return;
        }

        await BuildAndDownloadNativeAsync(target, port,
            rememberPort: connectionPort is not null, monitorSelectionIsCurrent, cancellationToken);
    }

    private async Task<(OperationProgressResult Result, bool FirmwareVerified)> RunNativeFlashAsync(
        LadderProject project, ProjectBuildTarget target, NativeArtifact image, string port,
        ControllerNetworkSettings? network, string? password, CancellationToken cancellationToken)
    {
        var firmwareVerified = false;
        _host.SetNativeFlashing(true);
        try
        {
            var result = await OperationProgressDialog.DownloadAsync(_host, target.Name, async progress =>
            {
                progress.Report($"Preparing {target.Name} for download on {port}…");
                var secure = BuildCenter.UsesRbpSecureTcp(target);
                if (secure != (network is not null) || secure != image.TcpCatalogId.HasValue)
                    return "Network settings changed. Rebuild before downloading.";
                using var pairing = secure ? RbpPairing.Prepare(project.Id, target.Id) : null;
                if (_verifiedTcp?.Target == target.Id) _verifiedTcp = null;
                await _host.Toolchains.Provider.UploadAsync(image.File, port, progress: progress, checkpoint: progress.CheckpointAsync);
                firmwareVerified = true;
                progress.SuccessNextStep = $"Click OK to connect over RBP USB on {port}.";
                progress.Report($"Flashed and verified {target.Name} on {port}.");
                await progress.CheckpointAsync();
                if (target.Board == BuildCenter.ArduinoNano &&
                    await _host.RememberNanoBootloaderAsync(project, target.Id, image.File.Fqbn == ArduinoCliToolchain.OldBootloaderFqbn) is { } preferenceError)
                    progress.Report(preferenceError);
                if (network is not null && pairing is not null && image.TcpCatalogId is { } catalog)
                {
                    await progress.CheckpointAsync();
                    var endpoint = await NativeNetworkProvisioning.ConfigureAsync(port, image.BuildId, network, password, progress,
                        cancellationToken, progress.CheckpointAsync, pairing, target.RbpReaderPort);
                    await progress.CheckpointAsync();
                    if (endpoint is null)
                        return "Firmware flashed and Wi-Fi settings saved. The board did not report a TCP listener. You can still connect over USB.";
                    progress.Report($"Verifying paired Secure TCP and the RBP build at {endpoint}…");
                    using var reader = new global::Rbp.Client.Connection();
                    var host = endpoint.Address.ToString();
                    var peer = await reader.OpenAsync(pairing.Endpoint(host, endpoint.Port), cancellationToken);
                    await RbpEditorMonitor.VerifyAsync(reader, peer, image.BuildId, project.Id, catalog,
                        usb: false, expectedDevice: null, cancellationToken, secure: true);
                    // READY includes both configured listeners. Leave the public slot for Explorer.
                    _verifiedTcp = (project.Id, target.Id, image.Fingerprint, endpoint.ToString(), peer.Device!);
                    progress.SuccessNextStep = $"Click OK to connect over USB on {port}. Secure TCP is ready at {endpoint}." +
                        (target.RbpReaderPort > 0 ? $" Explorer can read {host}:{target.RbpReaderPort}." : "");
                    progress.Report($"Wi-Fi setup verified at {endpoint}.");
                }
                await progress.CheckpointAsync();
                return null;
            }, cancellationToken);
            return (result, firmwareVerified);
        }
        finally { _host.SetNativeFlashing(false); }
    }

    private static bool NativeToolError(Exception exception) => exception is IOException or InvalidDataException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException;
}
