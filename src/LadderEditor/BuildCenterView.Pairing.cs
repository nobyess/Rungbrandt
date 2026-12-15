using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class BuildCenterView
{
    private readonly CheckBox _standardReader = new() { Content = "Standard TCP (read only)" };
    private readonly TextBox _readerPort = new() { MaxLength = 5, Width = 82 };
    private readonly TextBlock _pairingState = Ui.Text("");
    private Button _managePairing = null!;
    private Control _secureOptions = null!;

    private Control SecureOptions()
    {
        AutomationProperties.SetName(_readerPort, "Read-only Standard TCP port");
        ToolTip.SetTip(_standardReader, "Allow one unpaired client on this subnet to read all global tags without encryption.");
        _standardReader.Click += (_, _) =>
        {
            if (!CanEditTarget || _target is not { } target || !BuildCenter.UsesRbpSecureTcp(target)) return;
            var enabled = _standardReader.IsChecked == true;
            _host.EditBuildTargets(() =>
            {
                BuildCenter.ConfigureRbp(target, wifi: true, reader: enabled);
                if (enabled && target.RbpReaderPort == _provisioning.SecurePort)
                    target.RbpReaderPort = target.RbpReaderPort == BuildCenter.DefaultSecurePort
                        ? global::Rbp.Client.RbpTcpEndpoint.DefaultPort : BuildCenter.DefaultSecurePort;
            }, !enabled ? "Standard TCP disabled. Download to apply." :
                "Unencrypted, read-only access to all global tags enabled. Download to apply.");
        };
        _readerPort.LostFocus += (_, _) =>
        {
            if (!CanEditTarget || _target is not { RbpReaderPort: > 0 } target) return;
            if (!ushort.TryParse(_readerPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port == 0 || port == _provisioning.SecurePort)
            {
                _readerPort.Text = target.RbpReaderPort.ToString(CultureInfo.InvariantCulture);
                _host.Status("Choose a Standard TCP port from 1 to 65535 different from the Secure TCP port. Kept the previous port.");
            }
            else if (port != target.RbpReaderPort)
                _host.EditBuildTargets(() => target.RbpReaderPort = port, "Standard TCP port updated. Download to apply.");
        };
        _managePairing = Ui.Button("Manage…", () => _host.RunFileAction(ManagePairingAsync),
            "Pair or revoke this controller's engineering connection over USB");
        return _secureOptions = new StackPanel
        {
            Children =
            {
                SettingsLayout.Row(SettingsLayout.Columns(_standardReader, _readerPort, "*,Auto", 285), divider: true),
                SettingsLayout.Row(SettingsLayout.Field("Pairing", SettingsLayout.Columns(_pairingState, _managePairing, "*,Auto", 210)), divider: true)
            }
        };
    }

    private void ShowSecureOptions(ProjectBuildTarget target)
    {
        _secureOptions.IsVisible = BuildCenter.UsesRbpSecureTcp(target);
        if (!_secureOptions.IsVisible) return;
        _standardReader.IsChecked = _readerPort.IsVisible = target.RbpReaderPort > 0;
        _standardReader.IsEnabled = _readerPort.IsEnabled = CanEditTarget;
        if (!_readerPort.IsFocused)
            _readerPort.Text = target.RbpReaderPort.ToString(CultureInfo.InvariantCulture);
        _pairingState.Text = RbpPairing.Exists(_host.Project.Id, target.Id) ? "Credentials on this PC" : "Pair on download";
        _managePairing.IsEnabled = CanEditTarget && OperatingSystem.IsWindows();
    }

    private async Task ManagePairingAsync()
    {
        var project = _host.Project;
        if (!CanEditTarget || _target is not { } target || !BuildCenter.UsesRbpSecureTcp(target)) return;
        var port = NativeFlashPort;
        var dialog = new Window
        {
            Title = "Secure TCP pairing", Width = 462, SizeToContent = SizeToContent.Height, CanResize = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        var pair = Ui.Button("Pair this PC", () => dialog.Close("pair"));
        var revoke = ShellStyle.DeleteButton("Revoke", "Revoke network access on the controller and forget the local pairing",
            () => dialog.Close("revoke"));
        pair.IsEnabled = revoke.IsEnabled = port is not null;
        var actions = Ui.Row(cancel, revoke, pair);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        static TextBlock Note(string message) => new() { Text = message, TextWrapping = TextWrapping.Wrap };
        dialog.Content = ShellStyle.Section(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Note($"{target.Name} · {_pairingState.Text}"),
                Note(port is null ? "Select a USB port in Program & Deploy first." :
                    $"Use {port} with the matching firmware. Opening USB can restart the controller in Run."),
                Note("Pairing replaces the previous engineering PC. The paired PC can read private tags, change live values, operate buttons and switch Run/Stop."),
                new TextBlock
                {
                    IsVisible = target.RbpReaderPort > 0, TextWrapping = TextWrapping.Wrap,
                    Text = $"Pairing also enables read-only access on port {target.RbpReaderPort}. Anyone on this subnet can read all global tags without authentication or encryption."
                },
                Note("Revoke disconnects both network services and removes this PC’s saved pairing. USB remains available. Neither action downloads a program."),
                actions
            }
        }, new Thickness(16), new Thickness(0));
        var choice = await dialog.ShowDialog<string?>(_host);
        if (choice is not ("pair" or "revoke") || port is null || !CanEditTarget || _host.Project != project ||
            _target != target || NativeFlashPort != port || !BuildCenter.UsesRbpSecureTcp(target)) return;
        if (choice == "pair" && target.RbpReaderPort > 0)
        {
            // Pairing alone preserves the controller's installed Wi-Fi settings.
            var installedPort = _verifiedTcp is { } last && last.Project == project.Id && last.Target == target.Id
                ? System.Net.IPEndPoint.Parse(last.Address).Port
                : project.Network?.TcpPort ?? BuildCenter.DefaultSecurePort;
            if (installedPort == target.RbpReaderPort)
            {
                _host.Status("Choose a Standard TCP port different from the installed Secure TCP port before pairing.");
                return;
            }
        }

        _host.SetNativeFlashing(true);
        try
        {
            var remove = choice == "revoke";
            _host.Status($"Checking the installed build on {port}…");
            var build = BuildCenter.PrepareNativeBuild(project, target);
            using var pairing = remove ? null : RbpPairing.Prepare(project.Id, target.Id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await NativeNetworkProvisioning.PairAsync(port, build.BuildId, pairing, remove ? 0 : target.RbpReaderPort, timeout.Token);
            _verifiedTcp = null;
            if (remove) RbpPairing.Forget(project.Id, target.Id);
            _host.Status(remove ? "Network pairing revoked. The controller remains accessible over USB." :
                $"Paired this PC over {port}. Enter the controller's IP address to connect securely.");
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            _host.Status($"Could not confirm the pairing change on {port}. {error.Message}");
        }
        finally
        {
            _host.SetNativeFlashing(false);
            Refresh();
        }
    }
}
