using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LadderEditor;

internal static class Ui
{
    public static Button Button(string label, Action action, string? tip = null)
    {
        var button = new Button { Content = label, VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => action();
        if (tip is not null) ToolTip.SetTip(button, tip);
        return button;
    }

    public static HyperlinkButton Link(string label, string url)
    {
        var link = new HyperlinkButton { Content = label, NavigateUri = new Uri(url), Padding = new Thickness(0), MinHeight = 0 };
        ShellStyle.LinkColor(link);
        return link;
    }

    public static TextBlock Text(string label, bool bold = false) => new()
    {
        Text = label,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    public static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.AddRange(children);
        return row;
    }

    public static Control[] ContextMenuItems(params IEnumerable<MenuItem>[] groups)
    {
        var items = new List<Control>();
        foreach (var group in groups)
        {
            var entries = group.ToArray();
            if (entries.Length == 0) continue;
            if (items.Count > 0) items.Add(new Separator());
            foreach (var item in entries)
            {
                item.Classes.Add(ShellStyle.ContextMenuItemClass);
                items.Add(item);
            }
        }
        return items.ToArray();
    }

    public static Grid Grid(string columns = "*", string rows = "*") => new()
    {
        ColumnDefinitions = new ColumnDefinitions(columns),
        RowDefinitions = new RowDefinitions(rows)
    };

    public static void Place(this Grid grid, Control control, int column, int row = 0)
    {
        Avalonia.Controls.Grid.SetColumn(control, column);
        Avalonia.Controls.Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    public static TextBox Field(string value, string hint = "") => new() { Text = value, PlaceholderText = hint };

    public static string UniqueName(string prefix, IEnumerable<string> names)
    {
        var used = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var number = 1; ; number++)
        {
            var name = $"{prefix}{number}";
            if (!used.Contains(name)) return name;
        }
    }

    public static Control Labeled(string name, Control control)
    {
        var panel = new StackPanel { Spacing = 3 };
        panel.Children.Add(Text(name));
        panel.Children.Add(control);
        return panel;
    }
}
