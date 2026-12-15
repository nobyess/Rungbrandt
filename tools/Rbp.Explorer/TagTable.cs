using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using LadderEditor;
using Rbp.Client;

namespace Rbp.Explorer;

internal sealed class TagTable : UserControl
{
    private readonly TextBlock _count = Ui.Text("");
    private readonly TextBox _filter = Ui.Field("", "Filter by tag or type");
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = default, Padding = default };
    private readonly TextBlock _title = Ui.Text("", bold: true);
    private readonly TextBlock _help = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly StackPanel _empty = new()
    {
        Spacing = 9, VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 370, Margin = new Thickness(22)
    };
    private readonly TextBlock _key = Ui.Text("");
    private readonly Border _selection;
    private readonly HashSet<Action> _visibleRows = [];
    private readonly Dictionary<ushort, (Sample Sample, ReadBatch Batch)> _samples = [];
    private Client.Tag[] _directory = [];
    private bool _offline;

    public TagTable()
    {
        ShellStyle.Muted(_count);
        ShellStyle.Muted(_help);
        _title.FontSize = 16;
        _title.HorizontalAlignment = HorizontalAlignment.Center;
        var icon = ShellStyle.PreviewIcon(ShellIcon.Tag);
        icon.Width = icon.Height = 34;
        _empty.Children.AddRange([icon, _title, _help]);

        _filter.Width = 205;
        AutomationProperties.SetName(_filter, "Filter by tag path or data type");
        _filter.TextChanged += (_, _) => Filter();
        _filter.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _filter.Clear(); e.Handled = true; }
        };
        var heading = Ui.Grid("Auto,*,Auto");
        heading.ColumnSpacing = 9;
        heading.Place(Ui.Text("Published tags", bold: true), 0);
        heading.Place(_count, 1);
        heading.Place(_filter, 2);

        var selection = Ui.Grid("*,Auto,Auto");
        selection.ColumnSpacing = 8;
        _key.FontFamily = new FontFamily("Consolas, monospace");
        _key.FontSize = 12;
        selection.Place(_key, 0);
        selection.Place(Ui.Button("Copy path", () => Copy(false)), 1);
        selection.Place(Ui.Button("Copy key", () => Copy(true)), 2);
        _selection = ShellStyle.Band(selection, new Thickness(10, 6), new Thickness(0, 1, 0, 0));
        _selection.IsVisible = false;
        _list.SelectionChanged += (_, _) =>
        {
            _selection.IsVisible = _list.SelectedItem is Client.Tag;
            if (_list.SelectedItem is Client.Tag tag)
            {
                _key.Text = $"Key  {tag.Key}";
                ToolTip.SetTip(_key, $"{tag.Path}\n{tag.Key}");
            }
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control) { Copy(false); e.Handled = true; }
        };
        _list.ItemTemplate = new FuncDataTemplate<Client.Tag>((tag, _) => tag == null ? null : Row(tag));
        _list.Styles.Add(new Style(s => s.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 0)),
                new Setter(MinHeightProperty, 29d),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        });
        AutomationProperties.SetName(_list, "Published tags and live values");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        var grid = Ui.Grid("*", "Auto,Auto,*,Auto");
        grid.Place(ShellStyle.Band(heading, new Thickness(10, 7), new Thickness(0, 0, 0, 1)), 0);
        grid.Place(ShellStyle.TableHeader(Columns(Ui.Text("Slot"), Ui.Text("Tag"), Ui.Text("Type"),
            Ui.Text("Value"), Ui.Text("Quality"))), 0, 1);
        grid.Place(new Grid { Children = { _list, _empty } }, 0, 2);
        grid.Place(_selection, 0, 3);
        Content = grid;
    }

    private async void Copy(bool key)
    {
        if (_list.SelectedItem is not Client.Tag tag) return;
        string result;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
            await clipboard.SetTextAsync(key ? tag.Key : tag.Path);
            result = key ? "Key copied" : "Path copied";
        }
        catch (Exception) { result = "Clipboard unavailable"; }
        if (ReferenceEquals(_list.SelectedItem, tag))
        {
            _key.Text = result;
            await Task.Delay(1400);
            if (ReferenceEquals(_list.SelectedItem, tag)) _key.Text = $"Key  {tag.Key}";
        }
    }

    private static Grid Columns(params TextBlock[] cells)
    {
        var grid = Ui.Grid("47,*,65,125,76");
        grid.ColumnSpacing = 6;
        for (int i = 0; i < cells.Length; i++) grid.Place(cells[i], i);
        return grid;
    }

    private Control Row(Client.Tag tag)
    {
        var slot = Ui.Text(tag.Slot.ToString());
        ShellStyle.Muted(slot);
        var name = Ui.Text(tag.Path);
        if (tag.Path.StartsWith("Input.", StringComparison.Ordinal)) ShellStyle.ColorIoTagName(name, true);
        if (tag.Path.StartsWith("Output.", StringComparison.Ordinal)) ShellStyle.ColorIoTagName(name, false);
        var value = Ui.Text("—", bold: true);
        value.FontFamily = new FontFamily("Consolas, monospace");
        var quality = Ui.Text("");
        var grid = Columns(slot, name, Ui.Text(tag.Type.ToString()), value, quality);
        ToolTip.SetTip(name, tag.Path);
        grid.AttachedToVisualTree += (_, _) => { _visibleRows.Add(Refresh); Refresh(); };
        grid.DetachedFromVisualTree += (_, _) => _visibleRows.Remove(Refresh);
        return grid;

        void Refresh()
        {
            var found = _samples.TryGetValue(tag.Slot, out var entry) && entry.Sample.Tag == tag;
            var state = _offline ? "Stale" : !found ? "Waiting" : entry.Batch.IsStale ? "Stale"
                : entry.Sample.Value == null ? "Bad" : "Good";
            var text = state == "Good" ? entry.Sample.Display : "—";
            if (value.Text != text)
            {
                value.Text = text;
                ToolTip.SetTip(value, text);
            }
            if (quality.Text == state) return;
            quality.Text = state;
            ShellStyle.ShowStatus(quality, state == "Good", state == "Stale", state == "Bad");
        }
    }

    internal void RefreshValues()
    {
        foreach (var refresh in _visibleRows) refresh();
    }

    internal void Reset(LinkType link)
    {
        _offline = false;
        _samples.Clear();
        _directory = [];
        _filter.Clear();
        Filter();
        ShowHelp(link);
    }

    internal void ShowHelp(LinkType link)
    {
        if (_directory.Length != 0) return;
        if (link == LinkType.StandardTcp) Empty("Read tags over Standard TCP",
            "Enter the controller IP address or host name and its RBP port, then click Connect.");
        else if (link == LinkType.Serial) Empty("Read tags over USB", "In Program & Deploy, select RBP over USB. " +
            "After download, disconnect the editor and choose its port here.");
        else Empty("Explore simulator tags", "In Rungbrandt, download an example to Simulator. " +
            "Choose Start sharing under Connect & Monitor, then connect here.");
    }

    internal void Empty(string title, string help)
    {
        _title.Text = title;
        _help.Text = help;
        _empty.IsVisible = true;
    }

    internal void Publish(Client.Tag[] tags)
    {
        _samples.Clear();
        _offline = false;
        _directory = tags;
        Filter();
        if (tags.Length == 0) Empty("No published tags", "This project has no global values to display.");
    }

    private void Filter()
    {
        var key = (_list.SelectedItem as Client.Tag)?.Key;
        var query = _filter.Text?.Trim() ?? "";
        var shown = query.Length == 0 ? _directory : _directory.Where(t =>
            t.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            t.Type.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        _list.ItemsSource = shown;
        _list.SelectedItem = key == null ? null : shown.FirstOrDefault(t => t.Key == key);
        _count.Text = shown.Length == _directory.Length ? $"{shown.Length:N0}" : $"{shown.Length:N0} of {_directory.Length:N0}";
        _filter.IsEnabled = _directory.Length != 0;
        if (_directory.Length == 0) return;
        _empty.IsVisible = shown.Length == 0;
        if (_empty.IsVisible) Empty("No matching tags", "Change the filter or press Esc to show all tags.");
    }

    internal void Accept(ReadBatch batch)
    {
        foreach (var sample in batch.Samples) _samples[sample.Tag.Slot] = (sample, batch);
        RefreshValues();
    }

    internal void Stale()
    {
        _offline = true;
        _samples.Clear();
        RefreshValues();
    }
}
