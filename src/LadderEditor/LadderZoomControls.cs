using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LadderEditor;

internal sealed class LadderZoomControls : UserControl
{
    private static readonly int[] Presets = [LadderZoom.MinimumPercent, 75, 90, 100, 125, 150, LadderZoom.MaximumPercent];
    private readonly Button _out;
    private readonly Button _in;
    private readonly Button _picker = new()
    {
        Width = 98, Height = 29, Padding = new Thickness(6, 0),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _readout = new() { TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private int? _choice;

    internal LadderZoomControls(Action<int?> choose, Action<int> step)
    {
        _out = ShellStyle.IconButton(ShellIcon.Minus, "Zoom out", () => step(-1), 11);
        _in = ShellStyle.IconButton(ShellIcon.Plus, "Zoom in", () => step(1), 11);
        _out.Width = _in.Width = 30;
        var label = Ui.Grid("*,Auto");
        label.Place(_readout, 0);
        label.Place(ShellStyle.DownChevron(_readout), 1);
        _picker.Content = label;
        ToolTip.SetTip(_picker, "Choose a zoom level or Fit to Width. Ctrl+0 resets to 100%.");

        var items = new AvaloniaList<MenuItem>();
        var menu = new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opening += (_, _) =>
        {
            items.Clear();
            items.Add(Option(null));
            foreach (var percent in Presets.Append(_choice ?? 100).Distinct().Order())
                items.Add(Option(percent));
        };
        _picker.Flyout = menu;
        var row = Ui.Row(_out, _picker, _in);
        row.Spacing = 4;
        Content = row;
        Update(null, 100);

        MenuItem Option(int? percent)
        {
            var item = new MenuItem
            {
                Header = percent is null ? "Fit to Width" : $"{percent}%",
                ToggleType = MenuItemToggleType.Radio, IsChecked = percent == _choice
            };
            item.Classes.Add(ShellStyle.ContextMenuItemClass);
            item.Click += (_, _) => choose(percent);
            return item;
        }
    }

    internal void Update(int? choice, int effectivePercent)
    {
        _choice = choice;
        _readout.Text = choice is null ? $"Fit · {effectivePercent}%" : $"{effectivePercent}%";
        AutomationProperties.SetName(_picker, choice is null
            ? $"Ladder zoom, Fit to Width, {effectivePercent}%" : $"Ladder zoom, {effectivePercent}%");
        _out.IsEnabled = effectivePercent > LadderZoom.MinimumPercent;
        _in.IsEnabled = effectivePercent < LadderZoom.MaximumPercent;
    }
}
