using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class IoPinMapView : UserControl
{
    private static readonly FontFamily PinFont = new("Consolas, Menlo, monospace");
    private readonly Dictionary<Guid, Tag> _tagsById;
    private readonly List<PinView> _pins = [];
    private readonly WrapPanel _interiorAssignments = new();
    private readonly BoardPin[] _interiorSignals;

    private const double UnitsPerMillimetre = 8;
    internal double DrawingWidth { get; }

    public IoPinMapView(BoardProfile profile, IReadOnlyList<IoBinding> bindings, IReadOnlyList<Tag> tags,
        Action<int>? onPinSelected = null)
    {
        _tagsById = tags.ToDictionary(tag => tag.Id);
        if (profile.Pinout is not { } pinout)
        {
            _interiorSignals = [];
            return;
        }

        var pinsByNumber = profile.Pins.ToDictionary(pin => pin.Number);
        var origin = new BoardPoint(pinout.Outline.Min(p => p.X), pinout.Outline.Min(p => p.Y));
        Point Project(BoardPoint point) => new((point.X - origin.X) * UnitsPerMillimetre, (point.Y - origin.Y) * UnitsPerMillimetre);
        var points = pinout.Outline.Select(Project).ToArray();
        var face = new Canvas { Width = points.Max(p => p.X), Height = points.Max(p => p.Y) };
        var outline = new Polygon { Points = points, StrokeThickness = 1, IsHitTestVisible = false };
        ShellStyle.PinMapOutline(outline);
        face.Children.Add(outline);
        AutomationProperties.SetName(face, $"{profile.Name} pin map");

        foreach (var annotation in pinout.Labels)
        {
            var label = PinText(annotation.Text);
            label.FontWeight = FontWeight.SemiBold;
            label.IsHitTestVisible = false;
            label.Measure(Size.Infinity);
            var center = Project(annotation.Position);
            Canvas.SetLeft(label, center.X - label.DesiredSize.Width / 2);
            Canvas.SetTop(label, center.Y - label.DesiredSize.Height / 2);
            face.Children.Add(label);
        }

        foreach (var header in pinout.Headers)
        {
            for (var index = 0; index < header.Pins.Count; index++)
            {
                var contact = header.Pins[index];
                var signal = contact.Number is { } number ? pinsByNumber[number] : null;
                var center = Project(header.PositionAt(index));
                var view = new PinView(contact.Label, signal, header.LabelPosition, center, face.Width, onPinSelected);
                face.Children.Add(view.Pin);
                _pins.Add(view);
            }
        }

        var legend = Ui.Row(LegendItem("Available", reserved: false), LegendItem("Reserved / system", reserved: true));
        legend.Spacing = 12;
        var panel = new BoardPanel(face, _pins);
        DrawingWidth = panel.DrawingWidth;
        var withLabel = _pins.Where(pin => pin.Assignment is not null).Select(pin => pin.Number).ToHashSet();
        _interiorSignals = profile.Pins.Where(pin => !withLabel.Contains(pin.Number)).ToArray();
        Content = new StackPanel { Spacing = 6, Children = { panel, _interiorAssignments, legend } };
        Refresh(bindings);
    }

    // Scale the physical drawing as one unit, including its button hit areas.
    // Keep assignment text in the margins at the normal font size.
    private sealed class BoardPanel : Panel
    {
        private readonly Viewbox _drawing;
        private readonly PinView[] _leads;
        private readonly double _top;
        private readonly double _height;
        public double DrawingWidth { get; }

        public BoardPanel(Canvas face, IReadOnlyList<PinView> pins)
        {
            // Double headers need labels on both sides. Include text that extends
            // beyond the PCB in the measured drawing, including rotated labels.
            var bounds = new Rect(0, 0, face.Width, face.Height);
            foreach (var pin in pins) bounds = bounds.Union(pin.Bounds);
            DrawingWidth = bounds.Width;
            _top = -bounds.Y;
            _height = bounds.Height;
            var padding = new Thickness(-bounds.X, _top, bounds.Right - face.Width, bounds.Bottom - face.Height);
            _drawing = new Viewbox
            {
                Child = new Border { Padding = padding, Child = face },
                Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly
            };
            Children.Add(_drawing);
            _leads = pins.Where(pin => pin.Assignment is not null).ToArray();
            foreach (var pin in _leads) Children.Add(pin.Assignment!);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _drawing.Measure(availableSize);
            var size = _drawing.DesiredSize;
            var margin = Math.Max(0, (availableSize.Width - size.Width) / 2);
            foreach (var pin in _leads) pin.Assignment!.Measure(new Size(margin, size.Height));
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = _drawing.DesiredSize;
            var margin = Math.Max(0, (finalSize.Width - size.Width) / 2);
            var top = (finalSize.Height - size.Height) / 2;
            _drawing.Arrange(new Rect(margin, top, size.Width, size.Height));
            var scale = size.Height / _height;
            foreach (var pin in _leads)
            {
                var text = pin.Assignment!;
                if (!text.IsVisible) continue;
                var height = text.DesiredSize.Height;
                var y = top + (_top + pin.Center.Y) * scale;
                text.Arrange(new Rect(pin.OnLeft ? 0 : margin + size.Width, y - height / 2, margin, height));
            }
            return finalSize;
        }
    }

    public void Refresh(IEnumerable<IoBinding> bindings, int? selectedPin = null, Func<int, bool>? canSelect = null)
    {
        var assignments = new Dictionary<int, Tag>();
        foreach (var binding in bindings)
        {
            if (binding.Pin is { } pin && _tagsById.TryGetValue(binding.GlobalTagId, out var tag))
                assignments.TryAdd(pin, tag);
        }

        foreach (var view in _pins)
            view.Refresh(view.Number is { } number ? assignments.GetValueOrDefault(number) : null,
                selectedPin.HasValue && view.Number == selectedPin, canSelect);

        // Inner and end headers have no clear route to a side margin. List each
        // assigned signal once, even when it is repeated on another connector.
        _interiorAssignments.Children.Clear();
        foreach (var pin in _interiorSignals)
        {
            if (!assignments.TryGetValue(pin.Number, out var tag)) continue;
            var label = PinText($"{pin.Label} · {TagReferences.DisplayName(tag)}");
            label.Margin = new Thickness(0, 1, 16, 1);
            if (tag.IoScope is { } direction) ShellStyle.ColorIoTagName(label, direction);
            ToolTip.SetTip(label, label.Text);
            _interiorAssignments.Children.Add(label);
        }
        _interiorAssignments.IsVisible = _interiorAssignments.Children.Count > 0;
    }

    private static Control LegendItem(string name, bool reserved)
    {
        var label = Ui.Text(name);
        label.FontSize = 11;
        ShellStyle.Muted(label);
        return Ui.Row(Marker(label, reserved, solid: reserved), label);
    }

    private static Shape Marker(TextBlock colorSource, bool square, bool solid)
    {
        Shape marker = square ? new Rectangle { RadiusX = 1, RadiusY = 1 } : new Ellipse();
        marker.Width = marker.Height = 7;
        marker.VerticalAlignment = VerticalAlignment.Center;
        marker.StrokeThickness = 1;
        marker.Bind(solid ? Shape.FillProperty : Shape.StrokeProperty,
            new Binding(nameof(TextBlock.Foreground)) { Source = colorSource });
        return marker;
    }

    private static TextBlock PinText(string label) => new()
    {
        Text = label,
        FontFamily = PinFont,
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private sealed class PinView
    {
        private const double Radius = 9;
        private readonly BoardPin? _pin;
        private readonly Button? _button;
        private readonly Border? _selection;
        private readonly TextBlock _pinLabel;
        private readonly TextBlock _tagLabel = PinText("");
        private readonly Shape _marker;
        private readonly Shape _mappedMarker;
        private readonly string _description;
        private IoDirection? _color;
        private IDisposable? _pinColor;
        private IDisposable? _tagColor;

        public int? Number => _pin?.Number;
        public Point Center { get; }
        public bool OnLeft { get; }
        public Rect Bounds { get; }
        public Control Pin { get; }
        public Control? Assignment { get; }

        public PinView(string label, BoardPin? pin, PinLabelPosition position, Point center, double width,
            Action<int>? onPinSelected)
        {
            Center = center;
            OnLeft = center.X < width / 2;
            _pin = pin;
            var reserved = pin is null || pin.Functions.Count == 0;
            _description = pin is null || pin.Label == label ? label
                : pin.Label.StartsWith($"{label} (", StringComparison.Ordinal) ? pin.Label
                : $"{label} · {pin.Label}";
            var numbered = position == PinLabelPosition.OnPad;
            _pinLabel = PinText(numbered && pin is not null ? pin.Number.ToString() : label);
            if (reserved) ShellStyle.Muted(_pinLabel);
            _pinLabel.IsVisible = position != PinLabelPosition.None;
            _marker = Marker(_pinLabel, square: reserved, solid: reserved);
            _mappedMarker = Marker(_pinLabel, square: false, solid: true);
            var marker = new Panel { Width = Radius * 2, Children = { _marker, _mappedMarker } };

            // Position the centre of the pad, independently of how long its label is.
            var before = position == PinLabelPosition.Left;
            if (!numbered) _pinLabel.Margin = before ? new Thickness(4, 0, 0, 0) : new Thickness(0, 0, 4, 0);
            _pinLabel.Measure(Size.Infinity);
            var length = _pinLabel.DesiredSize.Width;
            var pad = new Rect(center.X - Radius, center.Y - Radius, 2 * Radius, 2 * Radius);
            Bounds = position switch
            {
                PinLabelPosition.Left => pad.Inflate(new Thickness(length, 0, 0, 0)),
                PinLabelPosition.Right => pad.Inflate(new Thickness(0, 0, length, 0)),
                PinLabelPosition.Above => pad.Inflate(new Thickness(0, length, 0, 0)),
                PinLabelPosition.Below => pad.Inflate(new Thickness(0, 0, 0, length)),
                _ => pad
            };
            var pinRow = Ui.Grid("Auto,Auto");
            pinRow.Background = Brushes.Transparent;
            pinRow.Place(marker, before ? 1 : 0);
            if (numbered)
            {
                _marker.Width = _marker.Height = _mappedMarker.Width = _mappedMarker.Height = 17;
                _marker.Opacity = .45;
                _mappedMarker.Opacity = .3;
                _pinLabel.TextAlignment = TextAlignment.Center;
                pinRow.Place(_pinLabel, 0);
            }
            else pinRow.Place(_pinLabel, before ? 0 : 1);
            Pin = pinRow;
            if (pin is not null && !reserved && onPinSelected is not null)
            {
                _button = Ui.Button(label, () => onPinSelected(pin.Number));
                _button.Classes.Add(ShellStyle.PinMapButtonClass);
                _button.Content = pinRow;
                _button.Padding = new Thickness(0);
                _button.BorderThickness = new Thickness(0);
                _button.MinWidth = _button.MinHeight = 0;
                _button.Background = Brushes.Transparent;
                _button.HorizontalAlignment = HorizontalAlignment.Stretch;
                _button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                _button.VerticalAlignment = VerticalAlignment.Stretch;
                _button.VerticalContentAlignment = VerticalAlignment.Stretch;

                _selection = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false
                };
                _selection.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("SystemControlHighlightAccentBrush"));
                Pin = new Panel { Children = { _button, _selection } };
            }
            Pin.Height = 2 * Radius;
            Canvas.SetTop(Pin, center.Y - Radius);
            if (before) Canvas.SetRight(Pin, width - center.X - Radius);
            else Canvas.SetLeft(Pin, center.X - Radius);
            if (position is PinLabelPosition.Above or PinLabelPosition.Below)
            {
                Pin.RenderTransformOrigin = new RelativePoint(Radius, Radius, RelativeUnit.Absolute);
                Pin.RenderTransform = new RotateTransform(position == PinLabelPosition.Above ? -90 : 90);
            }

            // Only outward callouts on the board edges have a clear route to the margins.
            // Interior and dense contacts still show the full assignment on hover.
            if (!reserved && position is PinLabelPosition.Left or PinLabelPosition.Right &&
                Math.Min(center.X, width - center.X) <= 3 * UnitsPerMillimetre)
            {
                var lead = new Border { Width = 9, Height = 1, VerticalAlignment = VerticalAlignment.Center };
                lead.Bind(Border.BackgroundProperty, new Binding(nameof(TextBlock.Foreground)) { Source = _tagLabel });
                _tagLabel.TextAlignment = OnLeft ? TextAlignment.Right : TextAlignment.Left;
                var assignment = Ui.Grid(OnLeft ? "*,Auto" : "Auto,*");
                assignment.ClipToBounds = true;
                assignment.ColumnSpacing = 3;
                assignment.Place(_tagLabel, OnLeft ? 0 : 1);
                assignment.Place(lead, OnLeft ? 1 : 0);
                Assignment = assignment;
            }
        }

        public void Refresh(Tag? tag, bool selected, Func<int, bool>? canSelect)
        {
            var direction = tag?.IoScope;
            if (_color != direction)
            {
                _pinColor?.Dispose();
                _tagColor?.Dispose();
                _pinColor = direction is { } scope ? ShellStyle.ColorIoTagName(_pinLabel, scope) : null;
                _tagColor = direction is { } tagScope ? ShellStyle.ColorIoTagName(_tagLabel, tagScope) : null;
                _color = direction;
            }

            _tagLabel.Text = tag is null ? "" : TagReferences.DisplayName(tag);
            _mappedMarker.IsVisible = tag is not null;
            _marker.IsVisible = tag is null;
            if (Assignment is not null)
            {
                Assignment.IsVisible = tag is not null;
                ToolTip.SetTip(Assignment, _tagLabel.Text);
            }
            var description = tag is null ? _description : $"{_description} · {_tagLabel.Text}";
            ToolTip.SetTip(Pin, _pin?.Note is { } note ? $"{description}\n{note}" : description);
            if (_button is null || _selection is null) return;
            _button.IsEnabled = canSelect?.Invoke(_pin!.Number) ?? true;
            _selection.IsVisible = selected;
            AutomationProperties.SetName(_button, description);
        }
    }
}
