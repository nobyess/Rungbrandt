using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor;
using Rbp.Client;

namespace Rbp.Explorer;

internal sealed class DiagnosticsPanel : UserControl
{
    private readonly TextBlock _mode = Ui.Text("", bold: true);
    private readonly Dictionary<string, TextBlock> _fields = [];
    private readonly ResponseTrace _trace = new();
    private readonly TextBlock _linkTitle = Ui.Text("Communication", bold: true);
    private Peer? _peer;
    private Metrics? _metrics;
    private const string None = "—";

    public DiagnosticsPanel()
    {
        var title = Ui.Grid("*,Auto");
        title.Place(ShellStyle.SidebarLabel(Ui.Text("Controller", bold: true), ShellIcon.Controller), 0);
        title.Place(Ui.Row(ShellStyle.StatusDot(_mode), _mode), 1);
        var link = Ui.Grid("*,Auto");
        link.Place(ShellStyle.SidebarLabel(_linkTitle, ShellIcon.Connect), 0);
        link.Place(ShellStyle.IconButton(ShellIcon.Copy, "Copy diagnostic report", Copy), 1);

        var controller = Fields("Project ID", "Catalog ID", "Scan", "Uptime", "Peak scan", "Overruns", "Max monitor gap",
            "Partial timeouts", "Bad frames");
        var communications = Fields("Last round trip", "Average round trip", "Poll interval", "Requests", "Errors",
            "Retries", "Timeouts", "CRC errors", "Reconnects");
        var chart = ShellStyle.Card(_trace, new Thickness(4));
        chart.Margin = new Thickness(12, 9, 12, 0);
        var panel = new StackPanel
        {
            Children =
            {
                ShellStyle.Band(title, new Thickness(12, 11), new Thickness(0, 0, 0, 1)),
                controller,
                ShellStyle.Band(link, new Thickness(12, 6), new Thickness(0, 1, 0, 1)),
                chart, communications
            }
        };
        var scroll = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var frame = ShellStyle.Sidebar(scroll);
        frame.BorderThickness = new Thickness(1, 0, 0, 0);
        Content = frame;
    }

    private Control Fields(params string[] names)
    {
        var stack = new StackPanel { Margin = new Thickness(12, 8), Spacing = 2 };
        foreach (var name in names)
        {
            var grid = Ui.Grid("Auto,*");
            grid.ColumnSpacing = 6;
            var title = Ui.Text(name);
            ShellStyle.Muted(title);
            var value = Ui.Text(None);
            value.FontFamily = new FontFamily("Consolas, monospace");
            value.TextAlignment = TextAlignment.Right;
            grid.Place(title, 0);
            grid.Place(value, 1);
            _fields.Add(name, value);
            stack.Children.Add(grid);
        }
        return stack;
    }

