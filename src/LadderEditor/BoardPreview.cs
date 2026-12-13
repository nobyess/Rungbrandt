using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

// A small component-side view of the same physical contacts as I/O Mapping.
// At this scale only the orientation labels are useful.
internal sealed class BoardPreview : UserControl
{
    private readonly TextBlock _title = Ui.Text("", bold: true);
    private readonly TextBlock _caption = Ui.Text("");
    private readonly Border _drawing = new();

    public BoardPreview()
    {
        AutomationProperties.SetName(this, "Board preview");
        _title.TextAlignment = _caption.TextAlignment = TextAlignment.Center;
        _title.TextWrapping = TextWrapping.Wrap;
        ShellStyle.Muted(_caption);
        var layout = Ui.Grid("*", "Auto,*,Auto");
        layout.RowSpacing = 8;
        layout.Place(_title, 0);
        layout.Place(_drawing, 0, 1);
        layout.Place(_caption, 0, 2);
        Content = ShellStyle.Card(layout, new Thickness(10));
    }

    public void Update(string name, string status, ControllerTarget? board, bool simulator)
    {
        var profile = BoardProfiles.Find(board);
        _title.Text = name;
        _caption.Text = profile?.Chip ?? status;
        _drawing.Child = profile?.Pinout is { } pinout ? Diagram(pinout)
            : ShellStyle.PreviewIcon(simulator ? ShellIcon.Simulator : ShellIcon.Controller);
    }

    private static Viewbox Diagram(BoardPinout pinout)
    {
        const double scale = 6;
        var left = pinout.Outline.Min(p => p.X);
        var top = pinout.Outline.Min(p => p.Y);
        Point Project(BoardPoint point) => new((point.X - left + 1) * scale, (point.Y - top + 1) * scale);
        var points = pinout.Outline.Select(Project).ToArray();
        var face = new Canvas { Width = points.Max(p => p.X) + scale, Height = points.Max(p => p.Y) + scale };
        var outline = new Polygon { Points = points, StrokeThickness = 2 };
        ShellStyle.PinMapOutline(outline);
        face.Children.Add(outline);
        foreach (var header in pinout.Headers)
        for (var index = 0; index < header.Pins.Count; index++)
        {
            var dot = new Ellipse { Width = 8, Height = 8 };
            ShellStyle.PinMapContact(dot);
            Center(dot, header.PositionAt(index));
        }
        foreach (var label in pinout.Labels)
        {
            if (label.Text is "ICSP" or "USB ICSP") continue;
            var text = Ui.Text(label.Text, bold: true);
            text.FontSize = 13;
            Center(text, label.Position);
        }
        return new Viewbox { Child = face, Stretch = Stretch.Uniform };

        void Center(Control item, BoardPoint position)
        {
            item.Measure(Size.Infinity);
            var center = Project(position);
            Canvas.SetLeft(item, center.X - item.DesiredSize.Width / 2);
            Canvas.SetTop(item, center.Y - item.DesiredSize.Height / 2);
            face.Children.Add(item);
        }
    }
}
