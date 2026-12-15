using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class ControllerProvisioningView : UserControl
{
    private sealed record NetworkFields(string Ssid, string Password, ControllerAddressMode AddressMode,
        string IpAddress, string SubnetMask, string Gateway, string Dns, string TcpPort)
    {
        internal static NetworkFields FromSettings(ControllerNetworkSettings? settings, int defaultPort) => new(
            settings?.WifiSsid ?? "", "", settings?.AddressMode ?? ControllerAddressMode.Dhcp,
            settings?.IpAddress ?? "", settings?.SubnetMask ?? "", settings?.Gateway ?? "", settings?.Dns ?? "",
            (settings?.TcpPort ?? defaultPort).ToString(CultureInfo.InvariantCulture));
    }

    private readonly MainWindow _host;
    private readonly CheckBox _enableWifi = new() { Content = "Enable Wi-Fi (Secure TCP)" };
    private readonly TextBlock _requiredWifi = Ui.Text("Wi-Fi setup", bold: true);
    private readonly TextBlock _requiredWifiNote = Ui.Text("Required for VM Limited connections.");
    private readonly TextBox _wifiSsid = Ui.Field("", "Network name (SSID)");
    private readonly TextBox _wifiPassword = new() { PasswordChar = '●', MaxLength = 64 };
    private readonly ComboBox _addressMode = new()
    {
        ItemsSource = new[] { "DHCP (automatic)", "Manual IPv4" },
        SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBox _ipAddress = Ui.Field("");
    private readonly TextBox _subnetMask = Ui.Field("");
    private readonly TextBox _gateway = Ui.Field("");
    private readonly TextBox _dns = Ui.Field("");
    private readonly TextBox _tcpPort = Ui.Field(ControllerNetworkSettings.DefaultTcpPort.ToString(CultureInfo.InvariantCulture));
    private readonly TextBlock _tcpLabel = Ui.Text("TCP port");
    private readonly TextBlock _networkMessage = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ComboBox _serialPort = new() { PlaceholderText = "Select a COM port", MinWidth = 135 };
    private readonly TextBlock _flashMessage = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<Guid, NetworkFields> _drafts = [];
    private StackPanel _networkFields = null!;
    private readonly Control _vmFlashPanel;
    private Button _flash = null!;
    private Button _rescanPorts = null!;
    private LadderProject? _networkProject;
    private Guid? _networkTarget;
    private ControllerNetworkSettings? _shownNetwork;
    private int _shownDefaultPort;
    private int DefaultPort => BuildCenter.SupportsNativeWifi(_target)
        ? BuildCenter.DefaultSecurePort : ControllerNetworkSettings.DefaultTcpPort;
    internal int? SecurePort => ushort.TryParse(_tcpPort.Text?.Trim(), NumberStyles.None,
        CultureInfo.InvariantCulture, out var port) ? port : null;
    private ProjectBuildTarget? _target;
    private bool _canEdit;
    private bool _refreshingNetwork;
    private Guid? _vmTargetId;

    private static bool SupportsVmProvisioning(ProjectBuildTarget? target) => target is { System: BuildSystem.VmLimited } &&
        target.Board == Esp32ProgramImage.Target && BuildCenter.IsCompatible(target.System, target.Board);
    private static bool UsesWifi(ProjectBuildTarget? target) => SupportsVmProvisioning(target) || BuildCenter.UsesRbpSecureTcp(target);

    internal bool HasPendingSettings => _drafts.Count != 0 && _host.Project.BuildTargets.Any(target =>
        UsesWifi(target) && _drafts.ContainsKey(target.Id));

    public ControllerProvisioningView(MainWindow host, Action<ProjectBuildTarget, bool> changeWifi)
    {
        _host = host;
        _enableWifi.FontWeight = FontWeight.SemiBold;
        ToolTip.SetTip(_enableWifi, "Download over USB to pair this PC for secure Wi-Fi control. USB stays available.");
        _enableWifi.Click += (_, _) =>
        {
            if (_canEdit && _target is { } target && BuildCenter.SupportsNativeWifi(target))
                changeWifi(target, _enableWifi.IsChecked == true);
        };
        _requiredWifiNote.TextWrapping = TextWrapping.Wrap;
        ShellStyle.Muted(_requiredWifiNote);
        _networkMessage.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.TextProperty) _networkMessage.IsVisible = !string.IsNullOrEmpty(_networkMessage.Text);
        };
        var network = BuildNetworkPanel();
        _vmFlashPanel = BuildFlashPanel();
        Content = new StackPanel { Spacing = 6, Children = { network, _vmFlashPanel } };
        IsVisible = false;

        foreach (var field in new[] { _wifiSsid, _wifiPassword, _ipAddress, _subnetMask, _gateway, _dns, _tcpPort })
            field.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty) UpdateDraft();
            };
        _addressMode.SelectionChanged += (_, _) => UpdateDraft();
    }

    public void Refresh(ProjectBuildTarget? target, bool canEdit)
    {
        _target = target;
        _canEdit = canEdit;
        var vm = SupportsVmProvisioning(target);
        var native = BuildCenter.SupportsNativeWifi(target);
        var refreshPorts = vm && _vmTargetId != target?.Id && IsLoaded;
        _vmTargetId = vm ? target?.Id : null;
        IsVisible = vm || native;
        _enableWifi.IsVisible = native;
        _enableWifi.IsChecked = BuildCenter.UsesRbpSecureTcp(target);
        _enableWifi.IsEnabled = canEdit;
        _requiredWifi.IsVisible = _requiredWifiNote.IsVisible = vm;
        _networkFields.IsVisible = UsesWifi(target);
        _networkFields.IsEnabled = canEdit;
        _tcpLabel.Text = BuildCenter.UsesRbpSecureTcp(target) ? "Secure TCP port" : "TCP port";
        Avalonia.Automation.AutomationProperties.SetName(_tcpPort, _tcpLabel.Text);
        _vmFlashPanel.IsVisible = vm;
        if (IsVisible) RefreshNetwork();
        if (refreshPorts) RefreshSerialPorts();
        else ShowFlashControls();
    }

    private Control BuildNetworkPanel()
    {
        var manualFields = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                NetworkFieldRow(Ui.Labeled("IP address", _ipAddress), Ui.Labeled("Subnet mask", _subnetMask)),
                NetworkFieldRow(Ui.Labeled("Gateway (optional)", _gateway), Ui.Labeled("DNS server (optional)", _dns))
            }
        };
        _addressMode.SelectionChanged += (_, _) => manualFields.IsVisible = _addressMode.SelectedIndex == 1;
        manualFields.IsVisible = false;
        _networkFields = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                NetworkFieldRow(Ui.Labeled("Wi-Fi access point", _wifiSsid), Ui.Labeled("Wi-Fi password", _wifiPassword)),
                NetworkFieldRow(Ui.Labeled("IP assignment", _addressMode),
                    new StackPanel { Spacing = 3, Children = { _tcpLabel, _tcpPort } }),
                manualFields, _networkMessage
            }
        };
        var options = new StackPanel { Children = { _enableWifi, _requiredWifi, _requiredWifiNote } };
        return new StackPanel
        {
            Children = { SettingsLayout.Row(options, divider: true), _networkFields }
        };
    }

    private static Grid NetworkFieldRow(Control left, Control right) =>
        SettingsLayout.Columns(left, right, "*,*", stackBelow: 300);

    private Control BuildFlashPanel()
    {
        _rescanPorts = Ui.Button("Refresh", RefreshSerialPorts, "Scan for connected USB serial ports");
        _flash = Ui.Button("Flash & Set Up…", () => _host.RunFileAction(FlashControllerAsync));
        ShellStyle.Command(_flash, "Flash & Set Up…", ShellIcon.Download);
        _serialPort.SelectionChanged += (_, _) => ShowFlashControls();
        var portRow = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
        portRow.Children.AddRange([_serialPort, _rescanPorts]);
        AttachedToVisualTree += (_, _) =>
        {
            if (SupportsVmProvisioning(_target)) RefreshSerialPorts();
        };
        return BuildCenterView.DeploymentSection(Ui.Text("Flash & Set Up", bold: true), Ui.Labeled("USB port", portRow), _flash, _flashMessage);
    }

    private void RefreshSerialPorts()
    {
        var previous = _serialPort.SelectedItem as string;
        var ports = OperatingSystem.IsWindows() ? ControllerFlashService.AvailablePorts().ToArray() : [];
        _serialPort.ItemsSource = ports;
        _serialPort.SelectedItem = ports.Contains(previous) ? previous : ports.Length == 1 ? ports[0] : null;
        ShowFlashControls();
    }

    private void ShowFlashControls()
    {
        var canFlash = SupportsVmProvisioning(_target) && OperatingSystem.IsWindows() && _canEdit;
        _serialPort.IsEnabled = canFlash;
        _rescanPorts.IsEnabled = canFlash;
        _flash.IsEnabled = canFlash && _serialPort.SelectedItem is string;
        _flashMessage.Text = !OperatingSystem.IsWindows() ? "USB setup is available on Windows."
            : !_canEdit ? "Disconnect before changing network settings or flashing."
            : _serialPort.ItemCount == 0 ? "Plug in the board with a USB data cable, then refresh the port list."
            : "Flashes firmware and network settings, then verifies the TCP connection.";
    }

    private void RefreshNetwork()
    {
        var project = _host.Project;
        var targetId = _target?.Id;
        var network = targetId == project.ActiveBuildTargetId ? project.Network : _target?.Network;
        var sameTarget = ReferenceEquals(_networkProject, project) && _networkTarget == targetId;
        if (sameTarget && _shownNetwork == network && _shownDefaultPort == DefaultPort) return;
        var fields = NetworkFields.FromSettings(network, DefaultPort);
        if (targetId is Guid id && _drafts.TryGetValue(id, out var draft))
        {
            // Change only a fresh draft's default. Respect saved networks and custom ports.
            if (sameTarget && network is null && _shownDefaultPort != DefaultPort &&
                draft.TcpPort == _shownDefaultPort.ToString(CultureInfo.InvariantCulture))
                _drafts[id] = draft = draft with { TcpPort = fields.TcpPort };
            fields = draft;
        }
        _networkProject = project;
        _networkTarget = targetId;
        _shownNetwork = network;
        _shownDefaultPort = DefaultPort;
        _refreshingNetwork = true;
        try
        {
            _wifiSsid.Text = fields.Ssid;
            _wifiPassword.Text = fields.Password;
            _wifiPassword.PlaceholderText = network?.ProtectedWifiPassword is null ? "Enter Wi-Fi password" : "Saved password";
            _addressMode.SelectedIndex = fields.AddressMode == ControllerAddressMode.Manual ? 1 : 0;
            _ipAddress.Text = fields.IpAddress;
            _subnetMask.Text = fields.SubnetMask;
            _gateway.Text = fields.Gateway;
            _dns.Text = fields.Dns;
            _tcpPort.Text = fields.TcpPort;
            _networkMessage.Text = network?.ProtectedWifiPassword is null ? null : "Wi-Fi password encrypted for this Windows account.";
        }
        finally { _refreshingNetwork = false; }
    }

    private NetworkFields ReadFields() => new(_wifiSsid.Text ?? "", _wifiPassword.Text ?? "",
        _addressMode.SelectedIndex == 1 ? ControllerAddressMode.Manual : ControllerAddressMode.Dhcp,
        _ipAddress.Text ?? "", _subnetMask.Text ?? "", _gateway.Text ?? "", _dns.Text ?? "", _tcpPort.Text ?? "");

    private void UpdateDraft()
    {
        if (_refreshingNetwork || !_canEdit || !UsesWifi(_target) || _target is not { } target ||
            target.Id != _host.Project.ActiveBuildTargetId) return;
        var fields = ReadFields();
        if (fields == NetworkFields.FromSettings(_shownNetwork, DefaultPort) || _shownNetwork is null && !HasConfiguredFields(fields))
            _drafts.Remove(target.Id);
        else _drafts[target.Id] = fields;
        _networkMessage.Text = null;
        _host.NotifyWifiDraftChanged();
    }

    internal async Task<bool> TrySaveSettingsAsync(Window owner)
    {
        if (!HasPendingSettings) return true;
        var project = _host.Project;
        var changes = new Dictionary<ProjectBuildTarget, ControllerNetworkSettings>();
        foreach (var target in project.BuildTargets)
        {
            if (!UsesWifi(target) || !_drafts.TryGetValue(target.Id, out var fields)) continue;
            var saved = target.Id == project.ActiveBuildTargetId ? project.Network : target.Network;
            if (ReadNetworkSettings(fields, saved, out var error) is not { } input ||
                target.RbpReaderPort > 0 && target.RbpReaderPort == input.Settings.TcpPort)
            {
                error ??= "Choose different ports for Secure TCP and Standard TCP.";
                var message = $"Check the Wi-Fi settings for {target.Name}. {error}";
                if (_target?.Id == target.Id) _networkMessage.Text = error;
                _host.Status(message);
                var dialog = new Window
                {
                    Title = "Wi-Fi settings", Width = 430, CanResize = false, SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                    RequestedThemeVariant = owner.RequestedThemeVariant
                };
                ShellStyle.Apply(dialog);
                var close = Ui.Button("OK", dialog.Close);
                close.IsDefault = close.IsCancel = true;
                dialog.Opened += (_, _) => close.Focus();
                dialog.Content = ShellStyle.Confirmation(message, 290, close);
                await dialog.ShowDialog(owner);
                return false;
            }
            changes.Add(target, input.Settings);
        }

        _host.CommitWifiSettings(changes);
        ForgetDrafts(changes.Keys);
        return true;
    }

    private void ForgetDrafts(IEnumerable<ProjectBuildTarget> targets)
    {
        var refresh = false;
        foreach (var target in targets)
        {
            _drafts.Remove(target.Id);
            if (_networkTarget == target.Id) refresh = true;
        }
        if (refresh)
        {
            _networkProject = null;
            if (IsVisible) RefreshNetwork();
        }
        _host.NotifyWifiDraftChanged();
    }

    internal bool TryPrepareNativeDownloadNetwork(out (ControllerNetworkSettings Settings, string? Password)? network)
    {
        network = null;
        if (!BuildCenter.UsesRbpSecureTcp(_target)) return true;
        if (!_canEdit || !_host.CanEditIoConfiguration || _target?.Id != _host.Project.ActiveBuildTargetId) return false;

        var fields = ReadFields();
        var saved = _host.Project.Network;
        if (string.IsNullOrWhiteSpace(fields.Ssid))
        {
            _networkMessage.Text = "Enter a Wi-Fi network name before downloading.";
            _wifiSsid.Focus();
            return false;
        }
        network = ReadNetworkSettings(fields, saved, out var error);
        if (network is { } valid && _target is { RbpReaderPort: > 0 } target && valid.Settings.TcpPort == target.RbpReaderPort)
        {
            _networkMessage.Text = "Choose different ports for Secure TCP and Standard TCP.";
            _tcpPort.Focus();
            network = null;
            return false;
        }
        _networkMessage.Text = error;
        return network is not null;
    }

    private bool HasConfiguredFields(NetworkFields fields) => !string.IsNullOrWhiteSpace(fields.Ssid) ||
        fields.Password.Length != 0 || fields.AddressMode == ControllerAddressMode.Manual ||
        fields.TcpPort.Trim() != DefaultPort.ToString(CultureInfo.InvariantCulture);

    private static (ControllerNetworkSettings Settings, string? Password)? ReadNetworkSettings(NetworkFields fields,
        ControllerNetworkSettings? saved, out string? error)
    {
        if (!int.TryParse(fields.TcpPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var tcpPort))
        {
            error = "Enter a TCP port from 1 to 65535.";
            return null;
        }
        string? password = fields.Password;
        var protectedPassword = saved is not null && fields.Ssid == saved.WifiSsid ? saved.ProtectedWifiPassword : null;
        if (string.IsNullOrEmpty(password) && !LocalSecretProtection.TryUnprotect(protectedPassword, out password))
        {
            error = "The saved Wi-Fi password is unavailable to this Windows account. Enter it again.";
            return null;
        }

        var settings = new ControllerNetworkSettings
        {
            WifiSsid = fields.Ssid, AddressMode = fields.AddressMode,
            IpAddress = OptionalAddress(fields.IpAddress), SubnetMask = OptionalAddress(fields.SubnetMask),
            Gateway = OptionalAddress(fields.Gateway), Dns = OptionalAddress(fields.Dns), ProtectedWifiPassword = protectedPassword,
            TcpPort = tcpPort
        };
        error = settings.ValidationError(password);
        if (error is not null) return null;
        try
        {
            if (fields.Password.Length != 0 && password is not null &&
                (!LocalSecretProtection.TryUnprotect(protectedPassword, out var savedPassword) || password != savedPassword))
                settings = settings with { ProtectedWifiPassword = LocalSecretProtection.Protect(password) };
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or Win32Exception)
        {
            error = "Windows could not encrypt the Wi-Fi password for this account.";
            return null;
        }
        return (settings, password);
    }

    private static string? OptionalAddress(string value) => value.Trim() is { Length: > 0 } address ? address : null;

    private async Task FlashControllerAsync()
    {
        if (!_flash.IsEnabled || _target is not { } target || _serialPort.SelectedItem is not string port) return;
        var project = _host.Project;
        var originalNetwork = project.Network;
        if (ReadNetworkSettings(ReadFields(), originalNetwork, out var error) is not { } input)
        {
            _networkMessage.Text = error;
            return;
        }
        var dialog = new Window
        {
            Title = "Flash & Set Up", Width = 475, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        var message = new TextBlock
        {
            Text = $"Replace the firmware and network settings on {port}? The board will restart in Stop.", TextWrapping = TextWrapping.Wrap
        };
        var manualBoot = new CheckBox { Content = "Board is already in download mode" };
        ToolTip.SetTip(manualBoot, "Hold BOOT, tap EN, then release BOOT before flashing with this option.");
        var close = Ui.Button("Cancel", () => dialog.Close());
        close.IsDefault = true;
        close.IsCancel = true;
        var confirm = Ui.Button("Flash & Set Up", () => dialog.Close(manualBoot.IsChecked == true));
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 14, Children = { message, manualBoot, Ui.Row(confirm, close) }
        };
        if (await dialog.ShowDialog<bool?>(_host) is not bool manualDownloadMode || !ReferenceEquals(_host.Project, project) ||
            _host.Project.ActiveBuildTargetId != target.Id || _host.Project.Network != originalNetwork || !_host.CanEditIoConfiguration) return;

        _host.SetControllerNetwork(input.Settings);
        ForgetDrafts([target]);
        var result = await OperationProgressDialog.DownloadAsync(_host, target.Name, async progress =>
        {
            progress.Report($"Preparing {port}…");
            var endpoint = await ControllerFlashService.FlashAsync(port, input.Settings, input.Password, manualDownloadMode,
                progress, checkpoint: progress.CheckpointAsync);
            await progress.CheckpointAsync();
            progress.Report($"Verifying TCP connection at {endpoint}…");
            if (!await _host.ConnectFlashedControllerAsync(endpoint, progress.Window, progress))
                return $"Flashed and joined Wi-Fi at {endpoint.Address}. TCP verification at {endpoint} failed.";
            if (_host.IsProjectOnline)
            {
                progress.Report($"Connected to {endpoint}.");
                progress.SuccessNextStep = "Click OK, then save the project to keep this address.";
            }
            else
            {
                progress.Report($"Verified {endpoint}. Save the project to keep this address.");
                progress.SuccessNextStep = "Click OK, then Connect to resolve the project mismatch.";
            }
            return null;
        });
        if (result == OperationProgressResult.Canceled) _host.Status($"Flash & Set Up canceled for {target.Name}.");
        else if (result == OperationProgressResult.Failed) _host.Status($"Flash & Set Up failed for {target.Name}.");
    }
}