    private async void Copy()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
            var lines = _fields.Select(f => $"{f.Key}  {f.Value.Text}");
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, new[]
            {
                $"RBP Explorer  {DateTimeOffset.Now:O}", $"Controller  {_mode.Text}",
                $"Project  {_peer?.Project ?? None}", $"Catalog  {_peer?.Catalog ?? None}",
                $"Watch groups supported  {_peer?.WatchGroups.ToString() ?? None}",
                $"Tags per group  {_peer?.WatchItems.ToString() ?? None}",
                $"Bytes sent  {_metrics?.BytesSent.ToString() ?? None}",
                $"Bytes received  {_metrics?.BytesReceived.ToString() ?? None}"
            }.Concat(lines.Skip(2))));
            _linkTitle.Text = "Diagnostics copied";
        }
        catch (Exception) { _linkTitle.Text = "Clipboard unavailable"; }
        await Task.Delay(1800);
        _linkTitle.Text = "Communication";
    }

    internal void Reset()
    {
        foreach (var field in _fields.Values) { field.Text = None; ToolTip.SetTip(field, null); }
        _peer = null;
        _metrics = null;
        _trace.Reset();
        Offline();
    }

    internal void Offline()
    {
        Mode("Offline");
        _fields["Scan"].Text = _fields["Uptime"].Text = None;
    }

    private void Mode(string mode)
    {
        _mode.Text = mode;
        ShellStyle.ShowStatus(_mode, mode == "Run", mode == "Stop", mode == "Fault");
    }

    internal void Apply(MonitorUpdate update)
    {
        if (update.Directory != null)
        {
            Reset();
            _peer = update.Peer;
            Identifier("Project ID", _peer?.Project);
            Identifier("Catalog ID", _peer?.Catalog);
        }
        if (update.Batch is { } batch)
        {
            Mode(batch.Mode);
            _fields["Scan"].Text = batch.Scan.ToString("N0");
        }
        if (update.Status is { } status)
        {
            Mode(status.Mode);
            _fields["Scan"].Text = status.Scan.ToString("N0");
            Uptime(status.UptimeMs);
        }
        if (update.Diagnostics is { } d)
        {
            Uptime(d.UptimeMs);
            _fields["Peak scan"].Text = d.PeakScanUs is uint us ? $"{us:N0} µs" : None;
            _fields["Max monitor gap"].Text = d.MaxGapMs is uint ms ? $"{ms:N0} ms" : None;
            _fields["Overruns"].Text = d.Overruns?.ToString("N0") ?? None;
            _fields["Partial timeouts"].Text = d.PartialTimeouts?.ToString("N0") ?? None;
            _fields["Bad frames"].Text = d.BadFrames?.ToString("N0") ?? None;
        }
        _fields["Reconnects"].Text = update.Reconnects.ToString("N0");
        Counters(update.Metrics);
        if (update.OfflineReason == null) _trace.Append(update.Metrics.LastMs);
    }

    private void Identifier(string label, string? id)
    {
        _fields[label].Text = id == null ? None : id[..8] + "…" + id[^4..];
        ToolTip.SetTip(_fields[label], id);
    }

    private void Uptime(uint ms)
    {
        var time = TimeSpan.FromMilliseconds(ms);
        _fields["Uptime"].Text = $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    internal void Counters(Metrics m)
    {
        _metrics = m;
        _fields["Last round trip"].Text = m.LastMs > 0 ? $"{m.LastMs:N2} ms" : None;
        _fields["Average round trip"].Text = m.AverageMs > 0 ? $"{m.AverageMs:N2} ms" : None;
        _fields["Poll interval"].Text = m.PollMs > 0 ? $"{m.PollMs:N0} ms" : None;
        _fields["Requests"].Text = m.Requests.ToString("N0");
        _fields["Errors"].Text = m.Errors.ToString("N0");
        _fields["Retries"].Text = m.Retries.ToString("N0");
        _fields["Timeouts"].Text = m.Timeouts.ToString("N0");
        _fields["CRC errors"].Text = m.CrcErrors.ToString("N0");
    }

    private sealed class ResponseTrace : TemplatedControl
    {
        private const int Capacity = 60;
        private readonly Queue<double> _times = [];
        private double _scale;

        public ResponseTrace()
        {
            Height = 42;
            ShellStyle.LinkColor(this);
            ToolTip.SetTip(this, "Round-trip time for the last 60 updates");
        }

        public void Reset()
        {
            _times.Clear();
            _scale = 0;
            InvalidateVisual();
        }

        public void Append(double ms)
        {
            if (_times.Count == Capacity) _times.Dequeue();
            _times.Enqueue(ms);
            _scale = Math.Max(1, Math.Ceiling(_times.Max()));
            ToolTip.SetTip(this, $"Round-trip time · last {_times.Count} updates · 0 to {_scale:N0} ms");
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (Foreground is not { } brush) return;
            var width = Bounds.Width;
            var height = Bounds.Height - 2;
            using (context.PushOpacity(.18))
            {
                for (int y = 1; y <= 3; y++)
                    context.DrawLine(new Pen(brush), new Point(0, 1 + height * y / 4), new Point(width, 1 + height * y / 4));
            }
            var pen = new Pen(brush, 1.6);
            var i = Capacity - _times.Count;
            Point? prev = null;
            foreach (var ms in _times)
            {
                var p = new Point(i++ * (width - 3) / (Capacity - 1), 1 + height * (1 - ms / _scale));
                if (prev is { } start) context.DrawLine(pen, start, p);
                prev = p;
            }
            if (prev is { } end) context.DrawEllipse(brush, null, end, 2.5, 2.5);
        }
    }
}
