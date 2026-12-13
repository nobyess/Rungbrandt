using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace LadderEditor;

internal sealed class StatusHistoryPopup : PickerPopup
{
    private static readonly FontFamily TimeFont = new("Consolas, Menlo, monospace");

    private sealed record Entry(DateTimeOffset First, DateTimeOffset Last, string Message, int Count = 1)
    {
        public string Text => Count == 1 ? Message : $"{Message}  ×{Count}";
        public override string ToString() => Count == 1
            ? $"{First:yyyy-MM-dd HH:mm:ss}  {Message}"
            : $"{First:yyyy-MM-dd HH:mm:ss} – {Last:yyyy-MM-dd HH:mm:ss}  {Text}";
    }

    private readonly ObservableCollection<Entry> _entries = [];
    private readonly TextBlock _message = Ui.Text("");
    private readonly TextBlock _hint = Ui.Text("This session");
    private readonly ListBox _log = new()
    {
        Focusable = true,
        MaxHeight = 280,
        Padding = new Thickness(0),
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        ItemTemplate = new FuncDataTemplate<Entry>((entry, _) => entry is null ? null : Row(entry))
    };

    public StatusHistoryPopup(Button trigger) : base(trigger, null)
    {
        _message.TextWrapping = TextWrapping.Wrap;
        _message.MaxLines = 2;
        trigger.Content = ShellStyle.SidebarLabel(_message, ShellIcon.History);
        trigger.Classes.Add(ShellStyle.InlineActionClass);
        trigger.HorizontalAlignment = HorizontalAlignment.Left;
        trigger.VerticalAlignment = VerticalAlignment.Center;
        trigger.Cursor = new Cursor(StandardCursorType.Hand);
        trigger.Click += (_, _) => IsOpen = !IsOpen;

        Placement = PlacementMode.TopEdgeAlignedLeft;
        VerticalOffset = -15;
        OverlayDismissEventPassThrough = false;
        ShellStyle.Muted(_hint);
        _hint.FontSize = 12;
        var header = Ui.Grid("Auto,*,Auto,Auto");
        header.ColumnSpacing = 8;
        header.Place(Ui.Text("Status history", bold: true), 0);
        header.Place(_hint, 1);
        header.Place(Ui.Button("Copy All", () => Copy(_entries)), 2);
        header.Place(ShellStyle.IconButton(ShellIcon.Close, "Close status history", () => Complete(), 12), 3);

        _log.ItemsSource = _entries;
        AutomationProperties.SetName(_log, "Status messages, oldest first");
        ScrollViewer.SetHorizontalScrollBarVisibility(_log, ScrollBarVisibility.Disabled);
        var panel = Ui.Grid("*", "Auto,Auto");
        panel.RowSpacing = 8;
        panel.Place(header, 0);
        panel.Place(ShellStyle.Card(_log, new Thickness(2)), 0, 1);
        SetPanel(panel, 560, HandleKey);
        KeyboardNavigation.SetTabNavigation(Child!, KeyboardNavigationMode.Cycle);
        Opened += (_, _) =>
        {
            _hint.Text = "This session";
            _log.SelectedIndex = -1;
            _log.Focus();
            ShowLatest();
        };
    }

    public void Report(string message)
    {
        var follow = IsOpen && (_log.Scroll is not { } scroll ||
            scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 2);
        var now = DateTimeOffset.Now;
        // A controller can report the same error on every poll.
        if (_entries.LastOrDefault() is { } last && last.Message == message)
            _entries[^1] = last with { Last = now, Count = last.Count + 1 };
        else
        {
            _entries.Add(new(now, now, message));
            _message.Text = message;
            AutomationProperties.SetName(PlacementTarget!, $"Show status history. {message}");
            ToolTip.SetTip(PlacementTarget!, $"{message}\nClick to view status history.");
        }
        if (follow) ShowLatest();
    }

    private void ShowLatest() => Dispatcher.UIThread.Post(() =>
    {
        if (IsOpen && _entries.Count > 0) _log.ScrollIntoView(_entries.Count - 1);
    }, DispatcherPriority.Background);

    private static Control Row(Entry entry)
    {
        var time = Ui.Text(entry.First.ToString("HH:mm:ss"));
        time.FontFamily = TimeFont;
        time.FontSize = 12;
        time.VerticalAlignment = VerticalAlignment.Top;
        time.Margin = new Thickness(0, 4, 0, 0);
        ShellStyle.Muted(time);
        ToolTip.SetTip(time, entry.Count == 1 ? $"{entry.First:G}" : $"{entry.First:G} – {entry.Last:G}");
        var row = Ui.Grid("68,*");
        row.Margin = new Thickness(3, 2, 6, 2);
        row.Place(time, 0);
        row.Place(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap }, 1);
        return row;
    }

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape) Complete();
        else if (args.Key == Key.C && args.KeyModifiers == KeyModifiers.Control && _log.SelectedItem is Entry selected)
            Copy([selected]);
        else return;
        args.Handled = true;
    }

    private async void Copy(IEnumerable<Entry> entries)
    {
        if (TopLevel.GetTopLevel(PlacementTarget!)?.Clipboard is not { } clipboard)
        {
            _hint.Text = "Clipboard unavailable";
            return;
        }
        try
        {
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, entries));
            _hint.Text = "Copied";
        }
        catch (Exception exception) when (exception is ExternalException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException)
        {
            _hint.Text = "Could not copy to the clipboard";
        }
    }
}
