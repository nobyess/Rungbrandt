using Avalonia.Controls;
using LadderEditor.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace LadderEditor;

internal static partial class ShellStyle
{
    public static Control DiagnosticCount(TextBlock count, DiagnosticLevel level)
    {
        var warning = level == DiagnosticLevel.Warning;
        var icon = Icon(warning ? ShellIcon.Warning : ShellIcon.Error, 14);
        icon.Bind(Path.StrokeProperty, Resource(warning ? ControllerStoppedText : ControllerFaultedText));
        var row = Ui.Row(icon, count);
        row.Spacing = 4;
        return row;
    }

    public static IDisposable ColorIoTagName(TextBlock label, IoDirection direction) =>
        ColorIoTagName(label, direction == IoDirection.Input);

    public static void ShowControllerMode(Control label, SimulatorMode? mode) =>
        ShowStatus(label, mode == SimulatorMode.Run, mode == SimulatorMode.Stop, mode == SimulatorMode.Fault);

    public static void ShowSidebarControllerMode(Button header, SimulatorMode? mode)
    {
        header.Classes.Set(ControllerRunningClass, mode == SimulatorMode.Run);
        header.Classes.Set(ControllerStoppedClass, mode == SimulatorMode.Stop);
        header.Classes.Set(ControllerFaultedClass, mode == SimulatorMode.Fault);
    }
}
