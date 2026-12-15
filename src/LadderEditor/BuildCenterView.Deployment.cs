using Avalonia;
using Avalonia.Controls;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class BuildCenterView
{
    private ControllerProvisioningView _provisioning = null!;

    internal bool HasPendingWifiSettings => _provisioning.HasPendingSettings;

    internal Task<bool> TrySaveWifiSettingsAsync(Window owner) => _provisioning.TrySaveSettingsAsync(owner);

    private Control DeploymentSetupPanel()
    {
        _provisioning = new(_host, ChangeNativeWifi);
        _nativeDeployment = NativeDeploymentPanel();
        return _provisioning;
    }

    private void RefreshDeploymentSetup()
    {
        _provisioning.Refresh(_target, CanEditTarget);
        ShowNativeDeployment(MainWindow.UsesNativeMonitor(_target));
        var hasSettings = _nativeDeployment.IsVisible || _provisioning.IsVisible;
        _programActionsRow.BorderThickness = new Thickness(0, hasSettings ? 1 : 0, 0, 0);
    }

    private void ChangeNativeWifi(ProjectBuildTarget target, bool enabled)
    {
        if (!CanEditTarget || _target != target || !BuildCenter.SupportsNativeWifi(target) ||
            enabled == BuildCenter.UsesRbpSecureTcp(target)) return;
        _host.EditBuildTargets(() => BuildCenter.ConfigureRbp(target, enabled, reader: false),
            enabled ? "Wi-Fi enabled. Build & Download will pair this PC over USB."
                : "USB only. Choose Build & Download to disable Wi-Fi on the controller.");
    }

    internal static Control DeploymentSection(Control heading, params Control[] fields)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(ShellStyle.Band(heading, new Thickness(0, 7, 0, 0), new Thickness(0, 1, 0, 0)));
        panel.Children.AddRange(fields);
        return panel;
    }
}
