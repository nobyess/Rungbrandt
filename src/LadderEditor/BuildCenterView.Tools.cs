using Avalonia.Automation;
using Avalonia.Controls;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class BuildCenterView
{
    private readonly TextBlock _toolsState = BodyText();
    private readonly TextBlock _toolsSource = BodyText();
    private Button _toolDetails = null!;

    private Control BuildToolsField()
    {
        _toolDetails = Ui.Button("Setup…", _host.OpenArduinoSetup, "View Arduino Setup and recheck installed platforms.");
        AutomationProperties.SetName(_toolDetails, ArduinoTargets.SetupTitle);
        ShellStyle.Muted(_toolsSource);
        var state = Ui.Grid("Auto,*");
        state.ColumnSpacing = 6;
        state.Place(ShellStyle.StatusDot(_toolsState), 0);
        state.Place(_toolsState, 1);
        var status = new StackPanel { Children = { state, _toolsSource } };
        return SettingsLayout.Field(ArduinoTargets.EnvironmentName, SettingsLayout.Columns(status, _toolDetails, "*,Auto", 245));
    }

    internal void RefreshBuildTools()
    {
        if (_target is not { } target || !MainWindow.UsesNativeMonitor(target)) return;
        var fqbn = NativeFqbn(target);
        var result = _host.Toolchains.Current.GetStatus(fqbn);
        if (result is null)
        {
            _toolsState.Text = "Detecting Arduino tools…";
            _toolsSource.Text = "Build checks the selected board.";
            ShellStyle.ShowControllerMode(_toolsState, null);
            ToolTip.SetTip(_toolsState, null);
            return;
        }

        var package = ArduinoTargets.PackageName(fqbn);
        _toolsState.Text = result.Ready ? $"{package} {result.PackageVersion}"
            : result.Installation is null ? "Arduino CLI unavailable" : $"Check {package}";
        ShellStyle.ShowControllerMode(_toolsState, result.Ready ? SimulatorMode.Run : SimulatorMode.Stop);
        _toolsSource.Text = result.Ready ? $"{result.Installation!.Source} · Arduino CLI {result.Installation.Version}"
            : "Open Setup or choose Build to check again.";
        ToolTip.SetTip(_toolsState, result.Error ?? result.Installation?.Executable);
    }
}
