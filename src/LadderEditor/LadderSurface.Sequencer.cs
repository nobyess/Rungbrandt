using System.Globalization;
using Avalonia;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderSurface
{
    private static Rect SequencerLengthBounds(InstructionShape shape) =>
        new(shape.Bounds.Right - 66, OperandLineTop(shape, 0) - 1, 56, LadderLayout.OperandLineHeight);

    private static InstructionField? SequencerFieldAt(InstructionShape shape, Point point)
    {
        if (point.X < shape.Bounds.Left + 8 || point.X > shape.Bounds.Right - 8) return null;
        var y = point.Y - SequencerLengthBounds(shape).Top;
        if (y < 0) return null;
        if (y < LadderLayout.OperandLineHeight) return InstructionField.SequencerLength;
        return y < 2 * LadderLayout.OperandLineHeight ? InstructionField.SequencerLoop : null;
    }

    private void DrawSequencer(DrawingContext context, InstructionShape shape, SimulatorInstructionState? live,
        IBrush foreground, IBrush subdued, IBrush accent, IBrush runGreen, Pen glyph)
    {
        var settings = Sequencer.Settings(shape.Instruction);
        var border = new Pen(Dim(foreground, 0.48), 1);
        var left = shape.Bounds.Left + 10;
        DrawText(context, "Length", 11, subdued, new(left, OperandLineTop(shape, 0)), OperandTypeface);
        DrawText(context, "Loop", 11, subdued, new(left, OperandLineTop(shape, 1)), OperandTypeface);
        DrawText(context, "Position", 11, subdued, new(left, OperandLineTop(shape, 2)), OperandTypeface);

        if (_editingValueField != (shape.Instruction.Id, new InstructionEditField(InstructionField.SequencerLength)))
            DrawValue(settings.Length.ToString(CultureInfo.InvariantCulture), 0);
        var box = new Rect(shape.Bounds.Right - 21, OperandLineTop(shape, 1) + 1.5, 11, 11);
        DrawCheckbox(context, box, settings.Loop, border, accent, glyph);

        var current = live?.NumericValues?.FirstOrDefault();
        var position = int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out var step) && step > 0;
        DrawValue(position ? current! : "—", 2);

        if (settings.Length is < 1 or > Sequencer.MaximumLength) return;
        var columns = Math.Min(settings.Length, LadderLayout.SequencerColumns);
        var pitch = Math.Min(18, (shape.Bounds.Width - 20) / columns);
        var start = shape.Bounds.Center.X - (columns - 1) * pitch / 2;
        for (var i = 0; i < settings.Length; i++)
        {
            var center = new Point(start + (i % columns) * pitch, OperandLineTop(shape, 3 + i / columns) + 7);
            var active = step == i + 1;
            context.DrawEllipse(active ? runGreen : null, active ? null : border, center, 4, 4);
        }

        void DrawValue(string value, int line)
        {
            var (text, origin) = FormatOperandLine(shape, value, line, foreground);
            context.DrawText(text, origin);
        }
    }
}
