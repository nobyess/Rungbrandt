using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LadderEditor;

internal static class SettingsLayout
{
    internal static Border Group(params Control[] rows)
    {
        var stack = new StackPanel();
        stack.Children.AddRange(rows);
        var group = ShellStyle.Section(stack, new Thickness(10, 0), new Thickness(0));
        group.MaxWidth = 520;
        group.CornerRadius = new CornerRadius(4);
        return group;
    }

    internal static Border Row(Control child, bool divider = false) =>
        ShellStyle.Section(child, new Thickness(0, 6), new Thickness(0, divider ? 1 : 0, 0, 0));

    internal static Grid Field(string label, Control field, VerticalAlignment alignment = VerticalAlignment.Center)
    {
        var caption = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        caption.VerticalAlignment = alignment;
        if (alignment == VerticalAlignment.Top) caption.Margin = new Thickness(0, 4, 0, 0);
        if (field is TextBox or ComboBox) AutomationProperties.SetName(field, label);
        return Columns(caption, field, "112,*", stackBelow: 335);
    }

    internal static Grid Columns(Control leading, Control trailing, string columns, double stackBelow)
    {
        var row = Ui.Grid(columns, "Auto,Auto");
        row.ColumnSpacing = 8;
        row.Place(leading, 0);
        row.Place(trailing, 1);
        row.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < stackBelow;
            var fieldRow = stacked ? 1 : 0;
            if (Grid.GetRow(trailing) == fieldRow) return;
            row.RowSpacing = stacked ? 4 : 0;
            Grid.SetColumnSpan(leading, stacked ? 2 : 1);
            Grid.SetRow(trailing, fieldRow);
            Grid.SetColumn(trailing, stacked ? 0 : 1);
            Grid.SetColumnSpan(trailing, stacked ? 2 : 1);
        };
        return row;
    }

    internal static Border Card(string title, Control content, Control? action = null)
    {
        var heading = ShellStyle.Band(new CardHeading(title, action),
            new Thickness(0, ShellStyle.CardHeadingVerticalPadding), new Thickness(0, 0, 0, 1));
        return ShellStyle.Card(new StackPanel
        {
            Spacing = 7, Margin = new Thickness(0, 0, 0, 10), Children = { heading, content }
        }, new Thickness(10, 0));
    }

    private sealed class CardHeading : Panel
    {
        private const double ActionGap = 6;
        private readonly TextBlock _title;
        private readonly Control? _action;

        public CardHeading(string title, Control? action)
        {
            _title = Ui.Text(title);
            _title.FontWeight = FontWeight.Bold;
            _title.TextAlignment = TextAlignment.Center;
            Children.Add(_title);
            _action = action;
            if (_action is not null) Children.Add(_action);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _title.Measure(availableSize);
            _action?.Measure(availableSize);
            var (width, height, _) = Layout(availableSize.Width);
            return new Size(width, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var (_, height, titleHeight) = Layout(finalSize.Width);
            _title.Arrange(new Rect(0, 0, finalSize.Width, titleHeight));
            if (_action is { IsVisible: true } action)
            {
                var size = action.DesiredSize;
                var y = height > titleHeight ? titleHeight + ActionGap : (titleHeight - size.Height) / 2;
                action.Arrange(new Rect(Math.Max(0, finalSize.Width - size.Width), y, size.Width, size.Height));
            }
            return finalSize;
        }

        private (double Width, double Height, double TitleHeight) Layout(double availableWidth)
        {
            var action = _action is { IsVisible: true } ? _action.DesiredSize : default;
            var title = _title.DesiredSize;
            // Reserve equal space on both sides of the title while the action fits beside it.
            var width = title.Width + (action.Width > 0 ? 2 * (action.Width + ActionGap) : 0);
            var titleHeight = Math.Max(ShellStyle.CardHeadingContentHeight, title.Height);
            if (width > availableWidth && action.Height > 0)
                return (Math.Max(title.Width, action.Width), titleHeight + ActionGap + action.Height, titleHeight);
            var rowHeight = Math.Max(titleHeight, action.Height);
            return (width, rowHeight, rowHeight);
        }
    }
}
