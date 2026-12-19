using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using LadderEditor.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace LadderEditor;

internal static partial class ShellStyle
{
    public static Border ThemeSwitcher(EditorTheme current, Action<EditorTheme> changed)
    {
        var choices = new ListBox
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
            SelectionMode = SelectionMode.AlwaysSelected,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0)
        };
        AutomationProperties.SetName(choices, "Editor theme");
        ScrollViewer.SetHorizontalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
        foreach (var theme in Enum.GetValues<EditorTheme>())
        {
            var item = new ListBoxItem
            {
                Content = theme.ToString(), Tag = theme, FontSize = 13,
                MinWidth = 48, MinHeight = 22, Padding = new Thickness(6, 1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                CornerRadius = theme switch
                {
                    EditorTheme.Auto => new CornerRadius(3, 0, 0, 3),
                    EditorTheme.Dark => new CornerRadius(0, 3, 3, 0),
                    _ => new CornerRadius(0)
                }
            };
            ToolTip.SetTip(item, theme == EditorTheme.Auto ? "Follow the system theme" : $"Use the {theme.ToString().ToLowerInvariant()} theme");
            choices.Items.Add(item);
            if (theme == current) choices.SelectedItem = item;
        }
        choices.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Resource(HoverFill)) }
        });
        choices.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>())
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Resource(PrimaryFill)),
                new Setter(ContentPresenter.ForegroundProperty, Brushes.White)
            }
        });
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is ListBoxItem { Tag: EditorTheme selected }) changed(selected);
        };
        var frame = Card(choices, new Thickness(0));
        frame.VerticalAlignment = VerticalAlignment.Center;
        return frame;
    }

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
