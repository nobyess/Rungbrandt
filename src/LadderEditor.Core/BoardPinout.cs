namespace LadderEditor.Core;

// Component-side view, in millimetres from the top left. Y increases downwards.
public readonly record struct BoardPoint(double X, double Y);

public sealed record BoardLabel(string Text, BoardPoint Position);

// These are physical contacts. Multiple contacts can reference one BoardPin.
// Power, ground and other system contacts have no electrical pin number.
public sealed record BoardHeaderPin(string Label, int? Number = null);

// Label direction on the page, independent of header rotation.
// Dense headers can show a short label on each pad or omit the labels.
public enum PinLabelPosition { None, Left, Right, Above, Below, OnPad }

// Origin is the centre of the first pad. Pins are ordered across each row,
// then down. Rotation is clockwise in degrees about the first pad.
public sealed record BoardHeader(BoardPoint Origin, int Columns, IReadOnlyList<BoardHeaderPin> Pins,
    PinLabelPosition LabelPosition = PinLabelPosition.None, double PitchX = 2.54, double PitchY = 2.54, double Rotation = 0)
{
    public BoardPoint PositionAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Pins.Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Columns);
        var dx = index % Columns * PitchX;
        var dy = index / Columns * PitchY;
        var (sin, cos) = Math.SinCos(Rotation * Math.PI / 180);
        return new(Origin.X + dx * cos - dy * sin, Origin.Y + dx * sin + dy * cos);
    }
}

// A single closed outline. The renderer joins the last vertex to the first.
public sealed record BoardPinout(IReadOnlyList<BoardPoint> Outline, IReadOnlyList<BoardHeader> Headers,
    IReadOnlyList<BoardLabel> Labels)
{
    public static IReadOnlyList<BoardPoint> Rectangle(double width, double height) =>
        [new(0, 0), new(width, 0), new(width, height), new(0, height)];
}
